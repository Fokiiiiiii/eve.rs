using Eve.Characters;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Skills;
using Npgsql;

namespace Eve.Ships;

/// <summary>
/// Plugging an implant into the pilot and destroying one (the dogma service's <c>InjectImplant</c> and <c>DestroyImplant</c>). Plugging in moves an implant
/// from the docked hangar or active ship cargo, including owned containers, when its slot, skills and clone grade allow it.
/// </summary>
public sealed class PilotImplants(
    NpgsqlDataSource source,
    DogmaStatic statics,
    PgCharacterStore characters,
    PgItemStore items,
    PgSkillStore skills,
    CharacterTraining training,
    Func<int, bool> hasOmegaAccount)
{
    private const int HangarFlag = 4;
    private const int CargoFlag = 5;

    /// <summary>The outcome of a change: its error (null on success), the item before it, the item after it (null when destroyed) and the training it changed.</summary>
    public sealed record Outcome(string? Error, Item? Before = null, Item? After = null, TrainingUpdate? Training = null);

    /// <summary>Plugs the implant into the pilot's implant slot.</summary>
    public async Task<Outcome> InjectAsync(long characterId, long itemId, long? dockedLocationId, long? shipId, CancellationToken cancellationToken = default)
    {
        if (await characters.GetAsync(characterId, cancellationToken) is not { } character)
        {
            return new Outcome("CHARACTER_NOT_FOUND");
        }
        if (await items.GetAsync(itemId, cancellationToken) is not { } item || item.OwnerId != characterId)
        {
            return new Outcome("ITEM_NOT_OWNED");
        }
        if (!await InPlugInPlaceAsync(item, dockedLocationId, shipId, cancellationToken))
        {
            return new Outcome("ITEM_LOCATION_MISMATCH");
        }
        if (!await IsImplantAsync(item, cancellationToken))
        {
            return new Outcome("NOT_AN_IMPLANT");
        }
        if (await PlugInRefusalAsync(character, item, cancellationToken) is { } refusal)
        {
            return new Outcome(refusal);
        }

        var rebased = await training.RebaseRunningAsync(characterId, character.AccountId, cancellationToken);

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockPilotAsync(connection, transaction, characterId, cancellationToken);
        if (await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken) is not { } locked || locked.OwnerId != characterId || locked.TypeId != item.TypeId)
        {
            return new Outcome("ITEM_NOT_OWNED", Training: rebased);
        }
        if (!await InPlugInPlaceAsync(locked, dockedLocationId, shipId, cancellationToken, connection, transaction))
        {
            return new Outcome("ITEM_LOCATION_MISMATCH", Training: rebased);
        }
        if (await PlugInRefusalAsync(character, locked, cancellationToken) is { } raced)
        {
            return new Outcome(raced, Training: rebased);
        }
        Item worn;
        if (!locked.Singleton && locked.Quantity > 1)
        {
            worn = await items.MoveStackAsync(connection, transaction, locked, 1, characterId, characterId, PilotAugmentations.ImplantFlag, cancellationToken);
        }
        else
        {
            await items.MoveAsync(connection, transaction, itemId, characterId, PilotAugmentations.ImplantFlag, cancellationToken);
            worn = locked with { LocationId = characterId, Flag = PilotAugmentations.ImplantFlag };
        }
        await transaction.CommitAsync(cancellationToken);
        return new Outcome(null, locked, worn, rebased);
    }

    /// <summary>Destroys an implant the pilot wears.</summary>
    public async Task<Outcome> DestroyAsync(long characterId, long itemId, CancellationToken cancellationToken = default)
    {
        if (await characters.GetAsync(characterId, cancellationToken) is not { } character)
        {
            return new Outcome("CHARACTER_NOT_FOUND");
        }
        if (await items.GetAsync(itemId, cancellationToken) is not { } worn || !IsWornBy(worn, characterId) || !await IsImplantAsync(worn, cancellationToken))
        {
            return new Outcome("IMPLANT_NOT_FOUND");
        }

        var rebased = await training.RebaseRunningAsync(characterId, character.AccountId, cancellationToken);

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockPilotAsync(connection, transaction, characterId, cancellationToken);
        if (await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken) is not { } locked || !IsWornBy(locked, characterId))
        {
            return new Outcome("IMPLANT_NOT_FOUND", Training: rebased);
        }
        await items.DeleteAsync(connection, transaction, itemId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new Outcome(null, worn, null, rebased);
    }

    /// <summary>The reason an implant cannot be plugged in now (its slot is taken, or the pilot lacks the skills or clone grade), or null.</summary>
    private async Task<string?> PlugInRefusalAsync(Character character, Item item, CancellationToken cancellationToken)
    {
        var worn = (await items.InLocationAsync(character.Id, character.Id, cancellationToken)).Where(i => i.Flag == PilotAugmentations.ImplantFlag && i.Id != item.Id).ToList();
        await statics.EnsureTypesAsync([item.TypeId, .. worn.Select(i => i.TypeId)], cancellationToken);
        var implantType = statics.Type(item.TypeId);
        var slot = PilotAugmentations.SlotOf(implantType);
        if (worn.Any(other => PilotAugmentations.SlotOf(statics.Type(other.TypeId)) == slot))
        {
            return "IMPLANT_SLOT_OCCUPIED";
        }
        var trained = (await skills.ForCharacterAsync(character.Id, cancellationToken)).ToDictionary(skill => skill.TypeId);
        foreach (var (skill, level) in FittingRules.RequiredSkills(implantType!))
        {
            if ((trained.TryGetValue(skill, out var owned) ? owned.Level : 0) < level)
            {
                return "SKILL_REQUIRED";
            }
        }
        if (!hasOmegaAccount(character.AccountId) && await RequiresOmegaAsync(implantType!, character.RaceId, cancellationToken))
        {
            return "OMEGA_REQUIRED";
        }
        return null;
    }

    private async Task<bool> RequiresOmegaAsync(TypeDef implantType, int raceId, CancellationToken cancellationToken)
    {
        var alphaSkills = await statics.AlphaCloneSkillLevelsAsync(raceId, cancellationToken);
        var pending = new Stack<int>();
        var visited = new HashSet<int>();
        foreach (var (skill, level) in FittingRules.RequiredSkills(implantType))
        {
            if (alphaSkills.GetValueOrDefault(skill) < level)
            {
                return true;
            }
            pending.Push(skill);
        }
        while (pending.TryPop(out var skillId))
        {
            if (!visited.Add(skillId))
            {
                continue;
            }
            await statics.EnsureTypesAsync([skillId], cancellationToken);
            if (statics.Type(skillId) is not { } skillType)
            {
                return true;
            }
            foreach (var (prerequisite, level) in FittingRules.RequiredSkills(skillType))
            {
                if (alphaSkills.GetValueOrDefault(prerequisite) < level)
                {
                    return true;
                }
                pending.Push(prerequisite);
            }
        }
        return false;
    }

    private async Task<bool> IsImplantAsync(Item item, CancellationToken cancellationToken)
    {
        await statics.EnsureTypesAsync([item.TypeId], cancellationToken);
        return PilotAugmentations.IsImplantType(statics.Type(item.TypeId));
    }

    private static bool IsWornBy(Item item, long characterId) =>
        item.OwnerId == characterId && item.LocationId == characterId && item.Flag == PilotAugmentations.ImplantFlag;

    private async Task<bool> InPlugInPlaceAsync(Item item, long? dockedLocationId, long? shipId,
        CancellationToken cancellationToken, NpgsqlConnection? connection = null, NpgsqlTransaction? transaction = null)
    {
        var ownerId = item.OwnerId;
        HashSet<long>? visited = null;
        while (true)
        {
            if ((dockedLocationId == item.LocationId && item.Flag == HangarFlag) ||
                (shipId == item.LocationId && item.Flag == CargoFlag))
                return true;
            if (item.Flag != CharacterShips.ContainerFlag || !(visited ??= []).Add(item.LocationId))
                return false;

            var parent = connection is null
                ? await items.GetAsync(item.LocationId, cancellationToken)
                : await items.LockAndGetAsync(connection, transaction!, item.LocationId, cancellationToken);
            if (parent is not { Singleton: true, Quantity: 1 } || parent.OwnerId != ownerId)
                return false;
            await statics.EnsureTypesAsync([parent.TypeId], cancellationToken);
            if (statics.Type(parent.TypeId) is not { } type || !CharacterShips.IsCargoContainerType(statics, type))
                return false;
            item = parent;
        }
    }

    /// <summary>The implant changes of a pilot happen one after the other (the same lock as the ship's changes).</summary>
    private static async Task LockPilotAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction) { Parameters = { new() { Value = characterId } } };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
