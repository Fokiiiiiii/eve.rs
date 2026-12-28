using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Skills;
using Eve.Wallet;
using Npgsql;

namespace Eve.Characters;

/// <summary>What a player chose on the creation screen.</summary>
public sealed record CreationRequest(
    int AccountId, string Name, int RaceId, int BloodlineId, int Gender, int AncestryId, int SchoolId, byte[]? DollInfo, byte[]? PortraitInfo)
{
    public int? QaStarterSystemId { get; init; }
}

public enum CreationRefusal
{
    /// <summary>The name breaks the rules (<see cref="CharacterNames.Validate"/>).</summary>
    InvalidName,

    /// <summary>Another character has the name.</summary>
    NameTaken,

    /// <summary>The account has no free character slot.</summary>
    SlotsFull,

    /// <summary>The race, bloodline, gender or school is not one a player can start with.</summary>
    InvalidChoice,
}

public abstract record CreationOutcome;

/// <summary>The character exists, in its rookie ship, docked at its starting station.</summary>
public sealed record Created(long CharacterId, long ShipId) : CreationOutcome;

public sealed record CreationRefused(CreationRefusal Reason) : CreationOutcome;

/// <summary>What a new character starts with besides its skills (the reference's development values).</summary>
public sealed record StartingWallet(decimal Isk = 100_000m, long Plex = 2_222);

/// <summary>
/// Makes a character: the character itself, the rookie ship of its race with its starter modules (online) docked in the hangar of
/// the station it starts at, the skills its race starts with and its wallet, in one transaction (so a failure leaves none of them behind).
/// </summary>
public sealed class CharacterCreation(
    NpgsqlDataSource source,
    PgCharacterStore characters,
    PgItemStore items,
    PgSkillStore skills,
    SkillCatalog skillCatalog,
    PgWalletStore wallet,
    StartingWallet startingWallet,
    CreationCatalog catalog,
    PgModuleStateStore modules,
    bool newCharacterExperienceEnabled = false,
    string? newCharacterExperienceMode = null,
    Func<NpgsqlConnection, NpgsqlTransaction, long, long, CancellationToken, Task>? writeCorporationMembership = null)
{
    /// <summary>How many characters an account may have.</summary>
    public const int SlotsPerAccount = 3;

    public async Task<CreationOutcome> CreateAsync(CreationRequest request, CancellationToken cancellationToken = default)
    {
        if (CharacterNames.Validate(request.Name) != NameCheck.Valid)
        {
            return new CreationRefused(CreationRefusal.InvalidName);
        }
        var race = catalog.Race(request.RaceId);
        var bloodline = catalog.Bloodline(request.BloodlineId);
        var school = catalog.SchoolFor(request.SchoolId, request.RaceId);
        if (race is null || bloodline is null || catalog.Race(bloodline.RaceId) is null || school is null || request.Gender is < 0 or > 2
            || catalog.StarterForSchool(school) is not { } start)
        {
            return new CreationRefused(CreationRefusal.InvalidChoice);
        }
        if (request.QaStarterSystemId is { } systemId && systemId != start.SolarSystemId &&
            catalog.QaStarterFor(systemId) is { } qaStart)
        {
            start = start with
            {
                StationId = qaStart.StationId,
                SolarSystemId = qaStart.SolarSystemId,
                ConstellationId = qaStart.ConstellationId,
                RegionId = qaStart.RegionId,
            };
        }

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PgCharacterStore.LockAccountAsync(connection, transaction, request.AccountId, cancellationToken);
        var existingCharacterIds = await characters.IdsForAccountAsync(connection, transaction, request.AccountId, cancellationToken);
        if (existingCharacterIds.Length >= SlotsPerAccount)
        {
            return new CreationRefused(CreationRefusal.SlotsFull);
        }

        var plexOwners = startingWallet.Plex > 0
            ? await characters.PlexOwnerIdsAsync(request.AccountId, cancellationToken, connection, transaction)
            : [];
        long characterId;
        var tutorialEntryMode = newCharacterExperienceMode switch
        {
            "tutorial" => "tutorial",
            "cinematic" => "cinematic_intro_overlay",
            _ => newCharacterExperienceEnabled ? "tutorial" : "disabled",
        };
        try
        {
            characterId = await characters.InsertAsync(
                connection,
                transaction,
                new NewCharacter(
                    request.AccountId, CharacterNames.Clean(request.Name), request.Gender, race.Id, bloodline.Id, request.AncestryId, school.Id,
                    CreationCatalog.CharacterTypeId(bloodline.Id), start.CorporationId, start.FactionId, start.StationId, start.SolarSystemId,
                      start.ConstellationId, start.RegionId, request.DollInfo, request.PortraitInfo)
                  {
                      TutorialEntryMode = tutorialEntryMode,
                      AirNpeState = tutorialEntryMode == "tutorial" ? 1 : 2,
                  },
                cancellationToken);
        }
        catch (NameTakenException)
        {
            return new CreationRefused(CreationRefusal.NameTaken);
        }
        // the relation store answers a character's corporation from its membership relation, which is written only when membership changes or at startup:
        // a character made while the server runs needs its membership written here, in the same transaction
        if (writeCorporationMembership is not null)
            await writeCorporationMembership(connection, transaction, characterId, start.CorporationId, cancellationToken);

        var shipId = await items.CreateAsync(
            connection, transaction, new NewItem(race.ShipTypeId, characterId, start.StationId, ItemFlags.Hangar, Singleton: true), cancellationToken);
        foreach (var module in StarterKits.For(race.ShipTypeId))
        {
            var moduleId = await items.CreateAsync(connection, transaction, new NewItem(module.TypeId, characterId, shipId, module.Flag, Singleton: true), cancellationToken);
            await modules.SetAsync(connection, transaction, moduleId, ItemState.Online, cancellationToken); // the starter modules come online
        }
        await characters.SetShipAsync(connection, transaction, characterId, shipId, cancellationToken);
        var starting = skillCatalog.StartingSet(race.Id)
            ?? throw new InvalidOperationException($"race {race.Id} starts with a skill that is not in the skill catalog: the static data does not agree with itself");
        await skills.GrantStartingSkillsAsync(connection, transaction, characterId, starting, cancellationToken);
        await wallet.OpenWithStartingGrantsAsync(connection, transaction, characterId, request.AccountId, plexOwners,
            startingWallet.Isk, startingWallet.Plex, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new Created(characterId, shipId);
    }
}
