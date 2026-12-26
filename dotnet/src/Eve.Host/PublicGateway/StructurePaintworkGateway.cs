using System.Security.Cryptography;
using Eve.Corporations;
using Eve.Data;
using Eve.Events;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Wallet;
using Eve.Structures;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.PublicGateway;

internal sealed class StructurePaintworkGateway(
    NpgsqlDataSource source, string schema, StructureStore structures, CorporationStore corporations, LoyaltyPointStore loyalty,
    CharacterSessions sessions, NoticeHub notices, EventBus events, Func<long> now, long pricePerMonth)
{
    private const string Paint = "eve_public.cosmetic.structure.paintwork.api.";
    private const string License = "eve_public.cosmetic.structure.paintwork.license.api.";
    private const long HeraldryIssuer = 1_000_419;
    private const long Month = 30 * 24 * 60 * 60;
    private const string ExpiryJob = "structure.paintwork.expire";
    private const string ChangedTopic = "structure.paintwork.changed";
    private const string Columns = "structure_id, license_id, corporation_id, activator_id, solar_system_id, issued_ms, duration_seconds, paintwork";
    private static readonly int[] EligibleTypes = [35832, 35833, 35834, 35825, 35826, 35827, 35835, 35836, 35840, 37534, 35841];
    private static readonly long[] Durations = [Month, 3 * Month, 6 * Month];
    private readonly SemaphoreSlim _mutations = new(1, 1);

    private sealed record Paintwork(long Structure, Guid Licence, long Corporation, long Activator, int SolarSystem, long IssuedMs, long Duration, byte[] Layout);

    private sealed record PaintworkNotice(long Structure, int System, byte[] Layout);
    private sealed record PaintworkChange(LoyaltyPointChange? Balance, IReadOnlyList<PaintworkNotice> Notices);

    public void RegisterNotices() => events.Subscribe("structure.paintwork.notices", [ChangedTopic], (context, ct) =>
    {
        var change = context.Event.Payload<PaintworkChange>()!;
        context.AfterCommit(_ =>
        {
            if (change.Balance is { } balance)
                LoyaltyPointAnnouncer.Notify(sessions, balance);
            foreach (var notice in change.Notices)
                Announce(notice.Structure, notice.System, notice.Layout);
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    });

    private async Task CommitChangeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PaintworkChange change, CancellationToken token)
    {
        await events.PublishInTransactionAsync(connection, transaction, ChangedTopic, change, cancellationToken: token);
        await transaction.CommitAsync(token);
        events.Wake();
    }

    public void Register(Dictionary<string, GatewayHandler> handlers)
    {
        Add(Paint + "Get", GetPaint);
        Add(Paint + "GetAllInSolarSystem", GetSystem);
        Add(License + "Get", GetLicense);
        Add(License + "GetAllOwnedByCorporation", ListLicenses);
        Add(License + "GetCatalogue", (_, _, _) => Task.FromResult<(uint, byte[])>((200, Catalogue())));
        AddRequest(License + "Issue", (actor, request, token) => Issue(actor, request, false, token));
        Add(License + "Revoke", (actor, payload, token) => Revoke(actor, payload, false, token));
        AddRequest(License + "admin.Issue", (actor, request, token) => Issue(actor, request, true, token));
        Add(License + "admin.Revoke", (actor, payload, token) => Revoke(actor, payload, true, token));

        void Add(string stem, Func<long, byte[], CancellationToken, Task<(uint Status, byte[] Payload)>> handler) =>
            AddRequest(stem, (actor, request, token) => handler(actor, request.Payload, token));

        void AddRequest(string stem, Func<long, GatewayRequest, CancellationToken, Task<(uint Status, byte[] Payload)>> handler)
        {
            handlers[stem + "Request"] = async (request, token) =>
            {
                var response = stem + "Response";
                if (request.CharacterId is not { } actor || actor <= 0)
                    return new GatewayAnswer(400, "no active character", response, []);
                try
                {
                    var (status, payload) = await handler(actor, request, token);
                    return new GatewayAnswer(status, "", response, payload);
                }
                catch (Exception error) when (error is FormatException or OverflowException)
                {
                    return new GatewayAnswer(400, "invalid paintwork request", response, []);
                }
            };
        }
    }

    public Task RegisterExpiryAsync(DurableScheduler scheduler)
    {
        scheduler.Register(ExpiryJob, async (_, token) => await ExpireAsync(token));
        return scheduler.EnsureRecurringAsync(ExpiryJob, "all", TimeSpan.FromMinutes(1));
    }

    private async Task ExpireAsync(CancellationToken token)
    {
        await _mutations.WaitAsync(token);
        try
        {
            var expired = new List<PaintworkNotice>();
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await using (var command = Sql.Command(connection, transaction,
                Q("DELETE FROM {schema}.structure_paintworks WHERE expires_ms <= $1 RETURNING structure_id, solar_system_id"), now()))
            await using (var reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                    expired.Add(new PaintworkNotice(reader.GetInt64(0), reader.GetInt32(1), []));
            if (expired.Count == 0)
                return;
            await CommitChangeAsync(connection, transaction, new PaintworkChange(null, expired), token);
        }
        finally
        {
            _mutations.Release();
        }
    }

    private async Task<(uint, byte[])> Issue(long actor, GatewayRequest request, bool admin, CancellationToken token)
    {
        var payload = request.Payload;
        Guid? requestId = request.CorrelationUuid.Length == 16 ? new Guid(request.CorrelationUuid, bigEndian: true) : null;
        var operation = admin ? "structure.paintwork.admin.issue" : "structure.paintwork.issue";
        var requested = SkillPlanWire.Messages(payload, 3).Select(value => SkillPlanWire.VarintOf(value, 1)).Distinct().Order().ToArray();
        if (requested.Length == 0 || requested[0] <= 0 || SkillPlanWire.Message(payload, 1) is not { } layout
            || SkillPlanWire.Message(payload, 2) is not { } period || SkillPlanWire.VarintOf(period, 2) != 0
            || !Durations.Contains(SkillPlanWire.VarintOf(period, 1)))
            return (400, []);
        var duration = SkillPlanWire.VarintOf(period, 1);
        var colors = Normalize(layout);
        if (colors is null)
            return (400, []);
        var unitPrice = Price(duration);
        if (admin && SkillPlanWire.VarintOf(payload, 4) == 0 && SkillPlanWire.Message(payload, 5) is { } price)
        {
            if (IdOf(price, 2) != HeraldryIssuer || SkillPlanWire.VarintOf(price, 1) < 0)
                return (400, []);
            unitPrice = SkillPlanWire.VarintOf(price, 1);
        }
        var total = checked(unitPrice * requested.Length);
        var issued = new List<Paintwork>(requested.Length);
        LoyaltyPointChange? balance = null;
        await _mutations.WaitAsync(token);
        try
        {
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            var timestamp = now();
            if (requestId is { } key)
            {
                var fingerprint = Convert.ToHexString(SHA256.HashData(payload));
                if (await Sql.ExecuteAsync(connection, transaction, Q("""
                    INSERT INTO {schema}.skinr_request_receipts (character_id, operation, request_id, fingerprint, created_ms)
                    VALUES ($1, $2, $3, $4, $5) ON CONFLICT DO NOTHING
                    """), token, actor, operation, key, fingerprint, timestamp) == 0)
                {
                    await using var command = Sql.Command(connection, transaction, Q("""
                        SELECT fingerprint, response_payload FROM {schema}.skinr_request_receipts
                        WHERE character_id = $1 AND operation = $2 AND request_id = $3
                        """), actor, operation, key);
                    await using var reader = await command.ExecuteReaderAsync(token);
                    if (!await reader.ReadAsync(token) || reader.GetString(0) != fingerprint)
                        return (409, []);
                    return (200, reader.GetFieldValue<byte[]>(1));
                }
            }

            var member = await corporations.MemberAsync(actor, token);
            if (member is null || !await CanManage(actor, member.CorporationId, admin, token))
                return (401, []);
            var expires = checked(timestamp + duration * 1000);
            foreach (var id in requested)
            {
                var structure = await structures.GetAsync(connection, transaction, id, forUpdate: true, token);
                if (structure is null || !Displayable(structure))
                    return (404, []);
                if (structure.OwnerCorporationId != member.CorporationId)
                    return (403, []);
                issued.Add(new Paintwork(id, Guid.NewGuid(), member.CorporationId, actor, structure.SolarSystemId, timestamp, duration, colors));
            }
            if (total > 0)
            {
                var wallet = new LoyaltyHolder(LoyaltyHolderKind.Corporation, member.CorporationId);
                try
                {
                    balance = await loyalty.ApplyAsync(connection, transaction, wallet, HeraldryIssuer, -total,
                        "Structure paintwork", $"structure-paintwork:{issued[0].Licence:N}", token);
                }
                catch (InsufficientLoyaltyPointsException)
                {
                    return (402, []);
                }
            }
            foreach (var work in issued)
                await Sql.ExecuteAsync(connection, transaction, Q("""
                    INSERT INTO {schema}.structure_paintworks (structure_id, license_id, corporation_id, activator_id, solar_system_id, issued_ms, duration_seconds, paintwork, expires_ms)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
                    ON CONFLICT (structure_id) DO UPDATE SET license_id = EXCLUDED.license_id, corporation_id = EXCLUDED.corporation_id,
                        activator_id = EXCLUDED.activator_id, solar_system_id = EXCLUDED.solar_system_id, issued_ms = EXCLUDED.issued_ms,
                        duration_seconds = EXCLUDED.duration_seconds, paintwork = EXCLUDED.paintwork, expires_ms = EXCLUDED.expires_ms
                    """), token, work.Structure, work.Licence, work.Corporation, work.Activator, work.SolarSystem, work.IssuedMs,
                    work.Duration, work.Layout, expires);
            var response = new ProtoWriter();
            foreach (var work in issued)
                response.Message(1, LicenseEntry(work, includeStructure: true));
            var result = response.ToArray();
            if (requestId is { } receiptId)
                await Sql.ExecuteAsync(connection, transaction, Q("""
                    UPDATE {schema}.skinr_request_receipts SET response_payload = $4
                    WHERE character_id = $1 AND operation = $2 AND request_id = $3
                    """), token, actor, operation, receiptId, result);
            await CommitChangeAsync(connection, transaction,
                new PaintworkChange(balance, [.. issued.Select(work => new PaintworkNotice(work.Structure, work.SolarSystem, work.Layout))]), token);
            return (200, result);
        }
        finally
        {
            _mutations.Release();
        }
    }

    private async Task<(uint, byte[])> Revoke(long actor, byte[] payload, bool admin, CancellationToken token)
    {
        var id = ReadGuid(payload);
        var member = await corporations.MemberAsync(actor, token);
        if (id == Guid.Empty)
            return (400, []);
        if (member is null || !await CanManage(actor, member.CorporationId, admin, token))
            return (401, []);

        await _mutations.WaitAsync(token);
        try
        {
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            PaintworkNotice notice;
            await using (var command = Sql.Command(connection, transaction,
                Q("DELETE FROM {schema}.structure_paintworks WHERE license_id = $1 AND corporation_id = $2 RETURNING structure_id, solar_system_id"),
                id, member.CorporationId))
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                if (!await reader.ReadAsync(token))
                    return (404, []);
                notice = new PaintworkNotice(reader.GetInt64(0), reader.GetInt32(1), []);
            }
            await CommitChangeAsync(connection, transaction, new PaintworkChange(null, [notice]), token);
            return (200, []);
        }
        finally
        {
            _mutations.Release();
        }
    }

    private async Task<(uint, byte[])> GetLicense(long actor, byte[] payload, CancellationToken token)
    {
        var id = ReadGuid(payload);
        if (id == Guid.Empty)
            return (400, []);
        if (await corporations.MemberAsync(actor, token) is not { } member)
            return (403, []);
        var rows = await Active("license_id = $2 AND corporation_id = $3", token, id, member.CorporationId);
        if (rows is not [var work])
            return (404, []);
        var writer = new ProtoWriter();
        writer.Message(2, Attributes(work));
        return (200, writer.ToArray());
    }

    private async Task<(uint, byte[])> ListLicenses(long actor, byte[] payload, CancellationToken token)
    {
        if (await corporations.MemberAsync(actor, token) is not { } member)
            return (403, []);
        var writer = new ProtoWriter();
        foreach (var work in await Active("corporation_id = $2 ORDER BY structure_id", token, member.CorporationId))
            writer.Message(1, LicenseEntry(work));
        return (200, writer.ToArray());
    }

    private async Task<(uint, byte[])> GetPaint(long actor, byte[] payload, CancellationToken token)
    {
        var structure = IdOf(payload, 1);
        var system = IdOf(payload, 2);
        if (structure <= 0 || system <= 0)
            return (400, []);
        var rows = await Active("structure_id = $2", token, structure);
        if (rows is not [var work] || work.SolarSystem != system || !await IsVisible(work, token))
            return (404, []);
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeIdentifier(work.Licence));
        writer.Message(2, work.Layout);
        return (200, writer.ToArray());
    }

    private async Task<(uint, byte[])> GetSystem(long actor, byte[] payload, CancellationToken token)
    {
        if (SystemOf(actor) is not { } system || system <= 0)
            return (200, []);
        var writer = new ProtoWriter();
        foreach (var work in await Active("solar_system_id = $2 ORDER BY structure_id", token, (int)system))
            if (await IsVisible(work, token))
                writer.Message(1, PaintEntry(work.Structure, work.Layout));
        return (200, writer.ToArray());
    }

    private async Task<bool> CanManage(long actor, long corporation, bool admin, CancellationToken token)
    {
        if (admin)
            return sessions.Of(actor) is { } session && GameMasterRoles.Has(session, GameMasterRoles.Gml);
        if (await corporations.GetAsync(corporation, token) is not { IsNpc: false, Deleted: false } owner
            || await corporations.MemberAsync(actor, token) is not { } member || member.CorporationId != corporation)
            return false;
        var roles = CorporationRoles.Session(owner, member, null, await corporations.TitlesAsync(corporation, token));
        return (roles.CorpRole & (CorporationRoles.Director | CorporationRoles.BrandManager)) != 0;
    }

    private static bool Displayable(StructureRecord structure) =>
        EligibleTypes.Contains(structure.TypeId) && structure.Snapshot is
        {
            DestroyedMs: 0, UnanchorEndsMs: 0, Upkeep: UpkeepState.FullPower, OnlineServices: > 0,
            State: StructureState.ShieldVulnerable or StructureState.ArmorReinforce or StructureState.ArmorVulnerable
                or StructureState.HullReinforce or StructureState.HullVulnerable,
        };

    private async Task<bool> IsVisible(Paintwork work, CancellationToken token) =>
        await structures.GetAsync(work.Structure, token) is { } current
        && current.SolarSystemId == work.SolarSystem && current.OwnerCorporationId == work.Corporation && Displayable(current);

    private Task<List<Paintwork>> Active(string where, CancellationToken token, params object[] fields) =>
        Read("SELECT " + Columns + " FROM {schema}.structure_paintworks WHERE expires_ms > $1 AND " + where,
            token, [now(), .. fields]);

    private async Task<List<Paintwork>> Read(string sql, CancellationToken token, params object[] fields)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var command = Sql.Command(connection, null, Q(sql), fields);
        await using var reader = await command.ExecuteReaderAsync(token);
        var result = new List<Paintwork>();
        while (await reader.ReadAsync(token))
            result.Add(new Paintwork(reader.GetInt64(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetInt64(3),
                reader.GetInt32(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetFieldValue<byte[]>(7)));
        return result;
    }

    private byte[] Catalogue()
    {
        var response = new ProtoWriter();
        foreach (var type in EligibleTypes)
        foreach (var duration in Durations)
        {
            var item = new ProtoWriter();
            item.Message(1, Id(type));
            item.Message(2, Id(duration));
            var price = new ProtoWriter();
            price.Uint(1, (ulong)Price(duration));
            price.Message(2, Id(HeraldryIssuer));
            item.Message(3, price.ToArray());
            response.Message(1, item.ToArray());
        }
        return response.ToArray();
    }

    private static byte[]? Normalize(ReadOnlyMemory<byte> input)
    {
        var output = new ProtoWriter();
        var painted = false;
        for (var number = 5; number <= 7; number++)
        {
            var slot = new ProtoWriter();
            if (SkillPlanWire.Message(input, number) is { } value
                && ProtoReader.Fields(value).LastOrDefault(field => field.WireType == 0 && field.Number is 1 or 2)
                    is { Number: 1, Scalar: > 0 and <= uint.MaxValue } paint)
            {
                slot.Uint(1, paint.Scalar);
                painted = true;
            }
            else
            {
                slot.Bool(2, true);
            }
            output.Message(number, slot.ToArray());
        }
        return painted ? output.ToArray() : null;
    }

    private void Announce(long structure, int system, byte[] paint)
    {
        var encoded = PaintEntry(structure, paint);
        foreach (var character in notices.ConnectedCharacters())
            if (SystemOf(character) == system)
                notices.Publish(Paint + "SetNotice", encoded, character: character);
    }

    private long Price(long duration) => checked(pricePerMonth * (duration / Month));
    private string Q(string sql) => Sql.In(schema, sql);
    private long? SystemOf(long actor) => sessions.Of(actor) is { } session
        ? session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid")
        : null;
    private static byte[] Id(long id) => SkillPlanWire.EncodeTypeId(id);
    private static long IdOf(ReadOnlyMemory<byte> payload, int number) =>
        SkillPlanWire.Message(payload, number) is { } value ? SkillPlanWire.VarintOf(value, 1) : 0;
    private static Guid ReadGuid(ReadOnlyMemory<byte> payload) =>
        SkillPlanWire.Message(payload, 1) is { } value ? SkillPlanWire.IdentifierOf(value) : Guid.Empty;

    private static byte[] PaintEntry(long structure, byte[] paint)
    {
        var writer = new ProtoWriter();
        writer.Message(1, Id(structure));
        writer.Message(2, paint);
        return writer.ToArray();
    }

    private static byte[] LicenseEntry(Paintwork work, bool includeStructure = false)
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeIdentifier(work.Licence));
        writer.Message(2, Attributes(work));
        if (includeStructure)
            writer.Message(3, Id(work.Structure));
        return writer.ToArray();
    }

    private static byte[] Attributes(Paintwork work)
    {
        var writer = new ProtoWriter();
        writer.Message(1, Id(work.Corporation));
        writer.Message(2, Id(work.Activator));
        writer.Message(3, Id(work.IssuedMs / 1000));
        writer.Message(4, Id(work.Duration));
        writer.Message(5, Id(work.Structure));
        return writer.ToArray();
    }
}
