using Eve.Identity;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host;

/// <summary>
/// A change to an account's stored subscription end time. The stored value is written first, then open sessions receive
/// the new clone grade and an authenticated public gateway account stream receives the matching license notice.
/// </summary>
public static class SubscriptionTransitions
{
    internal static void SetSubscriptionEnd(
        IAccountSubscriptions subscriptions, OmegaLicenses licenses, IEnumerable<ClientSession> openSessions,
        uint accountId, DateTimeOffset endsAt, PublicGateway.NoticeHub gatewayNotices)
    {
        var previousEnd = subscriptions.SubscriptionEndsAt(accountId);
        var nowFileTime = licenses.NowFileTime;
        var changedAt = DateTimeOffset.FromFileTime(nowFileTime);
        subscriptions.SetSubscriptionEndsAt(accountId, endsAt, changedAt);
        Announce(openSessions, accountId, endsAt, nowFileTime);
        foreach (var notice in PublicGateway.UserLicenseGateway.ForSubscriptionTransition(previousEnd, endsAt, changedAt, changedAt))
            gatewayNotices.Publish(notice.TypeName, notice.Payload, account: accountId);
    }

    /// <summary>
    /// Tells the account's open sessions the clone grade and end time it now has (after the end time was stored and committed): Omega while the
    /// end time is later than <paramref name="nowFileTime"/>, Alpha (with no end time shown) otherwise.
    /// </summary>
    public static void Announce(IEnumerable<ClientSession> openSessions, uint accountId, DateTimeOffset endsAt, long nowFileTime)
    {
        var endFileTime = Py.FileTimeFromUnixMs(endsAt.ToUnixTimeMilliseconds());
        var omega = endFileTime > nowFileTime;
        foreach (var session in openSessions)
        {
            if (session.UserId == accountId)
            {
                SubscriptionMgrService.AnnounceCloneGrade(session, omega ? 1L : 0L, omega ? endFileTime : null);
            }
        }
    }
}

internal sealed class SubscriptionExpiry(OmegaLicenses licenses, LocalTimers timers, Func<ClientSession, long, Task> refreshDogma)
    : ICharacterEntryHook
{
    public ValueTask OnCharacterEnteredAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        session.AttributesChanged += EndChanged;
        if (licenses.Resolve(session.Get("userid")).ExpiryFileTime is { } end)
            Schedule(session, characterId, end);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnCharacterLeavingAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        session.AttributesChanged -= EndChanged;
        timers.Cancel(Key(session, characterId));
        return ValueTask.CompletedTask;
    }

    private static string Key(ClientSession session, long characterId) => $"subscription.expiry:{session.SessionId}:{characterId}";

    private void EndChanged(ClientSession session, IReadOnlyList<string> changes)
    {
        if (!changes.Contains(SubscriptionMgrService.AnnouncedSubscriptionEndKey) || session.CharacterId is not { } characterId)
            return;
        if (session.GetInt(SubscriptionMgrService.AnnouncedSubscriptionEndKey) is { } end)
            Schedule(session, characterId, end);
        else if (timers.IsSet(Key(session, characterId)))
            Schedule(session, characterId, licenses.NowFileTime);
    }

    private void Schedule(ClientSession session, long characterId, long end)
    {
        var delay = Math.Clamp((end - licenses.NowFileTime + 9_999) / 10_000, 0, int.MaxValue - 1);
        timers.Set(Key(session, characterId), TimeSpan.FromMilliseconds(delay), () => ExpireAsync(session, characterId));
    }

    private async Task ExpireAsync(ClientSession session, long characterId)
    {
        if (session.IsClosed || session.CharacterId != characterId) return;
        try
        {
            if (licenses.Resolve(session.Get("userid")).ExpiryFileTime is { } end)
            {
                Schedule(session, characterId, end);
                return;
            }
            if (session.GetInt(SubscriptionMgrService.AnnouncedCloneGradeKey) != 0)
                SubscriptionMgrService.AnnounceCloneGrade(session, 0, null);
            await refreshDogma(session, characterId);
        }
        catch
        {
            var key = Key(session, characterId);
            if (!session.IsClosed && session.CharacterId == characterId && !timers.IsSet(key))
                timers.Set(key, TimeSpan.FromSeconds(5), () => ExpireAsync(session, characterId));
            throw;
        }
    }
}
