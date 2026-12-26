using Eve.Characters;
using Npgsql;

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
        IReadOnlyList<AchievementReward> rewards, bool all, long nowMs, AchievementRewardGrants? otherGrants, CancellationToken cancellationToken)
    {
        var afterCommit = new List<Action>();
        var byId = rewards.ToDictionary(reward => reward.Id);
        if (!await store.ClaimAchievementRewardsAsync(characterId, sourceKind, sourceId, milestoneId, [.. byId.Keys], all,
            ApplyAsync, cancellationToken))
            return false;

        foreach (var publish in afterCommit)
            publish();
        return true;

        async Task ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid rewardId, CancellationToken ct)
        {
            var reward = byId[rewardId];
            if (reward.TitleId is { } title)
            {
                if (await store.GrantAsync(connection, transaction, characterId, title, nowMs, ct))
                    afterCommit.Add(() => Publish(GrantedNoticeType, characterId, title));
            }
            else
            {
                var key = $"achievement:{sourceKind}:{sourceId:N}:{milestoneId:N}:{rewardId:N}";
                afterCommit.Add(await otherGrants!.GrantAsync(connection, transaction, characterId, reward, sourceKind, nowMs, key, ct));
            }
        }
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
