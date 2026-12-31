using Eve.Characters;
using Eve.Corporations;

namespace Eve.Host.PublicGateway;

internal sealed class CorporationPaletteGateway(PgCharacterStore characters, CorporationStore corporations)
{
    private const string Prefix = "eve_public.cosmetic.corporation.palette.api.";

    public void Register(Dictionary<string, GatewayHandler> handlers)
    {
        handlers.Add(Prefix + "GetRequest", Get);
        handlers.Add(Prefix + "GetOwnRequest", GetOwn);
        handlers.Add(Prefix + "SetRequest", Set);
    }

    private async Task<GatewayAnswer> Get(GatewayRequest request, CancellationToken token)
    {
        var id = SkillPlanWire.Message(request.Payload, 1);
        var corporation = id is { } identifier ? SkillPlanWire.Message(identifier, 1) : null;
        var corporationId = corporation is { } value ? SkillPlanWire.VarintOf(value, 1) : 0;
        return await Read(corporationId, false, token);
    }

    private async Task<GatewayAnswer> GetOwn(GatewayRequest request, CancellationToken token) =>
        await Read(await CorporationOf(request, token), true, token);

    private async Task<long> CorporationOf(GatewayRequest request, CancellationToken token) =>
        request.CharacterId is > 0 and var actor ? (await characters.GetAsync(actor, token))?.CorporationId ?? 0 : 0;

    private async Task<GatewayAnswer> Read(long corporationId, bool own, CancellationToken token)
    {
        var type = Prefix + (own ? "GetOwnResponse" : "GetResponse");
        var palette = corporationId > 0 ? await corporations.GetPaletteAsync(corporationId, token) : null;
        // corpColorsRequestMessenger.py:38,65 and corpColorsSvc.py:49-61 use the logo color when no palette exists.
        return palette is null ? new(404, "", type, []) : new(200, "", type, Encode(palette, own));
    }

    private async Task<GatewayAnswer> Set(GatewayRequest request, CancellationToken token)
    {
        var corporationId = await CorporationOf(request, token);
        var saved = corporationId > 0 && request.CharacterId is { } actor &&
            await corporations.SetPaletteAsync(actor, corporationId, Decode(request.Payload), token);
        // corpColorsRequestMessenger.py:91-93,122 maps 403 to UnableToSetCorpColorsRoleMissing.
        return new(saved ? 200u : 403u, "", Prefix + "SetResponse", []);
    }

    internal static CorporationColors Decode(byte[] payload)
    {
        var attributes = SkillPlanWire.Message(payload, 1) ?? throw new FormatException();
        var fields = ProtoReader.Fields(attributes);
        CorporationColor? Color(int number)
        {
            var choice = fields.LastOrDefault(field => (field.Number == number && field.WireType == 2) ||
                (number != 1 && field.Number == number + 1 && field.WireType == 0));
            if (choice.Number != number) return null;
            var rgb = ProtoReader.Fields(choice.Bytes);
            byte Component(int channel) =>
                (byte)Math.Min(255UL, rgb.LastOrDefault(field => field.Number == channel && field.WireType == 0).Scalar);
            return new CorporationColor(Component(1), Component(2), Component(3));
        }

        return new(Color(1) ?? throw new FormatException(), Color(2), Color(4));
    }

    internal static byte[] Encode(CorporationPalette palette, bool own)
    {
        var attributes = new ProtoWriter();
        void Color(int number, CorporationColor? color)
        {
            if (color is not { } value)
            {
                attributes.Bool(number + 1, true);
                return;
            }
            var rgb = new ProtoWriter();
            rgb.Uint(1, value.Red);
            rgb.Uint(2, value.Green);
            rgb.Uint(3, value.Blue);
            attributes.Message(number, rgb.ToArray());
        }

        Color(1, palette.Colors.Main);
        Color(2, palette.Colors.Secondary);
        Color(4, palette.Colors.Tertiary);
        var response = new ProtoWriter();
        response.Message(1, attributes.ToArray());
        if (own)
        {
            response.Message(2, ProtoWriter.Identifier(palette.ModifierId));
            response.Message(3, ProtoWriter.Timestamp(palette.ModifiedMs));
        }
        return response.ToArray();
    }
}
