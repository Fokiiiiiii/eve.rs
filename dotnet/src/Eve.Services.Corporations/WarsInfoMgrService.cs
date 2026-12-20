using Eve.Characters;
using Eve.Corporations;
using Eve.Macho;
using Eve.Marshal;
using Eve.Relations;

namespace Eve.Services.Corporations;

/// <summary>Read-only projection of war relations into the warsInfoMgr wire contract.</summary>
[Eve.Services.Service("warsInfoMgr")]
public sealed partial class WarsInfoMgrService
{
    private const string WarKind = "war";
    private const string WarAllyKind = "war.ally";
    private const string RowsetName = "carbon.common.script.sys.crowset.CRowset";
    private const long MaxSafeInteger = 9_007_199_254_740_991L;
    private const long FileTimeEpochThreshold = 100_000_000_000_000_000L;
    private static readonly (string Name, int Type)[] WarColumns =
    [
        ("warID", 0x03), ("declaredByID", 0x03), ("againstID", 0x03),
        ("timeDeclared", 0x40), ("timeFinished", 0x40), ("retracted", 0x40),
        ("retractedBy", 0x03), ("timeStarted", 0x40), ("billID", 0x03),
        ("mutual", 0x0b), ("createdFromWarID", 0x03), ("openForAllies", 0x0b),
        ("canBeRetracted", 0x0b), ("reasonEnded", 0x11), ("warHQ", 0x14),
        ("noOfAllies", 0x03), ("reasonStarted", 0x11)
    ];
    private static readonly System.Text.RegularExpressions.Regex PickledInt =
        new(@"(?:^|\n)I(-?\d+)\na", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex PickledLong =
        new(@"(?:^|\n)L(-?\d+)L\na", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private readonly Eve.Relations.RelationStore _relations;
    private readonly Func<long> _nowUnixMs;

    public WarsInfoMgrService(Eve.Relations.RelationStore relations, Func<long> nowUnixMs)
    {
        _relations = relations;
        _nowUnixMs = nowUnixMs;
    }

    [Eve.Services.Method("GetWarsByOwnerID")]
    public async ValueTask<Eve.Marshal.PyValue> GetWarsByOwnerID(Eve.Services.ServiceCall call)
    {
        var ownerId = PositiveId(call.Arg(0)) ?? 0;
        WarRecord[] rows = ownerId == 0 ? [] : await _relations.ReadSnapshotAsync(async (connection, transaction, token) =>
        {
            var ownerWars = await _relations.WarsForOwnerAsync(ownerId, connection, transaction, token);
            var wars = await WithAlliesAsync(_relations, ownerWars, connection, transaction, token);
            return wars.OrderBy(war => war.WarId).ToArray();
        }, call.Cancellation);
        return Eve.Services.ObjectCaching.MethodResult(Rowset(rows), _nowUnixMs(), "15 minutes");
    }

    [Eve.Services.Method("GetWarsByOwners")]
    public async ValueTask<Eve.Marshal.PyValue> GetWarsByOwners(Eve.Services.ServiceCall call)
    {
        var ownerIds = OwnerIds(call.Arg(0));
        var wars = await WarsAsync(call.Cancellation);
        return new Eve.Marshal.PyDict([.. ownerIds.Select(ownerId =>
            new KeyValuePair<Eve.Marshal.PyValue, Eve.Marshal.PyValue>(
                Number(ownerId),
                new Eve.Marshal.PyDict([.. wars.Where(war => Owns(war, ownerId)).OrderBy(war => war.WarId)
                    .Select(war => new KeyValuePair<Eve.Marshal.PyValue, Eve.Marshal.PyValue>(Number(war.WarId), Payload(war)))])))]);
    }

    public async Task<IReadOnlyList<Eve.Marshal.PyValue>> GetCharacterSelectionWarsAsync(
        IReadOnlyList<(long CharacterId, long CorporationId, long? AllianceId)> characters, CancellationToken cancellationToken = default)
    {
        if (characters.Count == 0)
            return [];

        var wars = await WarsAsync(cancellationToken);
        var now = Eve.Services.Py.FileTimeFromUnixMs(_nowUnixMs());
        return [.. characters.SelectMany(character =>
        {
            var ownerId = character.AllianceId is { } allianceId && allianceId > 0 ? allianceId : character.CorporationId;
            return wars.Where(war => war.TimeStarted <= now && (war.TimeFinished is null || war.TimeFinished > now)
                    && ActiveForOwner(war, ownerId, now))
                .OrderBy(war => war.WarId)
                .Select(war => CharacterSelectionPayload(war, character.CharacterId));
        })];
    }

    [Eve.Services.Method("GetWarsRequiringAssistance")]
    public async ValueTask<Eve.Marshal.PyValue> GetWarsRequiringAssistance(Eve.Services.ServiceCall call)
    {
        var ownerId = IntegerValue(call.Arg(0));
        var allDefenders = call.Args.Count == 0;
        if (!allDefenders && ownerId == 0)
        {
            ownerId = PositiveId(call.Session.Get("allianceID")) ?? PositiveId(call.Session.Get("allianceid")) ??
                PositiveId(call.Session.Get("corporationID")) ?? PositiveId(call.Session.Get("corpid")) ?? 0;
            if (ownerId == 0) return new Eve.Marshal.PyList([]);
        }

        var wars = await WarsAsync(call.Cancellation);
        return new Eve.Marshal.PyList([.. wars
            .Where(war => (allDefenders || war.AgainstId == ownerId) && war.OpenForAllies)
            .OrderBy(war => war.WarId)
            .Select(Payload)]);
    }

    [Eve.Services.Method("GetTop50")]
    public async ValueTask<Eve.Marshal.PyValue> GetTop50(Eve.Services.ServiceCall call)
    {
        var maximum = IntegerValue(call.Arg(0));
        if (maximum == 0)
        {
            maximum = MaxSafeInteger;
        }
        var rows = await _relations.ReadSnapshotAsync(async (connection, transaction, token) =>
        {
            var page = await _relations.PageBeforeAsync(WarKind, maximum, 50, connection, transaction, token);
            return await WithAlliesAsync(_relations, page, connection, transaction, token);
        }, call.Cancellation);
        return Eve.Services.ObjectCaching.MethodResult(Rowset(rows), _nowUnixMs(), "15 minutes");
    }

    [Eve.Services.Method("GetPublicWarInfo")]
    public async ValueTask<Eve.Marshal.PyValue> GetPublicWarInfo(Eve.Services.ServiceCall call)
    {
        var argument = call.Arg(0);
        // Scalar callers receive one KeyVal (or None); collection callers receive a list.
        if (argument is not (Eve.Marshal.PyList or Eve.Marshal.PyTuple or Eve.Marshal.PyObjectEx or Eve.Marshal.PyCPickled))
        {
            var scalar = PositiveId(argument);
            if (scalar is null) return Eve.Marshal.PyNone.Instance;
            var war = (await WarsAsync(call.Cancellation)).FirstOrDefault(item => item.WarId == scalar.Value);
            return war is null ? Eve.Marshal.PyNone.Instance : Payload(war);
        }

        // Lists and tuples retain the caller's order and duplicates; sets and pickles
        // continue to use the existing owner-ID decoder.
        var warIds = argument is Eve.Marshal.PyList or Eve.Marshal.PyTuple
            ? Sequence(argument).Select(PositiveId).Where(id => id.HasValue).Select(id => id!.Value).ToArray()
            : OwnerIds(argument).Where(id => id > 0).ToArray();
        if (warIds.Length == 0)
        {
            return new Eve.Marshal.PyList([]);
        }

        var warsById = (await WarsAsync(call.Cancellation)).ToDictionary(war => war.WarId);
        return new Eve.Marshal.PyList([.. warIds
            .Where(warId => warsById.ContainsKey(warId))
            .Select(warId => Payload(warsById[warId]))]);
    }

    [Eve.Services.Method("GetWarsForStructure")]
    public async ValueTask<Eve.Marshal.PyValue> GetWarsForStructure(Eve.Services.ServiceCall call)
    {
        var structureId = PositiveId(call.Arg(0)) ?? 0;
        if (structureId == 0)
        {
            return new Eve.Marshal.PyList([]);
        }

        var wars = await WarsAsync(call.Cancellation);
        return new Eve.Marshal.PyList([.. wars.Where(war => war.WarHqId == structureId)
            .OrderByDescending(war => war.TimeDeclared)
            .ThenBy(war => war.WarId)
            .Select(Payload)]);
    }

    private Task<IReadOnlyList<WarRecord>> WarsAsync(CancellationToken token) => ReadWarsAsync(_relations, token);

    /// <summary>Every war with its allies, read from the war relations (shared with the war registry).</summary>
    internal static async Task<IReadOnlyList<WarRecord>> ReadWarsAsync(Eve.Relations.RelationStore relations, CancellationToken token)
    {
        var warsTask = relations.ListAsync(WarKind, token);
        var alliesTask = relations.ListAsync(WarAllyKind, token);
        await Task.WhenAll(warsTask, alliesTask);
        var allies = alliesTask.Result.GroupBy(row => row.Object)
            .ToDictionary(group => group.Key, group => group.OrderBy(row => row.Subject).ToArray());
        return [.. warsTask.Result.Select(war =>
        {
            allies.TryGetValue(war.Id, out var warAllies);
            return Record(war, warAllies ?? []);
        })];
    }

    private static async Task<IReadOnlyList<WarRecord>> WithAlliesAsync(RelationStore relations,
        IReadOnlyList<Relation> wars, Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        CancellationToken token)
    {
        if (wars.Count == 0) return [];
        var allies = (await relations.ToAnyAsync(WarAllyKind, wars.Select(war => war.Id).ToArray(),
            connection, transaction, token)).ToLookup(ally => ally.Object);
        return [.. wars.Select(war => Record(war, allies[war.Id].ToArray()))];
    }

    internal static async Task<WarRecord?> ReadWarAsync(RelationStore relations, long warId, CancellationToken token)
    {
        var relation = await relations.GetByIdAsync(warId, cancellationToken: token);
        if (relation?.Kind != WarKind) return null;
        return Record(relation, await relations.ToAsync(WarAllyKind, warId, cancellationToken: token));
    }

    internal static WarRecord Record(Eve.Relations.Relation relation, IReadOnlyList<Eve.Relations.Relation> allies)
    {
        using var document = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(relation.AttrsJson) ? "{}" : relation.AttrsJson);
        var attrs = document.RootElement.Clone();
        return new WarRecord(
            relation.Id, relation.Subject, relation.Object,
            FileTime(attrs, "timeDeclared", relation.SinceMs),
            FileTime(attrs, "timeStarted", relation.SinceMs),
            OptionalFileTime(attrs, "timeFinished", relation.UntilMs),
            OptionalFileTime(attrs, "retracted", null),
            OptionalLong(attrs, "retractedBy"),
            OptionalLong(attrs, "billID"),
            Flag(attrs, "mutual"), Flag(attrs, "openForAllies"),
            OptionalLong(attrs, "createdFromWarID"),
            OptionalLong(attrs, "warHQID"),
            OptionalLong(attrs, "warHQ"),
            Integer(attrs, "reasonEnded"), Integer(attrs, "reasonStarted"),
            Number(attrs, "reward"),
            [.. allies.Select(ReadAlly)],
            Flag(attrs, "fightingLegalNotified"));
    }

    private static AllyInfo ReadAlly(Eve.Relations.Relation relation)
    {
        using var document = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(relation.AttrsJson) ? "{}" : relation.AttrsJson);
        var attrs = document.RootElement.Clone();
        return new AllyInfo(relation.Subject, FileTime(attrs, "timeStarted", relation.SinceMs),
            OptionalFileTime(attrs, "timeFinished", relation.UntilMs));
    }

