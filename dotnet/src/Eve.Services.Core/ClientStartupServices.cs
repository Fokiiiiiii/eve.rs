using System.IO.Compression;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

[Service("securityMgr")]
public sealed partial class SecurityMgrService
{
    public static Descriptor ModifiedSystemsDescriptor { get; } = Descriptor.FromHeader(
        new PyObjectEx(ObjectExKind.Ex1,
            Py.Tuple(new PyToken("blue.DBRowDescriptor"), Py.Tuple(Py.Tuple(
                Py.Tuple(new PyStr("solarSystemID"), new PyInt(0x03)),
                Py.Tuple(new PyStr("security"), new PyInt(0x05)),
                Py.Tuple(new PyStr("modifiedSecurity"), new PyInt(0x05))))), [], []));

    private static PyValue EmptyModifiedSystems()
    {
        return new PyObjectEx(ObjectExKind.Ex2,
            Py.Tuple(Py.Tuple(new PyToken("carbon.common.script.sys.crowset.CIndexedRowset")),
                Py.Dict(("header", ModifiedSystemsDescriptor.Header), ("columnName", new PyStr("solarSystemID")))), [], []);
    }

    [Method("get_modified_systems")]
    public PyValue GetModifiedSystems(ServiceCall call)
    {
        if (call.Args.Count != 0 || call.Kwargs is not PyNone)
            throw MachoErrors.ThrowUserError("SECURITY_MANAGER_ARGUMENTS_INVALID");
        return EmptyModifiedSystems();
    }
}

[Service("alert")]
public sealed partial class AlertService
{
    private const int MaxRememberedStackHashes = 10_000;
    private const int MaxAlertEntries = 10_000;
    private const int MaxCompressedAlertBytes = 1_048_576;
    private const int MaxInflatedAlertBytes = 8_388_608;
    private static long _nextErrorId;
    private static readonly object ErrorIdGate = new();
    private static readonly Dictionary<string, long> ErrorIdByStackHash = new(StringComparer.Ordinal);
    private static readonly Queue<string> StackHashOrder = new();

    [Method("BeanCount")]
    public PyValue BeanCount(ServiceCall call) => new PyTuple([PyNone.Instance, PyNone.Instance]);

    [Method("BeanDelivery")]
    public PyValue BeanDelivery(ServiceCall call)
    {
        if (!HasNoAlertKwargs(call) || call.Args.Count != 1 ||
            call.Arg(0) is not PyDict beans || beans.Entries.Count > MaxAlertEntries ||
            beans.Entries.Any(entry => !PositiveInteger(entry.Key) || !BeanCountValue(entry.Value)))
            return PyNone.Instance;

        Console.Error.WriteLine($"eve-host: client bean delivery entries={beans.Entries.Count}");
        return PyNone.Instance;
    }

    [Method("GroupBeanDelivery")]
    public PyValue GroupBeanDelivery(ServiceCall call)
    {
        if (!HasNoAlertKwargs(call) || call.Args.Count is < 1 or > 2 ||
            (call.Args.Count == 2 && call.Arg(1) is not PyNone && !NonnegativeInteger(call.Arg(1))))
            return PyNone.Instance;

        var compressed = call.Arg(0) is PyBytes;
        var groups = call.Arg(0) switch
        {
            PyDict direct => direct,
            PyBytes bytes => DecodeGroupBeans(bytes),
            _ => null,
        };
        if (groups is null || groups.Entries.Count > MaxAlertEntries ||
            groups.Entries.Any(entry => !PositiveInteger(entry.Key) || entry.Value is not PyDict))
            return PyNone.Instance;

        var userCount = 0;
        long totalCount = 0;
        foreach (var group in groups.Entries)
        {
            var users = (PyDict)group.Value;
            if (users.Entries.Count > MaxAlertEntries - userCount)
                return PyNone.Instance;
            userCount += users.Entries.Count;
            foreach (var user in users.Entries)
            {
                if (!GroupBeanCountValue(user.Value, out var count))
                    return PyNone.Instance;
                totalCount = long.MaxValue - totalCount < count ? long.MaxValue : totalCount + count;
            }
        }

        Console.Error.WriteLine($"eve-host: client group bean delivery groups={groups.Entries.Count} users={userCount} count={totalCount} compressed={compressed}");
        return PyNone.Instance;
    }

    private static bool HasNoAlertKwargs(ServiceCall call) =>
        call.Kwargs is PyNone or PyDict { Entries.Count: 0 };

