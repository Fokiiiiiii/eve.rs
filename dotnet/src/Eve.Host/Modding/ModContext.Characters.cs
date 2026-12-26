using System.Globalization;
using System.Text.Json;
using Eve.Characters;
using Eve.Marshal;
using Eve.Modding;
using Eve.Relations;
using Eve.Services;
using Eve.Services.Slash;
using Eve.Skills;

namespace Eve.Host.Modding;

/// <summary>What a mod does to a character: items, skills, standings, mail and the NPCs around it.</summary>
internal sealed partial class ModContext
{
    private const int MaxMailSubject = 150;
    private const int MaxMailBody = 8000;

    private async Task<Character> CharacterAsync(long characterId, CancellationToken cancellationToken) =>
        await _services.Game.Characters.GetAsync(characterId, cancellationToken) ?? throw new ModRefusedException("There is no such character.");

    // --- items

    private async Task<ItemTypeEntry> TypeForAsync(int typeId, long quantity, CancellationToken cancellationToken)
    {
        var type = await EntryAsync(typeId, cancellationToken) ?? throw new ModRefusedException($"There is no item type {typeId}.");
        if (quantity < 1 || quantity > ItemCommands.MaxAmount(type))
            throw new ModRefusedException($"The quantity of {type.Name} must be 1 to {ItemCommands.MaxAmount(type)}.");
        return type;
    }

    private ItemCommands HangarItems => _services.Slash?.Items ?? throw new ModRefusedException("This server cannot hand out items.");

    public async Task GiveAsync(long characterId, int typeId, long quantity, CancellationToken cancellationToken)
    {
        var type = await TypeForAsync(typeId, quantity, cancellationToken);
        if (!await HangarItems.GrantToHangarAsync(characterId, _services.Players.Sessions.Of(characterId), type, quantity, cancellationToken))
            throw new ModRefusedException("The character is not docked in a station.");
    }

    public async Task<bool> SendGiftAsync(long characterId, int typeId, long quantity, string label, string operationKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        await TypeForAsync(typeId, quantity, cancellationToken);
        var character = await CharacterAsync(characterId, cancellationToken);
        if (!await _services.Game.Redeeming.AddGiftAsync(character.AccountId, typeId, quantity, label, $"mod:{Manifest.Id}:{operationKey}", cancellationToken))
            return false;
        _services.Players.Sessions.Of(characterId)?.SendNotification("OnRedeemingQueueUpdated", "clientID");
        return true;
    }

    public async Task<long> CountAsync(long characterId, int typeId, CancellationToken cancellationToken) =>
        await _services.Game.Ships.CountInHangarAsync(characterId, typeId, cancellationToken) ?? throw new ModRefusedException("The character is not docked in a station.");

    public async Task TakeAsync(long characterId, int typeId, long quantity, CancellationToken cancellationToken)
    {
        var type = await TypeForAsync(typeId, quantity, cancellationToken);
        switch (await HangarItems.TakeFromHangarAsync(characterId, _services.Players.Sessions.Of(characterId), type, quantity, cancellationToken))
        {
            case null: throw new ModRefusedException("The character is not docked in a station.");
            case false: throw new ModRefusedException($"There are not {quantity.ToString("N0", CultureInfo.InvariantCulture)} {type.Name} in the hangar.");
        }
    }

    // --- skills

    public async Task<int> LevelAsync(long characterId, int skillTypeId, CancellationToken cancellationToken) =>
        (await _services.Game.Training.ViewAsync(characterId, (await CharacterAsync(characterId, cancellationToken)).AccountId, cancellationToken))
            .Skills.FirstOrDefault(skill => skill.TypeId == skillTypeId)?.Level ?? 0;

