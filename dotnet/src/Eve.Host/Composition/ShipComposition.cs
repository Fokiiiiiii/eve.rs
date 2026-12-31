using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Content;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private async Task ShipsAndDogma()
    {
        ships = new CharacterShips(source, dogma, characters, items, skills, modules, training, expertSystems, spaceSchema)
        {
            CloneSkillLimits = (character, levels) =>
                training.Settings.HasOmega(character.AccountId) || !skillCatalog.HasAlphaCloneGrade(character.RaceId)
                    ? levels
                    : levels.Select(skill => skill with { Level = Math.Min(skill.Level, skillCatalog.AlphaMaxLevel(character.RaceId, skill.TypeId)) }).ToArray(),
            DeliverProjectItemsAsync = async (connection, transaction, actor, owner, station, item, quantity, ct) =>
            {
                var office = await corporationOfficeStore.GetAsync(connection, transaction, owner, station, true, ct)
                    ?? throw MachoErrors.ThrowUserError("FakeItemNotFound");
                var delivery = new PublicGateway.ProjectContribution(2, quantity, Type: item.TypeId, Facility: office.OfficeId, OfficeFolder: office.OfficeFolderId);
                var accepted = dogma.IsAcademyType(item.TypeId) ? 0 :
                    await corporations.DeliverProjectItemsAsync(connection, transaction, actor, owner, quantity, delivery.Count, ct);
                if (accepted != quantity)
                {
                    var name = (await corporations.GetAsync(owner, ct))?.Name ?? "";
                    throw MachoErrors.ThrowUserError(accepted == 0 ? "CannotMoveTypeToGoalDeliveries" : "CannotMoveQuantityToGoalDeliveries",
                        ("containerName", new PyStr("Projects")), ("corpName", new PyStr(name)), ("item", new PyInt(item.TypeId)),
                        ("quantity", new PyLong(quantity)), ("expectedQuantity", new PyLong(accepted)));
                }
            },
            SalvageDataError = message => Console.Error.WriteLine($"eve-host: ships: {message}"),
        };
        await RecoverStrandedShipsAsync();
        if (stranded > 0)
        {
            Console.Error.WriteLine($"eve-host: {stranded} ship(s) left in space by the last host were put back in their stations");
        }
        dogmaSync = new CharacterDogmaSync(dogma, ships, now);
            characterSessions = new CharacterSessions((characterId, isOnline, recipients) =>
                onlineStatusNotifications?.Enqueue(characterId, isOnline, recipients));
            signalTrackerRegistrationProvider = new Eve.Host.SignalTrackerRegistrationProvider(characterSessions);
    }

    private async Task RecoverStrandedShipsAsync()
    {
        var abyssalParticipants = new HashSet<(long CharacterId, int SolarSystemId)>();
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var pending = await new AbyssalStartupReadModel(foundations.ContentSchema).ReadAsync(connection, transaction);
            foreach (var instance in pending)
            {
                var run = instance.Data<AbyssalRunData>()
                    ?? throw new InvalidDataException($"Abyssal ContentRuntime instance {instance.Id} has no saved run data.");
                foreach (var participant in run.Participants.Where(participant => !AbyssalParticipantSettled(participant)))
                    abyssalParticipants.Add((participant.CharacterId, run.SpaceLocationId));
            }
        }

        stranded = await ships.RecoverAllFromSpaceAsync(
            id => stations.Get(id) is { } station ? (station.SolarSystemId, station.ConstellationId, station.RegionId) : null,
            shouldRecover: async (characterId, cancellationToken) =>
            {
                var character = await characters.GetAsync(characterId, cancellationToken);
                if (character?.ShipId is not { } shipId)
                    return true;
                // A pending death can already have replaced the original hull with a capsule in the same run.
                return !abyssalParticipants.Contains((characterId, character.SolarSystemId)) &&
                       await spaceItemStore.GetAsync(shipId, cancellationToken) is null;
            });
    }
}