    [Method("GetLogModeForError")]
    public PyValue GetLogModeForError(ServiceCall call)
    {
        if (HasNoAlertKwargs(call) && call.Args.Count == 1 &&
            call.Arg(0) is PyDict errorModes && errorModes.Entries.Count <= MaxAlertEntries &&
            errorModes.Entries.All(entry => BeanLogModeValue(entry.Value)))
            Console.Error.WriteLine($"eve-host: client log mode query entries={errorModes.Entries.Count}");
        return new PyTuple([new PyDict([]), new PyList([])]);
    }

    private static PyDict? DecodeGroupBeans(PyBytes bytes)
    {
        if (bytes.Value.Length > MaxCompressedAlertBytes)
            return null;

        try
        {
            using var input = new MemoryStream(bytes.Value.ToArray());
            using var decompressor = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = decompressor.Read(buffer);
                if (read == 0)
                    break;
                if (output.Length + read > MaxInflatedAlertBytes)
                    return null;
                output.Write(buffer, 0, read);
            }
            return MarshalCodec.DecodeInboundExact(output.ToArray()) as PyDict;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (MarshalException)
        {
            return null;
        }
    }

    private static bool PositiveInteger(PyValue value) => value switch
    {
        PyInt integer => integer.Value > 0,
        PyLong integer => integer.Value > 0,
        PyBigUnsigned integer => integer.Bytes.Length > 0,
        PyBigInteger integer => integer.Value.Sign > 0,
        _ => false,
    };

    private static bool NonnegativeInteger(PyValue value) => value switch
    {
        PyInt integer => integer.Value >= 0,
        PyLong integer => integer.Value >= 0,
        PyBigUnsigned => true,
        PyBigInteger integer => integer.Value.Sign >= 0,
        _ => false,
    };

    private static bool BeanCountValue(PyValue value)
    {
        var pair = value switch
        {
            PyTuple tuple => tuple.Items,
            PyList list => list.Items,
            _ => Array.Empty<PyValue>(),
        };
        return pair.Count == 2 && NonnegativeInteger(pair[0]) && NonnegativeInteger(pair[1]);
    }

    private static bool GroupBeanCountValue(PyValue value, out long count)
    {
        var row = value switch
        {
            PyTuple tuple => tuple.Items,
            PyList list => list.Items,
            _ => Array.Empty<PyValue>(),
        };
        count = row.Count > 0 ? IntegerValue(row[0]) : -1;
        return row.Count >= 2 && count >= 0 && NonnegativeInteger(row[1]);
    }

    private static long IntegerValue(PyValue value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        _ => -1,
    };

    private static bool BeanLogModeValue(PyValue value)
    {
        var pair = value switch
        {
            PyTuple tuple => tuple.Items,
            PyList list => list.Items,
            _ => Array.Empty<PyValue>(),
        };
        return pair.Count == 2 && (pair[0] is PyNone || PositiveInteger(pair[0])) && IsBeanLogMode(pair[1]);
    }

    private static bool IsBeanLogMode(PyValue value) => value switch
    {
        PyNone => true,
        PyStr text => text.Value is "B" or "D",
        PyWString text => text.Value is "B" or "D",
        PyToken text => text.Value is "B" or "D",
        PyBytes bytes => bytes.Value.Length == 1 && bytes.Value.Span[0] is (byte)'B' or (byte)'D',
        _ => false,
    };

    [Method("SendClientStackTraceAlert")]
    public PyValue SendClientStackTraceAlert(ServiceCall call)
    {
        if (!HasNoAlertKwargs(call) || call.Args.Count is < 3 or > 4)
            return DiscardedStackTrace();
        var stackId = call.Arg(0) switch
        {
            PyTuple tuple => tuple.Items,
            PyList list => list.Items,
            _ => [],
        };
        var stackHash = stackId.Count == 2 ? StableKey(stackId[0]) : null;
        if (stackHash is null || !BoundedText(stackId[1], 4_096)
            || !BoundedText(call.Arg(1), 16_384) || !BoundedText(call.Arg(2), 32)
            || (call.Args.Count == 4 && call.Arg(3) is not PyNone && StableKey(call.Arg(3)) is null))
            return DiscardedStackTrace(stackHash);
        var stackKey = Limit(Text(stackId[1]), 256);
        var mode = Limit(Text(call.Arg(2)), 32);
        var trace = Limit(Text(call.Arg(1)), 16_384);
        Console.Error.WriteLine($"eve-host: client stack trace {stackKey} ({mode})\n{trace}");
        return new PyTuple([new PyLong(ResolveErrorId(stackHash)), new PyStr("D")]);
    }