    public async Task SetLevelAsync(long characterId, int skillTypeId, int level, CancellationToken cancellationToken)
    {
        if (level is < 0 or > SkillPoints.MaxLevel)
            throw new ModRefusedException($"The level of a skill is 0 to {SkillPoints.MaxLevel}.");
        var skill = _services.Game.SkillCatalog.Get(skillTypeId) ?? throw new ModRefusedException($"There is no skill {skillTypeId}.");
        var character = await CharacterAsync(characterId, cancellationToken);
        var update = await _services.Game.Training.ApplyAdminMutationAsync(characterId, character.AccountId,
            [new CharacterSkill(skillTypeId, level, SkillPoints.At(skill.Rank, level))], [], deleteUnwanted: false, clearQueue: false, cancellationToken);
        await _services.Game.TrainingAnnouncer.AnnounceAdminMutationAsync(_services.Players.Sessions.Of(characterId), update);
    }

    public Task<long> GivePointsAsync(long characterId, long points, CancellationToken cancellationToken) =>
        InTransactionAsync(work => GivePointsAsync(work, characterId, points, cancellationToken), cancellationToken);

    public async Task<long> GivePointsAsync(ModWork work, long characterId, long points, CancellationToken cancellationToken)
    {
        if (points is < 1 or > 1_000_000_000)
            throw new ModRefusedException("The skill points must be 1 to 1,000,000,000.");
        await CharacterAsync(characterId, cancellationToken);
        var balance = await _services.Game.Skills.GrantFreeSkillPointsAsync(work.Connection, work.Transaction, characterId, points, cancellationToken);
        work.AfterCommit(() => _services.Players.Sessions.Of(characterId)?.SendNotification("OnFreeSkillPointsChanged", "charid", Py.Number(balance)));
        return balance;
    }

    // --- standings

    public Task<double> GetAsync(long characterId, long ownerId, CancellationToken cancellationToken) =>
        _services.Foundations.Relations.ValueAsync(RelationKinds.Standing.Name, ownerId, characterId, cancellationToken: cancellationToken);

    public Task<double> SecurityStatusAsync(long characterId, CancellationToken cancellationToken) =>
        _services.Foundations.Relations.ValueAsync(RelationKinds.SecurityStatus.Name, characterId, RelationStore.World, cancellationToken: cancellationToken);

    public Task<double> AdjustAsync(long characterId, long ownerId, double change, string reason, CancellationToken cancellationToken) =>
        InTransactionAsync(work => AdjustAsync(work, characterId, ownerId, change, reason, cancellationToken), cancellationToken);

