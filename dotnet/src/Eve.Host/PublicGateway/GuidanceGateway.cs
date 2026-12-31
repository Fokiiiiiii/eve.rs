using System.Text;
using System.Text.RegularExpressions;

namespace Eve.Host.PublicGateway;

internal static class GuidanceGateway
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // EveJS auraGuidanceGatewayService.js:30-43 matches whole words in topic order.
    private static readonly (string[] Words, string Answer)[] Topics =
    [
        (["air", "tutorial", "aura", "operations"],
            "Open Operations to see your current AIR objective. Complete the tutorial steps before leaving the site."),
        (["dock", "docking", "station"],
            "Select a station in the overview and choose Dock. Your ship will approach the station until it can dock."),
        (["warp", "warping", "travel", "movement", "move", "jump", "stargate"],
            "Undock and select a destination in the overview. Choose Warp To for travel within the system or use a stargate to reach another system."),
        (["fit", "fitting", "module", "modules", "cpu", "powergrid"],
            "Open Fitting in the station. Check the available slots, CPU, powergrid and required skills before fitting a module."),
        (["mine", "mining", "asteroid", "asteroids", "ore"],
            "Warp to an asteroid belt and select an asteroid within mining range. Check that your ore hold has space before starting a mining cycle."),
        (["combat", "shoot", "shooting", "weapon", "weapons", "lock", "locking"],
            "Select a target in the overview. The Selected Item panel shows available actions and the distance to the target."),
        (["scan", "scanning", "probe", "probes", "exploration", "hacking"],
            "Open the Probe Scanner and scan a cosmic signature with probes. Once the site is fully resolved you can warp to it."),
        (["skill", "skills", "training", "queue"],
            "Open the skill catalogue and add the next level to your training queue. Check the prerequisites and your clone state if the skill is unavailable."),
    ];

    public static Task<GatewayAnswer> Query(GatewayRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // GatewayAuthority verifies ownership. The messenger sends a character request and reads the formatted fallback.
        if (request.CharacterId is not > 0 || request.AuthenticatedAccountId is not > 0)
            return Reply(401, "");

        var query = "";
        try
        {
            foreach (var field in ProtoReader.Fields(request.Payload))
            {
                if (field.Number <= 0 || (field.Number == 1 && field.WireType != 2)) return Reply(400, "");
                if (field.Number == 1) query = StrictUtf8.GetString(field.Bytes.Span);
            }
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException or OverflowException or ArgumentOutOfRangeException)
        {
            return Reply(400, "");
        }

        var words = Regex.Matches(query.Normalize(NormalizationForm.FormKC), @"[\p{L}\p{N}_]+")
            .Select(match => match.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (keywords, answer) in Topics)
            if (keywords.Any(words.Contains)) return Reply(200, answer);
        return Reply(200, "Ask about the AIR tutorial, docking, travel, fitting, mining, combat, scanning or skill training.");
    }

    private static Task<GatewayAnswer> Reply(uint status, string text)
    {
        var formatted = new ProtoWriter();
        formatted.String(1, text);
        var response = new ProtoWriter();
        response.String(1, text);
        response.Bool(2, true);
        response.Message(3, formatted.ToArray());
        return Task.FromResult(new GatewayAnswer(status, "", "eve_public.ai.assistant.chat.api.QueryResponse", response.ToArray()));
    }
}
