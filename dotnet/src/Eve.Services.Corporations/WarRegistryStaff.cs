using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Marshal;
using Eve.Relations;

namespace Eve.Services.Corporations;

public sealed partial class WarRegistryService
{
    [Method("GMSetDeclareTime")] public ValueTask<PyValue> GMSetDeclareTime(ServiceCall call) => StaffChangeAsync(call);
    [Method("GMSetWarFinishTime")] public ValueTask<PyValue> GMSetWarFinishTime(ServiceCall call) => StaffChangeAsync(call);
    [Method("GMJoinDefender")] public ValueTask<PyValue> GMJoinDefender(ServiceCall call) => StaffChangeAsync(call);
    [Method("GMActivateDefender")] public ValueTask<PyValue> GMActivateDefender(ServiceCall call) => StaffChangeAsync(call);
    [Method("GMDeactivateDefender")] public ValueTask<PyValue> GMDeactivateDefender(ServiceCall call) => StaffChangeAsync(call);
    [Method("GMExtendAllyContract")] public ValueTask<PyValue> GMExtendAllyContract(ServiceCall call) => StaffChangeAsync(call);

    private ValueTask<PyValue> StaffChangeAsync(ServiceCall call)
    {
        GameMasterRoles.Require(call.Session, GameMasterRoles.Gml);
        if (staffAudit is null || call.Session.CharacterId is not > 0 || EntityOf(call.Session) <= 0)
            throw MachoErrors.Notice("War administration unavailable.");
        var count = call.Method is "GMJoinDefender" or "GMExtendAllyContract" ? 3 : 2;
        if (call.Args.Count != count || call.Args.Any(a => WireRead.Integer(a) is not > 0))
            throw MachoErrors.Notice("Invalid war arguments.");
        var args = call.Args.Select(a => WireRead.Integer(a)!.Value).ToArray();
        return staffAudit(call, $"warRegistry.{call.Method}", string.Join(" ", args), () => ApplyStaffChangeAsync(call, args));
    }

    private async ValueTask<PyValue> ApplyStaffChangeAsync(ServiceCall call, long[] args)
    {
        var ct = call.Cancellation;
        var entity = EntityOf(call.Session);
        var warId = args[0];
        var value = args[1];
        var allyKind = RelationKinds.WarAlly.Name;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var lookup = await relations.GetByIdAsync(warId, connection, tx, ct);
        if (lookup?.Kind != WarKind) throw MachoErrors.Notice("War not found.");
        var current = await relations.GetAsync(WarKind, lookup.Subject, lookup.Object, connection, tx, ct, forUpdate: true);
        if (current?.Id != warId) throw MachoErrors.Notice("War has changed.");
        var war = WarsInfoMgrService.Record(current, await relations.ToAsync(allyKind, warId, connection, tx, ct));
        var now = Py.FileTimeFromUnixMs(nowMs());
        if (war.TimeFinished <= now || current.UntilMs <= UnixMsFromFileTime(now))
            throw MachoErrors.Notice("War has ended.");
        var party = entity == war.DeclaredById || entity == war.AgainstId;
        if (call.Method is "GMSetDeclareTime" or "GMSetWarFinishTime")
        {
            if (!party || value < FileTimeEpoch || value > DateTime.MaxValue.ToFileTimeUtc())
                throw MachoErrors.Notice("Invalid war party or time.");
            var attrs = JsonNode.Parse(current.AttrsJson)!.AsObject();
            var until = current.UntilMs;
            if (call.Method == "GMSetDeclareTime")
            {
                var start = checked(value + (war.TimeStarted - war.TimeDeclared));
                if (start < value || start >= war.TimeFinished || start > DateTime.MaxValue.ToFileTimeUtc())
                    throw MachoErrors.Notice("Invalid war start.");
                attrs["timeDeclared"] = value.ToString(CultureInfo.InvariantCulture);
                attrs["timeStarted"] = start.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                // The client's Force Finish action deliberately supplies yesterday.
                attrs["timeFinished"] = value.ToString(CultureInfo.InvariantCulture);
                until = UnixMsFromFileTime(value);
                if (value <= now && war.BillId is { } bill)
                    await negotiations.InvalidateUnpaidWarBillAsync(connection, tx, bill, warId, ct);
            }
            await relations.SetAsync(connection, tx, WarKind, current.Subject, current.Object, current.Value,
                call.Method, attrs, until, ct);
            current = (await relations.GetByIdAsync(warId, connection, tx, ct))!;
        }
        else
        {
            var joining = call.Method == "GMJoinDefender";
            var allyId = joining ? args[2] : value;
            var existing = await relations.GetAsync(allyKind, allyId, warId, connection, tx, ct, forUpdate: true);
            var ally = war.Allies.FirstOrDefault(a => a.AllyId == allyId);
            if (joining)
            {
                if (party || entity != allyId || value != war.DeclaredById || existing is not null)
                    throw MachoErrors.Notice("Invalid defender.");
            }
            else if (existing is null || ally is null || ally.TimeFinished <= now)
                throw MachoErrors.Notice("Ally contract not found.");

            if (call.Method == "GMDeactivateDefender")
            {
                await relations.EndAsync(connection, tx, allyKind, allyId, warId, call.Method, ct);
            }
            else
            {
                var start = joining ? now + 4 * TicksPerHour : ally!.TimeStarted;
                var finish = joining ? now + 14 * TicksPerDay : ally!.TimeFinished ?? throw MachoErrors.Notice("Missing contract end.");
                if (call.Method == "GMActivateDefender") start = Math.Min(start, now);
                if (call.Method == "GMExtendAllyContract")
                {
                    if (args[2] > DateTime.MaxValue.ToFileTimeUtc() - finish) throw MachoErrors.Notice("Invalid extension.");
                    finish += args[2];
                }
                finish = Math.Min(finish, war.TimeFinished ?? long.MaxValue);
                if (finish <= start || (call.Method == "GMExtendAllyContract" && finish <= ally!.TimeFinished))
                    throw MachoErrors.Notice("The contract cannot outlast the war.");
                var attrs = existing is null ? new JsonObject() : JsonNode.Parse(existing.AttrsJson)!.AsObject();
                attrs["side"] = "defender";
                attrs["timeStarted"] = start.ToString(CultureInfo.InvariantCulture);
                attrs["timeFinished"] = finish.ToString(CultureInfo.InvariantCulture);
                await relations.SetAsync(connection, tx, allyKind, allyId, warId, 1, call.Method, attrs, UnixMsFromFileTime(finish), ct);
            }
        }
        var changed = WarsInfoMgrService.Record(current, await relations.ToAsync(allyKind, warId, connection, tx, ct));
        await tx.CommitAsync(ct);
        CorporationNotificationAdapter.WarChanged(sessions, call, changed.DeclaredById, changed.AgainstId,
            Payload(changed), war.Allies.Select(a => a.AllyId));
        return PyNone.Instance;
    }
}