    internal static bool Owns(WarRecord war, long id) =>
        war.DeclaredById == id || war.AgainstId == id || war.Allies.Any(ally => ally.AllyId == id);

    private static bool ActiveForOwner(WarRecord war, long id, long now) =>
        war.DeclaredById == id || war.AgainstId == id ||
        war.Allies.Any(ally => ally.AllyId == id && ally.TimeStarted <= now && (ally.TimeFinished is null || ally.TimeFinished > now));

    private static Eve.Marshal.PyValue Payload(WarRecord war)
    {
        var allies = new Eve.Marshal.PyDict([.. war.Allies.Select(ally =>
            new KeyValuePair<Eve.Marshal.PyValue, Eve.Marshal.PyValue>(
                Number(ally.AllyId),
                Eve.Services.Py.KeyVal(
                    ("allyID", Number(ally.AllyId)),
                    ("timeStarted", Eve.Services.Py.FileTimeLong(ally.TimeStarted)),
                    ("timeFinished", Time(ally.TimeFinished)))))]);

        return Eve.Services.Py.KeyVal(
            ("warID", Number(war.WarId)),
            ("declaredByID", Number(war.DeclaredById)),
            ("againstID", Number(war.AgainstId)),
            ("warHQID", OptionalNumber(war.WarHqId)),
            ("warHQ", OptionalNumber(war.WarHqId)),
            ("timeDeclared", Eve.Services.Py.FileTimeLong(war.TimeDeclared)),
            ("timeStarted", Eve.Services.Py.FileTimeLong(war.TimeStarted)),
            ("timeFinished", Time(war.TimeFinished)),
            ("retracted", Time(war.Retracted)),
            ("retractedBy", OptionalNumber(war.RetractedBy)),
            ("billID", OptionalNumber(war.BillId)),
            ("mutual", new Eve.Marshal.PyInt(war.Mutual ? 1 : 0)),
            ("openForAllies", new Eve.Marshal.PyInt(war.OpenForAllies ? 1 : 0)),
            ("createdFromWarID", OptionalNumber(war.CreatedFromWarId)),
            ("reward", Eve.Services.Py.Number(war.Reward)),
            ("allies", allies));
    }

