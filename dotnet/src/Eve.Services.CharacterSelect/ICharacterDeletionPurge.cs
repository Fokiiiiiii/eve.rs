namespace Eve.Services.CharacterSelect;

/// <summary>
/// Finalizes biomass and settles the character's assets, wallet and private state.
/// </summary>
public interface ICharacterDeletionPurge
{
    Task<bool> FinalizeAsync(long characterId, int accountId, DateTimeOffset at, long graveyardCorporationId, CancellationToken cancellationToken);
}