    private static PyTuple DiscardedStackTrace(string? stackHash = null) =>
        new([new PyLong(ResolveErrorId(stackHash)), new PyStr("B")]);

    private static bool BoundedText(PyValue value, int maxBytes) => value switch
    {
        PyStr text => Encoding.UTF8.GetByteCount(text.Value) <= maxBytes,
        PyWString text => Encoding.UTF8.GetByteCount(text.Value) <= maxBytes,
        PyToken text => Encoding.UTF8.GetByteCount(text.Value) <= maxBytes,
        PyBytes bytes => bytes.Value.Length <= maxBytes,
        _ => false,
    };

    private static long ResolveErrorId(string? key)
    {
        if (key is null) return Interlocked.Increment(ref _nextErrorId);
        lock (ErrorIdGate)
        {
            if (ErrorIdByStackHash.TryGetValue(key, out var existing)) return existing;
            var allocated = Interlocked.Increment(ref _nextErrorId);
            if (ErrorIdByStackHash.Count == MaxRememberedStackHashes)
                ErrorIdByStackHash.Remove(StackHashOrder.Dequeue());
            ErrorIdByStackHash.Add(key, allocated);
            StackHashOrder.Enqueue(key);
            return allocated;
        }
    }

    private static string? StableKey(PyValue value) => value switch
    {
        PyInt integer => $"i:{integer.Value.ToString(CultureInfo.InvariantCulture)}",
        PyLong integer => $"i:{integer.Value.ToString(CultureInfo.InvariantCulture)}",
        PyBigUnsigned integer when integer.Bytes.Length <= 16 => $"u:{Convert.ToHexString(integer.Bytes)}",
        PyBigInteger integer when integer.Value.GetByteCount() <= 16 => $"i:{integer.Value.ToString(CultureInfo.InvariantCulture)}",
        PyStr text => $"s:{Limit(text.Value, 256)}",
        PyWString text => $"s:{Limit(text.Value, 256)}",
        PyToken token => $"t:{Limit(token.Value, 256)}",
        PyBytes bytes when bytes.Value.Length <= 256 => $"b:{Convert.ToHexString(bytes.Value.Span)}",
        _ => null,
    };

    private static string Limit(string value, int length) => value.Length > length ? value[..length] : value;

    private static string Text(PyValue? value) => value switch
    {
        var text when Eve.Macho.JsSemantics.StringValue(text) is not null => Eve.Macho.JsSemantics.StringValue(text)!,
        PyToken text => text.Value,
        PyBytes text => Encoding.UTF8.GetString(text.Value.Span),
        _ => "",
    };
}

[Service("fighterMgr")]
public sealed partial class FighterMgrService
{
    /// <summary>The text of a refusal when no fighter provider is installed (the simulation and its fighter service are not running).</summary>
    public const string UnavailableText = "Player fighters are not available on this server: the fighter service is not running.";

    /// <summary>
    /// The provider of the fighter calls. Without one a call is refused, never answered as done: a dictionary answer names each id with a user error, the other
    /// answers throw one. A fighter is never reported launched, recalled, moved or scooped when nothing did it.
    /// </summary>
    public ISpaceFighters? Provider { get; set; }

    [Method("GetFightersForShip")]
    public ValueTask<PyValue> GetFightersForShip(ServiceCall call) =>
        Provider is { } provider ? provider.GetFightersForShipAsync(call) : Unavailable();

    [Method("CmdAbandonFighter")]
    public ValueTask<PyValue> CmdAbandonFighter(ServiceCall call) =>
        Provider is { } provider ? provider.CmdAbandonFighterAsync(call) : Unavailable();

    [Method("CmdActivateAbilitySlots")]
    public ValueTask<PyValue> CmdActivateAbilitySlots(ServiceCall call) =>
        Provider is { } provider ? provider.CmdActivateAbilitySlotsAsync(call) : UnavailableForEachId(call);

    [Method("CmdDeactivateAbilitySlots")]
    public ValueTask<PyValue> CmdDeactivateAbilitySlots(ServiceCall call) =>
        Provider is { } provider ? provider.CmdDeactivateAbilitySlotsAsync(call) : UnavailableForEachId(call);