    private static Eve.Marshal.PyValue CharacterSelectionPayload(WarRecord war, long characterId)
    {
        var fields = ((Eve.Marshal.PyDict)((Eve.Marshal.PyObject)Payload(war)).Args).Entries;
        return Eve.Services.Py.KeyVal(fields.Append(
            new KeyValuePair<Eve.Marshal.PyValue, Eve.Marshal.PyValue>(new Eve.Marshal.PyStr("characterID"), Number(characterId))));
    }

    private static Eve.Marshal.PyValue Rowset(IReadOnlyList<WarRecord> wars)
    {
        var descriptor = Eve.Marshal.Descriptor.FromHeader(new Eve.Marshal.PyObjectEx(
            Eve.Marshal.ObjectExKind.Ex1,
            Eve.Services.Py.Tuple(new Eve.Marshal.PyToken("blue.DBRowDescriptor"),
                Eve.Services.Py.Tuple(Eve.Services.Py.Tuple([.. WarColumns.Select(column =>
                    (Eve.Marshal.PyValue)Eve.Services.Py.Tuple(new Eve.Marshal.PyStr(column.Name), new Eve.Marshal.PyInt(column.Type)))]))),
            [], []));
        var header = Eve.Services.Py.Tuple(
            Eve.Services.Py.Tuple(new Eve.Marshal.PyToken(RowsetName)),
            Eve.Services.Py.Dict(("header", descriptor.Header)));
        var rows = wars.Select(war => (Eve.Marshal.PyValue)new Eve.Marshal.PyPackedRow(descriptor,
        [
            Number(war.WarId), Number(war.DeclaredById), Number(war.AgainstId),
            Eve.Services.Py.FileTimeLong(war.TimeDeclared), Time(war.TimeFinished), Time(war.Retracted),
            OptionalNumber(war.RetractedBy), Eve.Services.Py.FileTimeLong(war.TimeStarted), OptionalNumber(war.BillId),
            new Eve.Marshal.PyInt(war.Mutual ? 1 : 0), OptionalNumber(war.CreatedFromWarId),
            new Eve.Marshal.PyInt(war.OpenForAllies ? 1 : 0),
            new Eve.Marshal.PyInt(war.TimeFinished is null && war.Retracted is null ? 1 : 0),
            new Eve.Marshal.PyInt(war.ReasonEnded), OptionalNumber(war.WarHqId ?? war.WarHq),
            new Eve.Marshal.PyInt(war.Allies.Count), new Eve.Marshal.PyInt(war.ReasonStarted)
        ]));
        return new Eve.Marshal.PyObjectEx(Eve.Marshal.ObjectExKind.Ex2, header, [.. rows], []);
    }

