using Eve.Characters;
using Eve.Host.Persistence;
using Eve.Marshal;
using Eve.Inventory;
using Eve.Services;

namespace Eve.Host.PublicGateway;

internal sealed class ShipLogoGateway(PgShipLogoStore logos, PgCharacterStore characters, ItemTypeCatalog itemTypes, CharacterSessions sessions, NoticeHub notices, Eve.Services.Space.SpaceSessions? space = null)
{
    private const string Entitlement = "eve_public.entitlement.character.";
    private const string Fitting = "eve_public.cosmetic.ship.logo.";
    private const int Corporation = 1;
    private const int Alliance = 2;

    public void Register(Dictionary<string, GatewayHandler> handlers)
    {
        handlers[Entitlement + "GetAllRequest"] = List;
        Add(Fitting + "Display", (character, payload, token) => Set(character, payload, false, token));
        Add(Fitting + "Clear", (character, payload, token) => Set(character, payload, true, token));
        AddAdmin(Corporation, "corplogo");
        AddAdmin(Alliance, "alliancelogo");

        void AddAdmin(int kind, string family)
        {
            var prefix = Entitlement + "ship.admin." + family + ".";
            Add(prefix + "Grant", (character, payload, token) => Change(character, payload, kind, true, token));
            Add(prefix + "Revoke", (character, payload, token) => Change(character, payload, kind, false, token));
        }

        void Add(string stem, Func<long, byte[], CancellationToken, Task<uint>> invoke)
        {
            handlers[stem + "Request"] = async (request, token) =>
            {
                if (request.CharacterId is not { } character)
                    return new GatewayAnswer(400, "no active character", stem + "Response", []);
                try
                {
                    return new GatewayAnswer(await invoke(character, request.Payload, token), "", stem + "Response", []);
                }
                catch (FormatException)
                {
                    return new GatewayAnswer(400, "invalid ship logo request", stem + "Response", []);
                }
            };
        }
    }

    private async Task<GatewayAnswer> List(GatewayRequest request, CancellationToken token)
    {
        const string response = Entitlement + "GetAllResponse";
        if (request.CharacterId is not { } character)
            return new GatewayAnswer(400, "no active character", response, []);
        var writer = new ProtoWriter();
        foreach (var (shipType, kind) in await logos.EntitlementsAsync(character, token))
        {
            var entry = new ProtoWriter();
            entry.Message(kind, Identifier(character, shipType));
            writer.Message(1, entry.ToArray());
        }
        return new GatewayAnswer(200, "", response, writer.ToArray());
    }

    private async Task<uint> Set(long character, byte[] payload, bool clear, CancellationToken token)
    {
        if (SkillPlanWire.Message(payload, 1) is not { } id)
            return 400;
        var ship = IdOf(id, 1);
        var slot = SkillPlanWire.VarintOf(id, 2);
        if (ship <= 0 || slot is < 0 or > int.MaxValue)
            return 400;
        if (sessions.Of(character) is not { } session || session.GetInt("shipid") != ship)
            return 403;

        int? kind = null;
        if (!clear)
        {
            if (SkillPlanWire.Message(payload, 2) is not { } appearance)
                return 400;
            var alliance = SkillPlanWire.Message(appearance, 1).HasValue;
            var corporation = SkillPlanWire.Message(appearance, 2).HasValue;
            if (alliance == corporation)
                return 400;
            if (await characters.GetAsync(character, token) is not { } owner
                || (alliance ? owner.AllianceId is not > 0 : owner.CorporationId <= 0))
                return 403;
            kind = alliance ? Alliance : Corporation;
        }
        if (!await logos.SetAsync(character, ship, (int)slot, kind, token))
            return 403;
        var fittings = await logos.FittingsAsync(ship, character, CancellationToken.None);
        session.SendNotification("OnShipCosmeticChanged", "clientID", new PyLong(ship), new PyInt(slot),
            kind is { } value ? new PyInt(value) : PyNone.Instance);
        session.SendNotification("OnShipCosmeticsChanged", "charid", new PyLong(ship), PgShipLogoStore.Wire(fittings));
        if (space is not null)
            await space.RefreshShipLogosAsync(session);
        return 200;
    }

    private async Task<uint> Change(long actor, byte[] payload, int kind, bool grant, CancellationToken token)
    {
        if (sessions.Of(actor) is not { } session || !GameMasterRoles.Has(session, GameMasterRoles.Gml))
            return 403;
        if (SkillPlanWire.Message(payload, 1) is not { } entitlement)
            return 400;
        var target = IdOf(entitlement, 1);
        var shipType = IdOf(entitlement, 2);
        if (target <= 0 || shipType is <= 0 or > int.MaxValue)
            return 400;
        if (await characters.GetAsync(target, token) is null || await itemTypes.GetAsync((int)shipType, token) is not { CategoryId: 6 })
            return 404;
        if (await logos.ChangeEntitlementAsync(target, (int)shipType, kind, grant, token))
        {
            Publish(notices, target, (int)shipType, kind, grant, actor);
            if (!grant && sessions.Of(target) is { } pilot && pilot.GetInt("shipid") is > 0 and var ship)
            {
                pilot.SendNotification("OnShipCosmeticsChanged", "charid", new PyLong(ship),
                    PgShipLogoStore.Wire(await logos.FittingsAsync(ship, target, CancellationToken.None)));
                if (space is not null)
                    await space.RefreshShipLogosAsync(pilot);
            }
        }
        return 200;
    }

    internal static void Publish(NoticeHub notices, long character, int shipType, int kind, bool grant, long actor = 0)
    {
        var family = kind == Corporation ? "corplogo" : "alliancelogo";
        var notice = new ProtoWriter();
        if (!grant)
            notice.Message(1, SkillPlanWire.EncodeTypeId(actor));
        notice.Message(grant ? 1 : 2, Identifier(character, shipType));
        notices.Publish(Entitlement + "ship." + family + (grant ? ".GrantedNotice" : ".RevokedNotice"),
            notice.ToArray(), character: character);
    }

    private static long IdOf(ReadOnlyMemory<byte> message, int field) =>
        SkillPlanWire.Message(message, field) is { } id ? SkillPlanWire.VarintOf(id, 1) : 0;

    private static byte[] Identifier(long character, int shipType)
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeTypeId(character));
        writer.Message(2, SkillPlanWire.EncodeTypeId(shipType));
        return writer.ToArray();
    }
}