    public async Task<double> AdjustAsync(ModWork work, long characterId, long ownerId, double change, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reason);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ownerId);
        if (!double.IsFinite(change))
            throw new ArgumentOutOfRangeException(nameof(change), "the change of a standing is a number");
        await CharacterAsync(characterId, cancellationToken);
        var relations = _services.Foundations.Relations;
        // the row the client's standing history reads: the event of a game master's change, with the reason as its text
        var history = JsonSerializer.Serialize(new { eventTypeID = StandingCommands.GameMasterEventType, msg = reason, int_1 = ownerId });
        if (await relations.AdjustAsync(work.Connection, work.Transaction, RelationKinds.Standing.Name, ownerId, characterId, change, history, cancellationToken: cancellationToken) is not { } changed)
            return await relations.ValueAsync(RelationKinds.Standing.Name, ownerId, characterId, 0, work.Connection, work.Transaction, cancellationToken);
        var standing = changed.NewValue ?? 0;
        work.AfterCommit(() => StandingSetNotification.Send(_services.Players.Sessions.Of(characterId), characterId, ownerId, standing));
        return standing;
    }

    // --- mail

    public async Task<bool> SendAsync(long characterId, string subject, string body, string operationKey, long senderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(subject.Length, MaxMailSubject, nameof(subject));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(body.Length, MaxMailBody, nameof(body));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(senderId);
        await CharacterAsync(characterId, cancellationToken);
        return await _services.Game.Mail.SendServerMailAsync(senderId, characterId, subject, body, $"mod:{Manifest.Id}:{operationKey}", cancellationToken);
    }

    // --- space

    private Eve.Services.Space.SpaceSessions Simulation =>
        _services.Space ?? throw new ModRefusedException("Space is unavailable.");

    private Eve.Services.Space.Sites.CosmicSiteDirector Sites =>
        _services.Game.Sites ?? throw new ModRefusedException("Sites are unavailable.");

    public Task<long> PlaceNpcAsync(int systemId, string profile, ModPosition position, CancellationToken cancellationToken) =>
        PlaceAsync(systemId, profile, [position.X, position.Y, position.Z], false, cancellationToken);

    public async Task<long> PlaceNearAsync(int systemId, string profile, long celestialId, CancellationToken cancellationToken)
    {
        var anchor = await Sites.AnchorAsync(systemId, celestialId, cancellationToken)
            ?? throw new ModRefusedException("The celestial is not in this system.");
        return await PlaceAsync(systemId, profile, anchor.Position, true, cancellationToken);
    }

    private async Task<long> PlaceAsync(int systemId, string profile, double[] position, bool spread, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        return await Simulation.PlaceNpcAsync(Manifest.Id, systemId, profile, position, spread, token)
            ?? throw new ModRefusedException("The NPC profile, position or system is invalid, or the scene is unavailable.");
    }

    public Task<bool> RemoveNpcAsync(long shipId, CancellationToken cancellationToken) =>
        Simulation.RemovePlacedNpcAsync(Manifest.Id, shipId, cancellationToken);

    public async Task<ModSite> PlaceSiteAsync(int systemId, ModSiteDefinition definition, long expiresMs, CancellationToken cancellationToken)
    {
        if (definition?.Design is null || string.IsNullOrWhiteSpace(definition.Name))
            throw new ModRefusedException("Specify a site name and design.");
        try
        {
            var site = await Sites.PlaceDesignAsync(Manifest.Id, systemId, definition.Name, definition.Design, expiresMs, cancellationToken)
                ?? throw new ModRefusedException("The system, expiry or scanner configuration is invalid.");
            if (_services.Game.RefreshSites is { } refresh) await refresh(systemId);
            return new(site.InstanceId, site.Code, definition.Name, site.ExpiresMs!.Value);
        }
        catch (InvalidDataException error) { throw new ModRefusedException(error.Message); }
    }

    public async Task<bool> RemoveSiteAsync(long instanceId, CancellationToken cancellationToken)
    {
        if (await Sites.RemoveModSiteAsync(Manifest.Id, instanceId, cancellationToken) is not { } system) return false;
        if (_services.Game.RefreshSites is { } refresh) await refresh(system);
        return true;
    }

    public async Task<ModSite> PublishSiteAsync(int systemId, int dungeonId, string name, long expiresMs, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var site = await Sites.PublishAsync(systemId, dungeonId, name, expiresMs, cancellationToken, Manifest.Id)
            ?? throw new ModRefusedException("Unknown system or site dungeon, or the expiry has passed.");
        if (_services.Game.RefreshSites is { } refresh)
            await refresh(systemId);
        return new(site.InstanceId, site.Code, name, site.ExpiresMs!.Value);
    }

    public async Task<ModNpcSpawn> SpawnNpcsAsync(long characterId, string npc, int amount, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(npc);
        if (amount is < 1 or > NpcCommands.MaxAmount)
            throw new ModRefusedException($"The number of NPCs must be 1 to {NpcCommands.MaxAmount}.");
        if (_services.Space is not { } space || _services.Players.Sessions.Of(characterId) is not { } session)
            throw new ModRefusedException("The character is not in space.");
        var report = await space.SpawnNpcsAsync(session, npc, amount, cancellationToken);
        return report.Error switch
        {
            null => new ModNpcSpawn(report.SelectionName, report.Spawned),
            NpcSpawnReport.NotInSpace or NpcSpawnReport.ShipNotFound => throw new ModRefusedException("The character is not in space."),
            NpcSpawnReport.SpawnFailed => throw new ModRefusedException("The NPCs could not be made."),
            _ => throw new ModRefusedException($"There is no single NPC '{npc}'." + (report.Suggestions.Count == 0 ? "" : $" Perhaps: {string.Join(", ", report.Suggestions)}.")),
        };
    }
}