    private static long? PositiveId(Eve.Marshal.PyValue? value)
    {
        var id = IntegerValue(value);
        return id > 0 ? id : null;
    }

    private static long IntegerValue(Eve.Marshal.PyValue? value) => value switch
    {
        Eve.Marshal.PyInt integer => integer.Value,
        Eve.Marshal.PyLong integer => integer.Value,
        Eve.Marshal.PyBool boolean => boolean.Value ? 1 : 0,
        Eve.Marshal.PyReal number when double.IsFinite(number.Value) && number.Value >= long.MinValue && number.Value <= long.MaxValue => (long)number.Value,
        Eve.Marshal.PyStr text when long.TryParse(text.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        Eve.Marshal.PyWString text when long.TryParse(text.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        Eve.Marshal.PyToken text when long.TryParse(text.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => 0
    };

    private static long[] OwnerIds(Eve.Marshal.PyValue raw)
    {
        IEnumerable<Eve.Marshal.PyValue> values = raw switch
        {
            Eve.Marshal.PyList list => list.Items,
            Eve.Marshal.PyTuple tuple => tuple.Items,
            Eve.Marshal.PyObjectEx { Kind: Eve.Marshal.ObjectExKind.Ex1, Header: Eve.Marshal.PyTuple header }
                when header.Items.Count > 1 && IsSetName(header.Items[0]) =>
                    header.Items[1] is Eve.Marshal.PyTuple args && args.Items.Count > 0 ? Sequence(args.Items[0]) : [],
            Eve.Marshal.PyCPickled pickle => PickledOwnerIds(pickle),
            _ => []
        };
        return [.. values.Select(IntegerValue).Where(id => id != 0).Distinct()];
    }

    private static bool IsSetName(Eve.Marshal.PyValue value) =>
        value is Eve.Marshal.PyToken token && token.Value is "__builtin__.set" or "builtins.set";

    private static IEnumerable<Eve.Marshal.PyValue> Sequence(Eve.Marshal.PyValue value) => value switch
    {
        Eve.Marshal.PyList list => list.Items,
        Eve.Marshal.PyTuple tuple => tuple.Items,
        _ => []
    };

    private static IEnumerable<Eve.Marshal.PyValue> PickledOwnerIds(Eve.Marshal.PyCPickled pickle)
    {
        var text = System.Text.Encoding.ASCII.GetString(pickle.Value.Span);
        if (!text.Contains("set\n", StringComparison.Ordinal) ||
            (!text.Contains("c__builtin__\nset\n", StringComparison.Ordinal) &&
             !text.Contains("cbuiltins\nset\n", StringComparison.Ordinal)))
        {
            return [];
        }

        var values = new List<Eve.Marshal.PyValue>();
        foreach (System.Text.RegularExpressions.Match match in PickledInt.Matches(text))
        {
            if (long.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                values.Add(new Eve.Marshal.PyLong(value));
            }
        }
        foreach (System.Text.RegularExpressions.Match match in PickledLong.Matches(text))
        {
            if (long.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                values.Add(new Eve.Marshal.PyLong(value));
            }
        }
        return values;
    }

    private static Eve.Marshal.PyValue Number(long value) => Eve.Services.Py.Number(value);
    private static Eve.Marshal.PyValue OptionalNumber(long? value) => value is { } id ? Number(id) : Eve.Marshal.PyNone.Instance;
    private static Eve.Marshal.PyValue Time(long? value) => value is { } filetime ? Eve.Services.Py.FileTimeLong(filetime) : Eve.Marshal.PyNone.Instance;

    private static long FileTime(System.Text.Json.JsonElement attrs, string key, long fallbackUnixMs) =>
        TryLong(attrs, key, out var value) ? NormalizeTime(value) : Eve.Services.Py.FileTimeFromUnixMs(fallbackUnixMs);

    private static long? OptionalFileTime(System.Text.Json.JsonElement attrs, string key, long? fallbackUnixMs)
    {
        if (TryLong(attrs, key, out var value))
        {
            return value == 0 ? null : NormalizeTime(value);
        }
        return fallbackUnixMs is { } unixMs ? Eve.Services.Py.FileTimeFromUnixMs(unixMs) : null;
    }

    private static long NormalizeTime(long value) =>
        value == 0 || value >= FileTimeEpochThreshold ? value : Eve.Services.Py.FileTimeFromUnixMs(value);

    private static long? OptionalLong(System.Text.Json.JsonElement attrs, string key) =>
        TryLong(attrs, key, out var value) && value != 0 ? value : null;

    private static int Integer(System.Text.Json.JsonElement attrs, string key) =>
        TryLong(attrs, key, out var value) && value is >= int.MinValue and <= int.MaxValue ? (int)value : 0;

    private static double Number(System.Text.Json.JsonElement attrs, string key)
    {
        if (TryProperty(attrs, key, out var value))
        {
            if (value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number))
            {
                return number;
            }
            if (value.ValueKind == System.Text.Json.JsonValueKind.String &&
                double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out number) &&
                double.IsFinite(number))
            {
                return number;
            }
        }
        return 0;
    }

    private static bool Flag(System.Text.Json.JsonElement attrs, string key)
    {
        if (!TryProperty(attrs, key, out var value))
        {
            return false;
        }
        return value.ValueKind switch
        {
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False or System.Text.Json.JsonValueKind.Null => false,
            System.Text.Json.JsonValueKind.Number => value.TryGetDouble(out var number) && number != 0,
            System.Text.Json.JsonValueKind.String => bool.TryParse(value.GetString(), out var boolean)
                ? boolean
                : long.TryParse(value.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var integer) && integer != 0,
            _ => false
        };
    }

    private static bool TryLong(System.Text.Json.JsonElement attrs, string key, out long value)
    {
        if (TryProperty(attrs, key, out var element))
        {
            if (element.ValueKind == System.Text.Json.JsonValueKind.Number && element.TryGetInt64(out value))
            {
                return true;
            }
            if (element.ValueKind == System.Text.Json.JsonValueKind.String &&
                long.TryParse(element.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool TryProperty(System.Text.Json.JsonElement attrs, string key, out System.Text.Json.JsonElement value)
    {
        if (attrs.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var property in attrs.EnumerateObject())
            {
                if (property.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    internal sealed record WarRecord(long WarId, long DeclaredById, long AgainstId, long TimeDeclared,
        long TimeStarted, long? TimeFinished, long? Retracted, long? RetractedBy, long? BillId,
        bool Mutual, bool OpenForAllies, long? CreatedFromWarId, long? WarHqId, long? WarHq,
        int ReasonEnded, int ReasonStarted, double Reward, IReadOnlyList<AllyInfo> Allies, bool FightingLegalNotified);

    internal sealed record AllyInfo(long AllyId, long TimeStarted, long? TimeFinished);
}
