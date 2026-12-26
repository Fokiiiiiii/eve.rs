namespace Eve.Ships;

public sealed partial class CharacterShips
{
    private readonly PgWreckSalvageStore _wreckSalvage = new(source, spaceSchema);

    public const int ResearchProduct = 81352;

    public Task SaveResearchProductAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, long wreckId, CancellationToken token) =>
        _wreckSalvage.SaveAsync(connection, transaction, wreckId, [(ResearchProduct, 1)], token);

    /// <summary>Draws the bundle once, when the wreck is created.</summary>
    public Func<double> SalvageRewardRoll { get; set; } = Random.Shared.NextDouble;

    /// <summary>Writes a diagnostic when static salvage data is missing and an empty outcome is saved.</summary>
    public Action<string>? SalvageDataError { get; set; }

    /// <param name="destroyedTypeId">The hull of the NPC the wreck is of; zero for a character's ship, whose wreck says all by its name.</param>
    /// <param name="factionId">The faction of that NPC.</param>
    private async Task<IReadOnlyList<(int TypeId, long Quantity)>> RollWreckSalvageAsync(
        int wreckTypeId, int destroyedTypeId, int factionId, CancellationToken cancellationToken)
    {
        await statics.EnsureTypesAsync(destroyedTypeId > 0 ? [wreckTypeId, destroyedTypeId] : [wreckTypeId], cancellationToken);
        if (statics.Type(wreckTypeId) is not { } wreck)
        {
            SalvageDataError?.Invoke($"wreck type {wreckTypeId} is absent from the SDE; saving an empty salvage outcome");
            return [];
        }
        var destroyed = destroyedTypeId > 0 ? statics.Type(destroyedTypeId) : null;
        var profile = SalvageRules.ProfileOf(
            wreck.Name, destroyed?.Name ?? "", destroyed is null ? "" : statics.GroupName(destroyed.GroupId), factionId > 0 ? statics.FactionName(factionId) : "");
        var rewards = SalvageRules.Roll(profile, SalvageRewardRoll);
        await statics.EnsureTypesAsync([.. rewards.Select(reward => reward.TypeId)], cancellationToken);
        var known = rewards.Where(reward => statics.Type(reward.TypeId) is not null).ToArray();
        if (known.Length != rewards.Count)
            SalvageDataError?.Invoke($"salvage of wreck type {wreckTypeId} names types that are absent from the SDE; they are left out");
        return known;
    }
}