    [Method("CmdScoopAbandonedFighterFromSpace")]
    public ValueTask<PyValue> CmdScoopAbandonedFighterFromSpace(ServiceCall call) =>
        Provider is { } provider ? provider.CmdScoopAbandonedFighterFromSpaceAsync(call) : Unavailable();

    [Method("ExecuteMovementCommandOnFighters")]
    public ValueTask<PyValue> ExecuteMovementCommandOnFighters(ServiceCall call) =>
        Provider is { } provider ? provider.ExecuteMovementCommandOnFightersAsync(call) : Unavailable();

    [Method("LaunchFightersFromTubes")]
    public ValueTask<PyValue> LaunchFightersFromTubes(ServiceCall call) =>
        Provider is { } provider ? provider.LaunchFightersFromTubesAsync(call) : UnavailableForEachId(call);

    [Method("LoadFightersToTube")]
    public ValueTask<PyValue> LoadFightersToTube(ServiceCall call) =>
        Provider is { } provider ? provider.LoadFightersToTubeAsync(call) : Unavailable();

    [Method("RecallFightersToTubes")]
    public ValueTask<PyValue> RecallFightersToTubes(ServiceCall call) =>
        Provider is { } provider ? provider.RecallFightersToTubesAsync(call) : UnavailableForEachId(call);

    [Method("UnloadTubeToFighterBay")]
    public ValueTask<PyValue> UnloadTubeToFighterBay(ServiceCall call) =>
        Provider is { } provider ? provider.UnloadTubeToFighterBayAsync(call) : Unavailable();

    private static ValueTask<PyValue> Unavailable() =>
        ValueTask.FromException<PyValue>(MachoErrors.ThrowUserError(UnavailableText));

    /// <summary>The per-id answer of a call without a provider: each id the call names is refused with the same user error.</summary>
    private static ValueTask<PyValue> UnavailableForEachId(ServiceCall call) => ValueTask.FromResult<PyValue>(new PyDict(
        RequestedIds(call.Arg(0)).Select(id => new KeyValuePair<PyValue, PyValue>(
            FighterId(id),
            MachoErrors.UserErrorPayload(UnavailableText)))
        .ToArray()));

    private static IReadOnlyList<long> RequestedIds(PyValue value)
    {
        var values = value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => Array.Empty<PyValue>(),
        };
        return values
            .Select(value => value switch
            {
                PyInt integer => (long)integer.Value,
                PyLong integer => integer.Value,
                _ => 0,
            })
            .Where(id => id > 0)
            .Distinct()
            .ToArray();
    }

    private static PyValue FighterId(long id) => id <= int.MaxValue
        ? new PyInt((int)id)
        : new PyLong(id);
}

[Service("shipKillCounter")]
public sealed partial class ShipKillCounterService(
    Func<CancellationToken, Task<JsonObject>>? readShipKillCounters = null)
{
    private const int MaxDisplayedKillmarks = 999;

    [Method("GetItemKillCountPlayer")]
    public async ValueTask<PyValue> GetItemKillCountPlayer(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        if (call.Args.Count != 1 || !OnlyMachoVersionKeyword(call.Kwargs))
            throw MachoErrors.ThrowUserError("SHIP_KILL_COUNTER_ARGUMENTS_INVALID");
        var itemId = call.Arg(0) switch
        {
            PyInt value when value.Value > 0 => value.Value,
            PyLong value when value.Value > 0 => value.Value,
            _ => 0,
        };
        if (itemId <= 0)
            throw MachoErrors.ThrowUserError("SHIP_KILL_COUNTER_ITEM_ID_INVALID");
        if (readShipKillCounters is not { } readCounters)
            throw MachoErrors.ThrowUserError("SHIP_KILL_COUNTER_UNAVAILABLE");

        var table = await readCounters(call.Cancellation).ConfigureAwait(false);
        var record = (table["ships"] as JsonObject)?
            [itemId.ToString(CultureInfo.InvariantCulture)] as JsonObject;
        if (record?["playerKills"] is not { } storedCount ||
            !double.TryParse(storedCount.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var count) ||
            !double.IsFinite(count))
            return new PyInt(0);

        return new PyInt((int)Math.Clamp(Math.Truncate(count), 0d, MaxDisplayedKillmarks));
    }

    private static bool OnlyMachoVersionKeyword(PyValue kwargs) => kwargs switch
    {
        PyNone => true,
        PyDict dictionary => dictionary.Entries.All(entry =>
            Eve.Macho.JsSemantics.StringValue(entry.Key) == "machoVersion"),
        _ => false,
    };
}
