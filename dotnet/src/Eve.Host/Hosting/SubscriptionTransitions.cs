using Eve.Identity;
using Eve.Marshal;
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
