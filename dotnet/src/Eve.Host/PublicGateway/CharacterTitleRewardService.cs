using Eve.Characters;

namespace Eve.Host.PublicGateway;

/// <summary>Applies persistent title reward grants and revocations, then publishes the corresponding character notice.</summary>
internal sealed class CharacterTitleRewardService(CharacterTitleStore store, IReadOnlySet<Guid> knownTitles, NoticeHub notices)
{
    private const string GrantedNoticeType = "eve_public.cosmetic.character.title.api.GrantedNotice";
    private const string RevokedNoticeType = "eve_public.cosmetic.character.title.api.RevokedNotice";

    /// <summary>Grants a known SDE title once. A duplicate grant does not emit another notice.</summary>
    public async Task<bool> GrantAsync(long characterId, Guid titleId, CancellationToken cancellationToken = default)
    {
        if (characterId <= 0 || !knownTitles.Contains(titleId))
            return false;
        if (!await store.GrantAsync(characterId, titleId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), cancellationToken))
            return false;
        Publish(GrantedNoticeType, characterId, titleId);
        return true;
    }

    public async Task<bool> ClaimAsync(long characterId, short sourceKind, Guid sourceId, Guid milestoneId,
        IReadOnlyList<(Guid RewardId, Guid TitleId)> rewards, bool all, long nowMs, CancellationToken cancellationToken)
    {
        var granted = await store.ClaimAchievementTitlesAsync(characterId, sourceKind, sourceId, milestoneId, rewards, all, nowMs, cancellationToken);
        if (granted is null)
            return false;
        foreach (var title in granted)
            Publish(GrantedNoticeType, characterId, title);
        return true;
    }

    private void Publish(string type, long characterId, Guid titleId)
    {
        var payload = new ProtoWriter();
        payload.Message(1, SkillPlanWire.EncodeIdentifier(titleId));
        notices.Publish(type, payload.ToArray(), characterId);
    }

    /// <summary>Revokes an owned title once and notifies the character after the persisted mutation.</summary>
    public async Task<bool> RevokeAsync(long characterId, Guid titleId, CancellationToken cancellationToken = default)
    {
        if (characterId <= 0 || !knownTitles.Contains(titleId))
            return false;
        var (removed, wasEquipped) = await store.RevokeWithEquipmentAsync(characterId, titleId, cancellationToken);
        if (!removed)
            return false;
        Publish(RevokedNoticeType, characterId, titleId);
        if (wasEquipped)
            TitleGateway.PublishSet(notices, characterId, null);
        return true;
    }
}
