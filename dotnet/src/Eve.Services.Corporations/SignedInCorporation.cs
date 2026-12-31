using Eve.Corporations;

namespace Eve.Services.Corporations;

internal static class SignedInCorporation
{
    /// <summary>The corporation the caller's session names, or 0 when the stored membership says otherwise.</summary>
    public static async Task<long> CurrentIdAsync(this CorporationStore corporations, ServiceCall call)
    {
        var corporationId = call.Session.CorporationId;
        if (corporationId <= 0 || await corporations.GetAsync(corporationId, call.Cancellation) is not { } corporation)
            return 0;
        if (corporation.IsNpc)
            return corporationId;
        return call.Session.CharacterId is > 0 and var characterId &&
            await corporations.MemberAsync(characterId, call.Cancellation) is { } member && member.CorporationId == corporationId
            ? corporationId : 0;
    }
}
