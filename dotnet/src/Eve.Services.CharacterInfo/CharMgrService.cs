using Eve.Characters;
using Eve.Marshal;
using Eve.Universe;

namespace Eve.Services.CharacterInfo;

/// <summary>
/// What the client asks about the character it plays and about other characters (<c>charMgr</c>): the public record, the
/// home station, the creation date, the contact list. Notes, contacts and settings that a player edits come with the
/// modules that keep them; until then those answer as for a player with none.
/// </summary>
public sealed record CharMgrContact(long ContactId, bool InWatchlist, long RelationshipId, long LabelMask);

public sealed record CharMgrContactLabel(string Name, long? Color);

public sealed record CharMgrOwnerNote(long NoteId, string Label, string Note);

public sealed record CharMgrPersonalData(
    IReadOnlyList<CharMgrContact> Contacts,
    IReadOnlyList<long> BlockedSenders,
    IReadOnlyDictionary<long, CharMgrContactLabel> Labels,
    IReadOnlyList<CharMgrOwnerNote> OwnerNotes,
    IReadOnlyDictionary<long, string> ItemNotes)
{
    public static CharMgrPersonalData Empty { get; } = new(
        Array.Empty<CharMgrContact>(),
        Array.Empty<long>(),
        new Dictionary<long, CharMgrContactLabel>(),
        Array.Empty<CharMgrOwnerNote>(),
        new Dictionary<long, string>());

    public long? NextOwnerNoteId { get; init; }
    public long? NextContactLabelId { get; init; }
    public IReadOnlyDictionary<string, PyValue> CharacterSettings { get; init; } =
        new Dictionary<string, PyValue>(StringComparer.Ordinal);
}

public sealed record CharMgrOrganizationInfo(long CorporationId, long AllianceId, long WarFactionId);

/// <summary>The public character and current affiliation fields the EVE chat roster publishes.</summary>
public sealed record CharMgrChatUserData(
    long CharacterId,
    string CharacterName,
    int TypeId,
    bool IsFemale,
    long CorporationId,
    long AllianceId,
    long WarFactionId);
[Service("charMgr")]
public sealed partial class CharMgrService(
    PgCharacterStore characters,
    HomeStationResolver homeStations,
    Func<long, int, long, CancellationToken, ValueTask<IReadOnlyList<PyValue>>> readRecentShipKillmailPage,
    Func<long, CancellationToken, ValueTask<string?>> readCharacterDescription,
    Func<long, string, CancellationToken, ValueTask> writeCharacterDescription,
    Func<long, CancellationToken, ValueTask<double>> readCharacterSecurityStatus,
    Func<long, CancellationToken, ValueTask<CharMgrPersonalData?>>? readPersonalData = null,
    Func<long, Func<CharMgrPersonalData, CharMgrPersonalData>, CancellationToken, ValueTask<CharMgrPersonalData?>>? updatePersonalData = null,
    Func<long, long, string?, CancellationToken, ValueTask>? writeActivityStatus = null,
    Func<long, PyValue, CancellationToken, ValueTask>? writeLogSettings = null,
    Func<long, CancellationToken, ValueTask<long?>>? readCorporationMemberStartedMs = null,
    Func<IReadOnlyList<Character>, CancellationToken, ValueTask<IReadOnlyDictionary<long, CharMgrOrganizationInfo>>>? readOrganizationInfo = null,
    Func<long, CancellationToken, ValueTask<int?>>? readRecustomizationState = null,
    Func<ServiceCall, ValueTask<PyValue>>? globalAssetsInventoryCall = null,
    Func<long, CancellationToken, ValueTask<decimal?>>? readBalance = null,
    Func<long, long, CancellationToken, ValueTask<bool>>? canReadPrivateCorporationMemberInfo = null,
    Func<long, long, int, long, string, CancellationToken, ValueTask>? writeContactNotification = null,
    Func<long, CancellationToken, ValueTask<Character?>>? readCharacterById = null,
    Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<Character>>>? readCharactersByIds = null,
    Func<Character, CancellationToken, ValueTask<long?>>? readMilitiaFactionId = null,
    Func<long, CancellationToken, ValueTask<CharMgrPersonalData>>? readContactList = null,
    Func<long, long, CancellationToken, ValueTask<CharMgrOwnerNote?>>? readOwnerNote = null,
    Action<long, long>? watchlistEntryAdded = null)
{
    private const int MaxOrganizationInfoCharacterIds = 500;
    private const int MaxBulkContactOwnerIds = 500;

    /// <summary>Blocked owner identifiers used by client chat filtering.</summary>
    public async ValueTask<IReadOnlyList<long>> ReadBlockedOwnersAsync(long characterId, CancellationToken cancellationToken = default)
    {
        if (readContactList is not null)
            return (await readContactList(characterId, cancellationToken)).BlockedSenders;
        var data = readPersonalData is null
            ? CharMgrPersonalData.Empty
            : await readPersonalData(characterId, cancellationToken) ?? CharMgrPersonalData.Empty;
        return data.BlockedSenders;
    }

    /// <summary>
    /// The empire a corporation's members are shown under. The reference names four of the starting corporations and
    /// falls back to the corporation's faction for the others.
    /// </summary>
    private static readonly IReadOnlyDictionary<long, long> EmpireOfCorporation = new Dictionary<long, long>
    {
        [1000044] = 500001,
        [1000115] = 500002,
        [1000009] = 500003,
        [1000006] = 500004,
    };

    /// <summary>What the client checks with its own signature to run: the reference sends this, unsigned (signature 0).</summary>
    private static readonly byte[] SettingsCode = Convert.FromHexString(
        "630000000000000000010000004300000073040000006900005328010000004e280000000028000000002800000000280000000073080000003c737472696e673e740100000066010000007300000000");

    private static PyValue None => PyNone.Instance;

    public static long EmpireOf(long corporationId, long? factionId) =>
        EmpireOfCorporation.TryGetValue(corporationId, out var empire) ? empire : factionId ?? 0;

    private static long? IdOf(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => null,
    };

    private static bool PageValue(PyValue value, out int pageValue)
    {
        pageValue = 0;
        var number = IdOf(value);
        if (number is null || number < 0 || number > int.MaxValue)
        {
            return false;
        }

        pageValue = (int)number.Value;
        return true;
    }

    private static PyValue FileTime(DateTimeOffset time) => new PyLong(Py.FileTimeFromUnixMs(time.ToUnixTimeMilliseconds()));

    private static PyValue Nullable(long? value) => value is { } id ? new PyInt(id) : None;

    private const string PublicInfo3CRowsetName = "carbon.common.script.sys.crowset.CRowset";

    private static readonly Descriptor PublicInfo3Descriptor = Descriptor.FromHeader(new PyObjectEx(
        ObjectExKind.Ex1,
        Py.Tuple(new PyToken("blue.DBRowDescriptor"), Py.Tuple(Py.Tuple(
            Py.Tuple(new PyStr("bounty"), new PyInt(DbType.Cy)),
            Py.Tuple(new PyStr("title"), new PyInt(DbType.WStr)),
            Py.Tuple(new PyStr("startDateTime"), new PyInt(DbType.FileTime)),
            Py.Tuple(new PyStr("description"), new PyInt(DbType.WStr)),
            Py.Tuple(new PyStr("corporationID"), new PyInt(DbType.I4)),
            Py.Tuple(new PyStr("militiaFactionID"), new PyInt(DbType.I4)),
            Py.Tuple(new PyStr("bloodlineID"), new PyInt(DbType.UI1))))),
        [], []));

    /// <summary>The public record of a character: the 17-field <c>util.KeyVal</c> the client consumes.</summary>
    internal static PyValue PublicInfo(Character c, string description,
        long? corporationStartedMs = null, long? warFactionId = null)
    {
        return Py.KeyVal(
            ("characterID", new PyInt(c.Id)),
            ("characterName", new PyStr(c.Name)),
            ("typeID", new PyInt(c.TypeId)),
            ("raceID", new PyInt(c.RaceId)),
            ("bloodlineID", new PyInt(c.BloodlineId)),
            ("ancestryID", new PyInt(c.AncestryId)),
            ("schoolID", new PyInt(c.SchoolId)),
            // The pinned character-creation school data has no career fields, and the character store has no
            // career state. The reference therefore returns None for both until an authoritative source exists.
            ("careerID", None),
            ("careerSpecialityID", None),
            ("gender", PyValue.Of(c.Gender != 0)),
            ("createDateTime", FileTime(c.CreatedAt)),
            ("corporationID", new PyInt(c.CorporationId)),
            ("corporationDateTime", corporationStartedMs is > 0
                ? new PyLong(Py.FileTimeFromUnixMs(corporationStartedMs.Value))
                : FileTime(c.CreatedAt)),
            ("allianceID", Nullable(c.AllianceId)),
            ("warFactionID", Nullable(warFactionId)),
            ("age", new PyInt(0)),
            ("description", new PyStr(description)));
    }

    private async ValueTask<bool> CanReadPrivateCorporationMemberInfoAsync(ServiceCall call, long targetCorporationId)
    {
        var callerCorporationId = call.Session.GetInt("corporationID") ?? call.Session.GetInt("corpid") ?? 0;
        var roles = call.Session.GetInt("rolesAtAll") ?? call.Session.GetInt("corprole") ?? 0;
        var permittedRoles = Eve.Corporations.CorporationRoles.Director | Eve.Corporations.CorporationRoles.PersonnelManager;
        if (targetCorporationId <= 0 || callerCorporationId != targetCorporationId || (roles & permittedRoles) == 0)
            return false;
        if (canReadPrivateCorporationMemberInfo is null)
            return true;
        var actorId = call.Session.CharacterId ?? 0;
        return actorId > 0 && await canReadPrivateCorporationMemberInfo(actorId, targetCorporationId, call.Cancellation);
    }

    private async ValueTask<Character?> ReadCharacterByIdAsync(long characterId, CancellationToken cancellationToken) =>
        readCharacterById is null
            ? await characters.GetAsync(characterId, cancellationToken)
            : await readCharacterById(characterId, cancellationToken);

    /// <summary>Reads the public identity and live organization projection used by XMPP roster metadata.</summary>
    public async ValueTask<CharMgrChatUserData?> ReadChatUserDataAsync(long characterId, CancellationToken cancellationToken = default)
    {
        if (characterId <= 0 || await ReadCharacterByIdAsync(characterId, cancellationToken) is not { } character)
            return null;

        var organization = readOrganizationInfo is null
            ? null
            : (await readOrganizationInfo([character], cancellationToken)).GetValueOrDefault(character.Id);
        var warFactionId = organization?.WarFactionId
            ?? (readMilitiaFactionId is null
                ? character.DirectFactionId ?? 0
                : await readMilitiaFactionId(character, cancellationToken) ?? 0);
        return new CharMgrChatUserData(
            character.Id,
            character.Name,
            character.TypeId,
            character.Gender != 0,
            organization?.CorporationId ?? character.CorporationId,
            organization?.AllianceId ?? character.AllianceId ?? 0,
            Math.Max(0, warFactionId));
    }

    private async ValueTask<Character?> CharacterAsync(ServiceCall call)
    {
        var id = IdOf(call.Arg(0));
        return id is null ? null : await ReadCharacterByIdAsync(id.Value, call.Cancellation);
    }

    private async ValueTask<PyValue> PublicInfoAsync(Character character, CancellationToken cancellationToken)
    {
        var description = await readCharacterDescription(character.Id, cancellationToken) ?? "";
        var startedMs = readCorporationMemberStartedMs is null ? null : await readCorporationMemberStartedMs(character.Id, cancellationToken);
        var militiaFactionId = readMilitiaFactionId is null
            ? character.DirectFactionId
            : await readMilitiaFactionId(character, cancellationToken);
        return PublicInfo(character, description, startedMs, militiaFactionId);
    }

    private async ValueTask<PyValue> PublicInfo3Async(Character character, CancellationToken cancellationToken)
    {
        var description = await readCharacterDescription(character.Id, cancellationToken) ?? "";
        var startedMs = readCorporationMemberStartedMs is null ? null : await readCorporationMemberStartedMs(character.Id, cancellationToken);
        var militiaFactionId = readMilitiaFactionId is null
            ? character.DirectFactionId
            : await readMilitiaFactionId(character, cancellationToken);
        var startDateTime = startedMs is > 0
            ? new PyLong(Py.FileTimeFromUnixMs(startedMs.Value))
            : FileTime(character.CreatedAt);
        var row = new PyPackedRow(PublicInfo3Descriptor,
        [
            new PyReal(0),
            new PyStr(""),
            startDateTime,
            new PyStr(description),
            new PyInt(character.CorporationId),
            Nullable(militiaFactionId),
            new PyInt(character.BloodlineId),
        ]);
        return new PyObjectEx(
            ObjectExKind.Ex2,
            Py.Tuple(Py.Tuple(new PyToken(PublicInfo3CRowsetName)), Py.Dict(("header", PublicInfo3Descriptor.Header))),
            [row],
            []);
    }

    [Method("GetPublicInfo")]
    public async ValueTask<PyValue> GetPublicInfo(ServiceCall call) =>
        await CharacterAsync(call) is { } character
            ? await PublicInfoAsync(character, call.Cancellation)
            : None;

    /// <summary>A packed <c>CRowset</c> of the public character details read by the character information window.</summary>
    [Method("GetPublicInfo3")]
    public async ValueTask<PyValue> GetPublicInfo3(ServiceCall call) =>
        await CharacterAsync(call) is { } character
            ? await PublicInfo3Async(character, call.Cancellation)
            : None;

    [Method("GetCharacterDescription")]
    public async ValueTask<PyValue> GetCharacterDescription(ServiceCall call)
    {
        if (await CharacterAsync(call) is not { } character)
        {
            return None;
        }

        return new PyStr(await readCharacterDescription(character.Id, call.Cancellation) ?? "");
    }

    [Method("SetCharacterDescription")]
    public async ValueTask<PyValue> SetCharacterDescription(ServiceCall call)
    {
        const int maxDescriptionLength = 2500;
        if (call.Session.CharacterId is not { } characterId || characterId <= 0 ||
            call.Args.Count == 0 ||
            await ReadCharacterByIdAsync(characterId, call.Cancellation) is null)
        {
            return None;
        }

        var description = Eve.Macho.JsSemantics.StringValue(call.Arg(0));
        if (description is null)
        {
            return None;
        }
        if (description.Length > maxDescriptionLength)
        {
            throw MachoErrors.ThrowUserError("CHARMGR_DESCRIPTION_LIMIT_EXCEEDED");
        }

        await writeCharacterDescription(characterId, description, call.Cancellation);
        return None;
    }

    [Method("GetCharacterCreationDate")]
    public async ValueTask<PyValue> GetCharacterCreationDate(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } characterId ||
            await ReadCharacterByIdAsync(characterId, call.Cancellation) is not { } character)
            return None;

        return FileTime(character.CreatedAt);
    }

    /// <summary>The private character row used by the corporation member editor.</summary>
    [Method("GetPrivateInfo")]
    public async ValueTask<PyValue> GetPrivateInfo(ServiceCall call)
    {
        if (await CharacterAsync(call) is not { } character ||
            !await CanReadPrivateCorporationMemberInfoAsync(call, character.CorporationId))
            return None;
        var balance = readBalance is null ? 0m : (await readBalance(character.Id, call.Cancellation)) ?? 0m;
        var security = await readCharacterSecurityStatus(character.Id, call.Cancellation);
        var fields = new[] { "characterID", "gender", "createDateTime", "raceID", "bloodlineID", "ancestryID", "balance", "securityRating" };
        return Py.Row(fields, [
            new PyInt(character.Id), new PyInt(character.Gender), FileTime(character.CreatedAt),
            new PyInt(character.RaceId), new PyInt(character.BloodlineId), new PyInt(character.AncestryId),
            Py.Number((double)balance), Py.Number(security)]);
    }

    /// <summary>The station the character's clone is at, in every spelling the client has asked for it in.</summary>
    [Method("GetHomeStationRow")]
    public async ValueTask<PyValue> GetHomeStationRow(ServiceCall call)
    {
        var station = (await homeStations.ResolveAsync(call)).Location;
        if (station is null)
            return None;
        PyValue Id(long value) => new PyInt(value);
        PyValue Text(string? value) => value is null ? None : new PyStr(value);
        return Py.KeyVal(
            ("id", Id(station.Id)), ("station_id", Id(station.Id)), ("stationID", Id(station.Id)), ("home_station_id", Id(station.Id)),
            ("type_id", Id(station.TypeId)), ("typeID", Id(station.TypeId)), ("station_type_id", Id(station.TypeId)),
            ("name", Text(station.Name)), ("station_name", Text(station.Name)), ("stationName", Text(station.Name)),
            ("solar_system_id", Id(station.SolarSystemId)), ("solarSystemID", Id(station.SolarSystemId)),
            ("constellation_id", Id(station.ConstellationId)), ("constellationID", Id(station.ConstellationId)),
            ("region_id", Id(station.RegionId)), ("regionID", Id(station.RegionId)),
            ("owner_id", Id(station.OwnerId)), ("ownerID", Id(station.OwnerId)),
            ("clone_station_id", Id(station.Id)), ("cloneStationID", Id(station.Id)),
            ("is_fallback", station.IsFallback ? PyBool.True : PyBool.False),
            ("isFallback", station.IsFallback ? PyBool.True : PyBool.False),
            ("stationTypeID", Id(station.TypeId)));
    }

    [Method("GetHomeStation")]
    public ValueTask<PyValue> GetHomeStation(ServiceCall call) => GetHomeStationRow(call);

    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call)
    {
        const long globalAssetsContainerId = 10002;
        IReadOnlyList<PyValue> parameters = call.Arg(0) switch
        {
            PyTuple tuple => tuple.Items,
            PyList list => list.Items,
            _ => [],
        };
        var sessionCharacterId = call.Session.CharacterId.GetValueOrDefault();
        if (sessionCharacterId <= 0 || parameters.Count < 2 ||
            IdOf(parameters[0]) != sessionCharacterId ||
            IdOf(parameters[1]) != globalAssetsContainerId)
        {
            return None;
        }

        return new PyInt(Eve.Macho.MachoMessage.ProxyNodeId);
    }

    private ValueTask<PyValue> CallGlobalAssetsInventory(ServiceCall call)
    {
        if (globalAssetsInventoryCall is null)
            throw new InvalidOperationException("The global assets inventory provider is not configured.");
        return globalAssetsInventoryCall(call);
    }

    [Method("MachoBindObject")]
    public ValueTask<PyValue> MachoBindObject(ServiceCall call) => CallGlobalAssetsInventory(call);

    [Method("ListStations")]
    public ValueTask<PyValue> ListGlobalAssetStations(ServiceCall call) => CallGlobalAssetsInventory(call);

    [Method("ListStationItems")]
    public ValueTask<PyValue> ListGlobalAssetStationItems(ServiceCall call) => CallGlobalAssetsInventory(call);

    [Method("List")]
    public ValueTask<PyValue> ListGlobalAssets(ServiceCall call) => CallGlobalAssetsInventory(call);

    [Method("ListIncludingContainers")]
    public ValueTask<PyValue> ListGlobalAssetsIncludingContainers(ServiceCall call) => CallGlobalAssetsInventory(call);

    [Method("GetAssetWorth")]
    public ValueTask<PyValue> GetGlobalAssetWorth(ServiceCall call) => CallGlobalAssetsInventory(call);

    /// <summary>
    /// The recustomization state (the reference's <c>Paperdoll.State</c>): the state a re-sculpt certificate set (1 resculpting, 3 full, ended by the
    /// next save of the appearance); otherwise 0 (no recustomization) once the character has a stored doll or portrait, and 2 (no existing
    /// customization) before that (<c>paperDollPayloads.js</c>, <c>resolvePaperDollState</c>).
    /// </summary>
    [Method("GetPaperdollState")]
    public async ValueTask<PyValue> GetPaperdollState(ServiceCall call)
    {
        var characterId = call.Session.CharacterId ?? 0;
        if (characterId <= 0)
            return new PyInt(NoExistingCustomization);
        if (readRecustomizationState is not null && await readRecustomizationState(characterId, call.Cancellation) is { } recustomizing)
            return new PyInt(recustomizing);
        return new PyInt(await characters.ResolvedPaperdollStateAsync(characterId, call.Cancellation));
    }

    private const int NoRecustomization = 0;
    private const int NoExistingCustomization = 2;

    [Method("GetCohortsForCharacter")]
    public PyValue GetCohortsForCharacter(ServiceCall call) => new PyList([]);

    [Method("GetSettingsInfo")]
    public PyValue GetSettingsInfo(ServiceCall call) => Py.Tuple(new PyBuffer(SettingsCode), new PyInt(0));

    [Method("GetCharacterSettings")]
    public async ValueTask<PyValue> GetCharacterSettings(ServiceCall call)
    {
        var settings = await ReadPersonalDataAsync(call);
        return new PyDict([.. settings.CharacterSettings
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => new KeyValuePair<PyValue, PyValue>(new PyStr(entry.Key), entry.Value))]);
    }

    private static bool IsBoundedCharacterSettingsValue(PyValue root)
    {
        const int maximumDepth = 64;
        const int maximumNodes = 20000;
        const int maximumPayloadUnits = 102400;
        var pending = new Stack<(PyValue Value, int Depth)>();
        var seen = new HashSet<PyValue>(ReferenceEqualityComparer.Instance);
        pending.Push((root, 0));
        var nodes = 0;
        long payloadUnits = 0;

        while (pending.TryPop(out var entry))
        {
            if (++nodes > maximumNodes || entry.Depth > maximumDepth)
                return false;
            var value = entry.Value;
            switch (value)
            {
                case PyStr text:
                    payloadUnits += text.Value.Length;
                    break;
                case PyWString text:
                    payloadUnits += text.Value.Length;
                    break;
                case PyToken text:
                    payloadUnits += text.Value.Length;
                    break;
                case PyBytes bytes:
                    payloadUnits += bytes.Value.Length;
                    break;
                case PyBuffer buffer:
                    payloadUnits += buffer.Value.Length;
                    break;
                case PyList list when seen.Add(value):
                    if ((long)nodes + pending.Count + list.Items.Count > maximumNodes)
                        return false;
                    foreach (var child in list.Items)
                        pending.Push((child, entry.Depth + 1));
                    break;
                case PyTuple tuple when seen.Add(value):
                    if ((long)nodes + pending.Count + tuple.Items.Count > maximumNodes)
                        return false;
                    foreach (var child in tuple.Items)
                        pending.Push((child, entry.Depth + 1));
                    break;
                case PyDict dict when seen.Add(value):
                    if ((long)nodes + pending.Count + 2L * dict.Entries.Count > maximumNodes)
                        return false;
                    foreach (var (key, child) in dict.Entries)
                    {
                        pending.Push((key, entry.Depth + 1));
                        pending.Push((child, entry.Depth + 1));
                    }
                    break;
                case PyObject obj when seen.Add(value):
                    if ((long)nodes + pending.Count + 2 > maximumNodes)
                        return false;
                    pending.Push((obj.Name, entry.Depth + 1));
                    pending.Push((obj.Args, entry.Depth + 1));
                    break;
                case PyObjectEx objEx when seen.Add(value):
                    if ((long)nodes + pending.Count + 1L + objEx.List.Count + 2L * objEx.Dict.Count > maximumNodes)
                        return false;
                    pending.Push((objEx.Header, entry.Depth + 1));
                    foreach (var child in objEx.List)
                        pending.Push((child, entry.Depth + 1));
                    foreach (var (key, child) in objEx.Dict)
                    {
                        pending.Push((key, entry.Depth + 1));
                        pending.Push((child, entry.Depth + 1));
                    }
                    break;
            }

            if (payloadUnits > maximumPayloadUnits)
                return false;
        }

        return true;
    }

    [Method("SaveCharacterSetting")]
    public async ValueTask<PyValue> SaveCharacterSetting(ServiceCall call)
    {
        var rawKey = call.Arg(0);
        if (rawKey is not (PyStr or PyWString or PyToken or PyBytes or PyInt or PyLong or PyBool or PyReal or PyNone))
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("Character setting keys must be scalar values.")));
        var key = OptionalText(rawKey)?.Trim();
        if (string.IsNullOrEmpty(key))
            return None;
        if (key.Length > 102400)
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("Character setting keys are limited to 100 KB.")));

        var value = call.Arg(1);
        if (!IsBoundedCharacterSettingsValue(value))
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("Character settings are limited to 100 KB, 20,000 values, and 64 nesting levels.")));

        await UpdatePersonalDataAsync(call, data =>
        {
            var settings = new Dictionary<string, PyValue>(data.CharacterSettings, StringComparer.Ordinal)
            {
                [key] = value,
            };
            return data with { CharacterSettings = settings };
        });
        return None;
    }

    [Method("DeleteCharacterSetting")]
    public async ValueTask<PyValue> DeleteCharacterSetting(ServiceCall call)
    {
        var key = OptionalText(call.Arg(0))?.Trim();
        if (string.IsNullOrEmpty(key))
            return None;

        await UpdatePersonalDataAsync(call, data =>
        {
            var settings = new Dictionary<string, PyValue>(data.CharacterSettings, StringComparer.Ordinal);
            settings.Remove(key);
            return data with { CharacterSettings = settings };
        });
        return None;
    }

    private async ValueTask<CharMgrPersonalData> ReadPersonalDataAsync(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } characterId || characterId <= 0 || readPersonalData is null)
        {
            return CharMgrPersonalData.Empty;
        }

        return await readPersonalData(characterId, call.Cancellation) ?? CharMgrPersonalData.Empty;
    }

    private async ValueTask<CharMgrPersonalData?> UpdatePersonalDataAsync(
        ServiceCall call, Func<CharMgrPersonalData, CharMgrPersonalData> update)
    {
        if (call.Session.CharacterId is not { } characterId || characterId <= 0 ||
            updatePersonalData is null ||
            await ReadCharacterByIdAsync(characterId, call.Cancellation) is null)
        {
            return null;
        }

        return await updatePersonalData(characterId, update, call.Cancellation);
    }

    private static long NormalizeInteger(PyValue value, long fallback = 0)
    {
        switch (value)
        {
            case PyBool boolean:
                return boolean.Value ? 1 : 0;
            case PyInt number:
                return number.Value;
            case PyLong number:
                return number.Value;
            case PyReal number when double.IsFinite(number.Value) &&
                number.Value >= long.MinValue && number.Value <= long.MaxValue:
                return (long)Math.Truncate(number.Value);
            case PyNone:
                return fallback;
        }

        var text = Eve.Macho.JsSemantics.StringValue(value);
        return double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) &&
            double.IsFinite(parsed) && parsed >= long.MinValue && parsed <= long.MaxValue
                ? (long)Math.Truncate(parsed)
                : fallback;
    }

    private static bool NormalizeBoolean(PyValue value, bool fallback = false)
    {
        switch (value)
        {
            case PyBool boolean:
                return boolean.Value;
            case PyInt number:
                return number.Value != 0;
            case PyLong number:
                return number.Value != 0;
            case PyReal number:
                return number.Value != 0 && !double.IsNaN(number.Value);
            case PyNone:
                return fallback;
        }

        var text = Eve.Macho.JsSemantics.StringValue(value);
        if (text is not null)
        {
            var normalized = text.Trim().ToLowerInvariant();
            if (normalized.Length == 0)
            {
                return fallback;
            }
            if (normalized is "false" or "0")
            {
                return false;
            }
            if (normalized is "true" or "1")
            {
                return true;
            }
            return true;
        }

        return value is PyDict or PyList or PyTuple or PyObjectEx or PyObject;
    }

    private static IReadOnlyList<PyValue> ListItems(PyValue value) => value switch
    {
        PyList list => list.Items,
        PyTuple tuple => tuple.Items,
        _ => [],
    };

    private static HashSet<long> BoundedContactOwnerIds(PyValue value)
    {
        var items = value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => throw MachoErrors.ThrowUserError("CHARMGR_CONTACT_IDS_INVALID"),
        };
        if (items.Count > MaxBulkContactOwnerIds)
            throw MachoErrors.ThrowUserError("CHARMGR_BULK_LIMIT_EXCEEDED");
        return items.Select(item => item switch
        {
            PyInt { Value: > 0 } id => id.Value,
            PyLong { Value: > 0 } id => id.Value,
            _ => throw MachoErrors.ThrowUserError("CHARMGR_CONTACT_ID_INVALID"),
        }).ToHashSet();
    }
    private static string? OptionalText(PyValue? value)
    {
        if (value is null or PyNone)
        {
            return null;
        }

        return value switch
        {
            PyBool boolean => boolean.Value ? "true" : "false",
            PyInt number => number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PyLong number => number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PyReal number => number.Value.ToString("G", System.Globalization.CultureInfo.InvariantCulture),
            // a FILETIME arrives from the client as one of these: it does not fit a JavaScript safe integer
            PyBigUnsigned number => new System.Numerics.BigInteger(number.Bytes, isUnsigned: true)
                .ToString(System.Globalization.CultureInfo.InvariantCulture),
            PyBigInteger number => number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => Eve.Macho.JsSemantics.StringValue(value) ?? value.ToString(),
        };
    }

    private static long NextOwnerNoteId(CharMgrPersonalData data, IEnumerable<CharMgrOwnerNote> notes)
    {
        var used = notes.Select(note => note.NoteId).ToHashSet();
        var next = data.NextOwnerNoteId is > 0 ? data.NextOwnerNoteId.Value : 1;
        while (used.Contains(next) && next < long.MaxValue)
        {
            next++;
        }
        return next > 0 && next < long.MaxValue ? next : 0;
    }

    [Method("GetContactList")]

    public async ValueTask<PyValue> GetContactList(ServiceCall call)
    {
        var data = readContactList is not null && call.Session.CharacterId is > 0 and var owner
            ? await readContactList(owner, call.Cancellation) : await ReadPersonalDataAsync(call);
        var addresses = data.Contacts
            .Where(contact => contact.ContactId > 0)
            .OrderBy(contact => contact.ContactId)
            .Select(contact => (PyValue)new PyList([
                new PyInt(contact.ContactId),
                new PyInt(contact.InWatchlist ? 1 : 0),
                new PyInt(contact.RelationshipId),
                new PyInt(contact.LabelMask),
            ]))
            .ToArray();
        var blocked = data.BlockedSenders
            .Where(senderId => senderId > 0)
            .Distinct()
            .Order()
            .Select(senderId => (PyValue)new PyList([new PyInt(senderId)]))
            .ToArray();

        return Py.KeyVal(
            ("addresses", Py.Rowset(["contactID", "inWatchlist", "relationshipID", "labelMask"], addresses)),
            ("blocked", Py.Rowset(["senderID"], blocked)));
    }

    [Method("GetLabels")]

    public async ValueTask<PyValue> GetLabels(ServiceCall call)
    {
        var data = await ReadPersonalDataAsync(call);
        var entries = data.Labels
            .Where(label => label.Key > 0)
            .OrderBy(label => label.Key)
            .Select(label => new KeyValuePair<PyValue, PyValue>(
                new PyInt(label.Key),
                Py.KeyVal(
                    ("labelID", new PyInt(label.Key)),
                    ("name", new PyStr(label.Value.Name)),
                    ("color", Nullable(label.Value.Color)))))
            .ToArray();
        return new PyDict(entries);
    }

    [Method("CreateLabel")]
    public async ValueTask<PyValue> CreateLabel(ServiceCall call)
    {
        var rawName = call.Args.Count > 0 ? Eve.Macho.JsSemantics.StringValue(call.Arg(0)) ?? "" : "";
        if (rawName.Length > 40)
            throw MachoErrors.ThrowUserError("CHARMGR_CONTACT_LABEL_NAME_LIMIT_EXCEEDED");
        var name = rawName.Trim();
        var color = call.Args.Count > 1 && call.Arg(1) is not PyNone ? NormalizeInteger(call.Arg(1)) : (long?)null;
        long labelId = 0;
        var updated = await UpdatePersonalDataAsync(call, data =>
        {
            var hint = data.NextContactLabelId is > 0 ? data.NextContactLabelId.Value : 1;
            const long highestLabelId = 1L << 62;
            labelId = 1;
            while (labelId < hint && labelId < highestLabelId)
                labelId <<= 1;
            if (labelId < hint)
                labelId = 1;
            var start = labelId;
            while (data.Labels.ContainsKey(labelId))
            {
                labelId = labelId == highestLabelId ? 1 : labelId << 1;
                if (labelId == start)
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("There are no unused contact labels.")));
            }
            var labels = new Dictionary<long, CharMgrContactLabel>(data.Labels);
            labels[labelId] = new CharMgrContactLabel(name, color);
            return data with { Labels = labels, NextContactLabelId = labelId < highestLabelId ? labelId << 1 : null };
        });
        return updated is not null && labelId > 0 ? new PyInt(labelId) : None;
    }

    [Method("DeleteLabel")]
    public async ValueTask<PyValue> DeleteLabel(ServiceCall call)
    {
        var labelId = call.Args.Count > 0 ? NormalizeInteger(call.Arg(0)) : 0;
        if (labelId <= 0)
            return None;
        await UpdatePersonalDataAsync(call, data =>
        {
            var labels = data.Labels.Where(entry => entry.Key != labelId).ToDictionary();
            var contacts = data.Contacts.Select(contact => contact with { LabelMask = contact.LabelMask & ~labelId }).ToArray();
            return data with { Labels = labels, Contacts = contacts };
        });
        return None;
    }

    [Method("EditLabel")]
    public async ValueTask<PyValue> EditLabel(ServiceCall call)
    {
        if (call.Args.Count == 0)
            return None;
        var labelId = NormalizeInteger(call.Arg(0));
        if (labelId <= 0)
            return None;
        var hasName = call.Args.Count > 1 && call.Arg(1) is not PyNone;
        var hasColor = call.Args.Count > 2 && call.Arg(2) is not PyNone;
        var name = hasName ? Eve.Macho.JsSemantics.StringValue(call.Arg(1)) ?? "" : "";
        if (hasName && name.Length > 40)
            throw MachoErrors.ThrowUserError("CHARMGR_CONTACT_LABEL_NAME_LIMIT_EXCEEDED");
        var color = hasColor ? NormalizeInteger(call.Arg(2)) : 0;
        await UpdatePersonalDataAsync(call, data =>
        {
            var old = data.Labels.GetValueOrDefault(labelId) ?? new CharMgrContactLabel("", null);
            var labels = new Dictionary<long, CharMgrContactLabel>(data.Labels);
            labels[labelId] = new CharMgrContactLabel(hasName ? name : old.Name, hasColor ? color : old.Color);
            return data with { Labels = labels };
        });
        return None;
    }
    [Method("AssignLabels")]
    public async ValueTask<PyValue> AssignLabels(ServiceCall call)
    {
        var contactIds = call.Args.Count > 0 ? BoundedContactOwnerIds(call.Arg(0)) : new HashSet<long>();
        var labelMask = call.Args.Count > 1 ? NormalizeInteger(call.Arg(1)) : 0;
        if (labelMask <= 0 || contactIds.Count == 0)
            return None;
        await UpdatePersonalDataAsync(call, data =>
        {
            var contacts = data.Contacts.ToDictionary(contact => contact.ContactId);
            foreach (var contactId in contactIds)
            {
                if (contacts.TryGetValue(contactId, out var existing))
                    contacts[contactId] = existing with { LabelMask = existing.LabelMask | labelMask };
            }
            return data with { Contacts = contacts.Values.OrderBy(contact => contact.ContactId).ToArray() };
        });
        return None;
    }

    [Method("RemoveLabels")]
    public async ValueTask<PyValue> RemoveLabels(ServiceCall call)
    {
        var contactIds = call.Args.Count > 0 ? BoundedContactOwnerIds(call.Arg(0)) : new HashSet<long>();
        var labelMask = call.Args.Count > 1 ? NormalizeInteger(call.Arg(1)) : 0;
        if (labelMask <= 0 || contactIds.Count == 0)
            return None;
        await UpdatePersonalDataAsync(call, data => data with
        {
            Contacts = data.Contacts.Select(contact => contactIds.Contains(contact.ContactId)
                ? contact with { LabelMask = contact.LabelMask & ~labelMask }
                : contact).ToArray(),
        });
        return None;
    }

    [Method("GetOwnerNoteLabels")]
    public async ValueTask<PyValue> GetOwnerNoteLabels(ServiceCall call)
    {
        var data = await ReadPersonalDataAsync(call);
        var rows = data.OwnerNotes
            .Where(note => note.NoteId > 0)
            .OrderBy(note => note.NoteId)
            .Select(note => (PyValue)new PyList([new PyInt(note.NoteId), new PyStr(note.Label ?? "")]))
            .ToArray();
        return Py.Rowset(["noteID", "label"], rows);
    }

    [Method("GetOwnerNote")]

    public async ValueTask<PyValue> GetOwnerNote(ServiceCall call)
    {
        var noteId = IdOf(call.Arg(0)) ?? 0;
        var note = readOwnerNote is not null && call.Session.CharacterId is > 0 and var owner
            ? await readOwnerNote(owner, noteId, call.Cancellation)
            : (await ReadPersonalDataAsync(call)).OwnerNotes.FirstOrDefault(entry => entry.NoteId == noteId);

        return new PyList([Py.KeyVal(
            ("noteID", new PyInt(noteId)),
            ("label", new PyStr(note?.Label ?? "")),
            ("note", new PyStr(note?.Note ?? "")))]);
    }

    [Method("GetNote")]

    public async ValueTask<PyValue> GetNote(ServiceCall call)
    {
        var itemId = IdOf(call.Arg(0)) ?? 0;
        var data = await ReadPersonalDataAsync(call);
        return new PyStr(data.ItemNotes.GetValueOrDefault(itemId, ""));
    }

    [Method("GetPrivateInfoOnCorpChange")]
    public async ValueTask<PyValue> GetPrivateInfoOnCorpChange(ServiceCall call)
    {
        var characterId = call.Session.CharacterId ?? 0;
        var character = characterId > 0
            ? await characters.GetAsync(characterId, call.Cancellation)
            : null;
        var corporationId = character?.CorporationId ??
            call.Session.GetInt("corporationID") ??
            call.Session.GetInt("corpid") ??
            0;
        var startedMs = characterId > 0 && readCorporationMemberStartedMs is not null
            ? await readCorporationMemberStartedMs(characterId, call.Cancellation)
            : null;
        var corporationDateTime = startedMs is > 0
            ? new PyLong(Py.FileTimeFromUnixMs(startedMs.Value))
            : character is not null ? FileTime(character.CreatedAt) : None;

        return Py.KeyVal(
            ("corporationID", corporationId > 0 ? new PyInt(corporationId) : None),
            ("corporationDateTime", corporationDateTime));
    }

    [Method("GetOrganizationInfoForCharacters")]
    public async ValueTask<PyValue> GetOrganizationInfoForCharacters(ServiceCall call)
    {
        var requestedIds = ListItems(call.Arg(0));
        if (requestedIds.Count > MaxOrganizationInfoCharacterIds)
        {
            throw MachoErrors.ThrowUserError("CHARMGR_BULK_LIMIT_EXCEEDED");
        }

        var characterIds = requestedIds
            .Select(value => NormalizeInteger(value))
            .Where(id => id > 0)
            .Distinct()
            .ToArray();
        if (characterIds.Length == 0)
        {
            return new PyDict([]);
        }

        var characterRows = readCharactersByIds is null
            ? await characters.GetManyAsync(characterIds, call.Cancellation)
            : await readCharactersByIds(characterIds, call.Cancellation);
        var charactersById = characterRows.ToDictionary(character => character.Id);
        var organizationInfo = readOrganizationInfo is null
            ? new Dictionary<long, CharMgrOrganizationInfo>()
            : await readOrganizationInfo(characterRows, call.Cancellation);

        var entries = new List<KeyValuePair<PyValue, PyValue>>(characterIds.Length);
        foreach (var characterId in characterIds)
        {
            var corporationId = 0L;
            var allianceId = 0L;
            var warFactionId = 0L;
            if (charactersById.TryGetValue(characterId, out var character))
            {
                corporationId = character.CorporationId;
                allianceId = character.AllianceId ?? 0;
                if (organizationInfo.TryGetValue(characterId, out var organization))
                {
                    corporationId = organization.CorporationId;
                    allianceId = organization.AllianceId;
                    warFactionId = organization.WarFactionId;
                }
            }

            entries.Add(new KeyValuePair<PyValue, PyValue>(
                new PyInt(characterId),
                Py.KeyVal(
                    ("corporationID", new PyInt(corporationId)),
                    ("allianceID", new PyInt(allianceId)),
                    ("warFactionID", new PyInt(warFactionId)))));
        }
        return new PyDict(entries);
    }

    [Method("EditContact")]
    public ValueTask<PyValue> EditContact(ServiceCall call) => AddOrEditContactAsync(call, ContactEditNotificationType);

    [Method("AddContact")]
    public ValueTask<PyValue> AddContact(ServiceCall call) => AddOrEditContactAsync(call, ContactAddNotificationType);

    public Func<ServiceCall, long, CancellationToken, Task<int>>? ApproveContactNotificationCostAsync { get; init; }
    public Func<ServiceCall, long, int, long, string, int, CancellationToken, ValueTask>? WritePricedContactNotificationAsync { get; init; }

    private const int ContactAddNotificationType = 89;
    private const int ContactEditNotificationType = 90;

    private async ValueTask<PyValue> AddOrEditContactAsync(ServiceCall call, int notificationType)
    {
        var senderId = call.Session.CharacterId ?? 0;
        var contactId = NormalizeInteger(call.Arg(0));
        var relationshipId = call.Args.Count > 1 ? NormalizeInteger(call.Arg(1)) : 0;
        var inWatchlist = call.Args.Count > 2 && NormalizeBoolean(call.Arg(2));
        var sendNotification = call.Args.Count > 3 && NormalizeBoolean(call.Arg(3));
        var message = call.Args.Count > 4 ? OptionalText(call.Arg(4)) ?? "" : "";
        var notify = sendNotification && senderId > 0 && contactId >= 90_000_000 && contactId != senderId &&
            (writeContactNotification is not null || WritePricedContactNotificationAsync is not null) &&
            await ReadCharacterByIdAsync(contactId, call.Cancellation) is not null &&
            !(await ReadBlockedOwnersAsync(contactId, call.Cancellation)).Contains(senderId);
        var cost = notify && ApproveContactNotificationCostAsync is { } approve
            ? await approve(call, contactId, call.Cancellation) : 0;
        var watchlistAdded = false;
        var updated = await UpdatePersonalDataAsync(call, data =>
        {
            if (contactId <= 0)
            {
                return data;
            }

            var existing = data.Contacts.FirstOrDefault(contact => contact.ContactId == contactId);
            watchlistAdded = inWatchlist && existing?.InWatchlist != true;
            var contact = new CharMgrContact(contactId, inWatchlist, relationshipId, existing?.LabelMask ?? 0);
            return data with
            {
                Contacts = data.Contacts.Where(item => item.ContactId != contactId)
                    .Append(contact).OrderBy(item => item.ContactId).ToArray(),
            };
        });

        if (updated is not null && contactId > 0)
            call.Session.SendNotification("OnPersonalContactsUpdated", "charid",
                new PyList([new PyLong(contactId)]), new PyInt(relationshipId), new PyInt(inWatchlist ? 1 : 0));
        if (updated is not null && watchlistAdded && contactId != senderId)
            watchlistEntryAdded?.Invoke(senderId, contactId);

        if (updated is not null && notify)
        {
            if (WritePricedContactNotificationAsync is { } write)
                await write(call, contactId, notificationType, relationshipId, message, cost, call.Cancellation);
            else if (writeContactNotification is not null)
                await writeContactNotification(senderId, contactId, notificationType, relationshipId, message, call.Cancellation);
        }
        return None;
    }

    [Method("AddOwnerNote")]
    public async ValueTask<PyValue> AddOwnerNote(ServiceCall call)
    {
        var label = OptionalText(call.Args.Count > 0 ? call.Arg(0) : new PyStr("")) ?? "";
        var noteText = OptionalText(call.Args.Count > 1 ? call.Arg(1) : new PyStr("")) ?? "";
        if (label.Length > 82)
            throw MachoErrors.ThrowUserError("CHARMGR_NOTE_LABEL_LIMIT_EXCEEDED");
        if (noteText.Length > 3900)
            throw MachoErrors.ThrowUserError("CHARMGR_NOTE_LIMIT_EXCEEDED");
        var noteId = 0L;
        await UpdatePersonalDataAsync(call, data =>
        {
            var id = NextOwnerNoteId(data, data.OwnerNotes);
            if (id <= 0)
            {
                return data;
            }

            noteId = id;
            return data with
            {
                OwnerNotes = [.. data.OwnerNotes, new CharMgrOwnerNote(id, label, noteText)],
                NextOwnerNoteId = id + 1,
            };
        });
        return new PyInt(noteId);
    }

    [Method("BlockOwners")]
    public async ValueTask<PyValue> BlockOwners(ServiceCall call)
    {
        var ownerIds = BoundedContactOwnerIds(call.Arg(0));
        await UpdatePersonalDataAsync(call, data => data with
        {
            BlockedSenders = data.BlockedSenders.Concat(ownerIds).Distinct().Order().ToArray(),
        });
        return None;
    }

    [Method("DeleteContacts")]
    public async ValueTask<PyValue> DeleteContacts(ServiceCall call)
    {
        var contactIds = BoundedContactOwnerIds(call.Arg(0));
        await UpdatePersonalDataAsync(call, data => data with
        {
            Contacts = data.Contacts.Where(contact => !contactIds.Contains(contact.ContactId)).ToArray(),
        });
        return None;
    }

    [Method("EditContactsRelationshipID")]
    public async ValueTask<PyValue> EditContactsRelationshipID(ServiceCall call)
    {
        var contactIds = BoundedContactOwnerIds(call.Arg(0));
        var relationshipId = NormalizeInteger(call.Arg(1));
        await UpdatePersonalDataAsync(call, data =>
        {
            var contacts = data.Contacts.ToDictionary(contact => contact.ContactId);
            foreach (var contactId in contactIds)
            {
                var existing = contacts.GetValueOrDefault(contactId);
                contacts[contactId] = new CharMgrContact(
                    contactId,
                    existing?.InWatchlist ?? false,
                    relationshipId,
                    existing?.LabelMask ?? 0);
            }
            return data with { Contacts = contacts.Values.OrderBy(contact => contact.ContactId).ToArray() };
        });
        return None;
    }

    [Method("EditOwnerNote")]
    public async ValueTask<PyValue> EditOwnerNote(ServiceCall call)
    {
        var noteId = call.Args.Count > 0 ? NormalizeInteger(call.Arg(0)) : 0;
        var label = call.Args.Count > 1 ? OptionalText(call.Arg(1)) : null;
        var noteText = call.Args.Count > 2 ? OptionalText(call.Arg(2)) : null;
        if (label is { Length: > 82 })
            throw MachoErrors.ThrowUserError("CHARMGR_NOTE_LABEL_LIMIT_EXCEEDED");
        if (noteText is { Length: > 3900 })
            throw MachoErrors.ThrowUserError("CHARMGR_NOTE_LIMIT_EXCEEDED");
        await UpdatePersonalDataAsync(call, data =>
        {
            var notes = data.OwnerNotes.ToList();
            var index = notes.FindIndex(note => note.NoteId == noteId);
            if (noteId <= 0 || index < 0)
            {
                return data;
            }
            var previous = notes[index];
            notes[index] = previous with
            {
                Label = label ?? previous.Label,
                Note = noteText ?? previous.Note,
            };
            return data with { OwnerNotes = notes.OrderBy(note => note.NoteId).ToArray() };
        });
        return None;
    }

    [Method("LogSettings")]
    public async ValueTask<PyValue> LogSettings(ServiceCall call)
    {
        if (call.Session.CharacterId is { } characterId && characterId > 0 &&
            writeLogSettings is not null &&
            await characters.GetAsync(characterId, call.Cancellation) is not null)
        {
            var settings = call.Arg(0);
            if (settings is not (PyDict or PyList or PyTuple or PyObjectEx or PyObject))
            {
                settings = new PyDict([]);
            }
            if (!IsBoundedCharacterSettingsValue(settings))
                throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("Character settings are limited to 100 KB, 20,000 values, and 64 nesting levels.")));
            await writeLogSettings(characterId, settings, call.Cancellation);
        }
        return None;
    }

    [Method("RemoveOwnerNote")]
    public async ValueTask<PyValue> RemoveOwnerNote(ServiceCall call)
    {
        var noteId = call.Args.Count > 0 ? NormalizeInteger(call.Arg(0)) : 0;
        await UpdatePersonalDataAsync(call, data =>
        {
            var notes = data.OwnerNotes.ToList();
            var index = notes.FindIndex(note => note.NoteId == noteId);
            if (noteId <= 0 || index < 0)
            {
                return data;
            }

            notes.RemoveAt(index);
            return data with { OwnerNotes = notes.OrderBy(note => note.NoteId).ToArray() };
        });
        return None;
    }

    [Method("SetActivityStatus")]
    public async ValueTask<PyValue> SetActivityStatus(ServiceCall call)
    {
        if (call.Session.CharacterId is { } characterId && characterId > 0 &&
            writeActivityStatus is not null &&
            await ReadCharacterByIdAsync(characterId, call.Cancellation) is not null)
        {
            var status = NormalizeInteger(call.Kwarg("status") ?? call.Arg(0));
            var extraInfo = OptionalText(call.Kwarg("extraInfo") ?? call.Arg(1));
            if (extraInfo is { Length: > 32 })
                throw MachoErrors.ThrowUserError("CHARMGR_ACTIVITY_INFO_LIMIT_EXCEEDED");
            await writeActivityStatus(characterId, status, extraInfo, call.Cancellation);
        }
        return None;
    }

    [Method("SetNote")]
    public async ValueTask<PyValue> SetNote(ServiceCall call)
    {
        var itemId = call.Args.Count > 0 ? NormalizeInteger(call.Arg(0)) : 0;
        var noteText = OptionalText(call.Args.Count > 1 ? call.Arg(1) : new PyStr("")) ?? "";
        if (noteText.Length > 5000)
            throw MachoErrors.ThrowUserError("CHARMGR_ITEM_NOTE_LIMIT_EXCEEDED");
        await UpdatePersonalDataAsync(call, data =>
        {
            if (itemId <= 0)
            {
                return data;
            }

            var notes = new Dictionary<long, string>(data.ItemNotes);
            if (noteText.Length == 0)
            {
                notes.Remove(itemId);
            }
            else
            {
                notes[itemId] = noteText;
            }
            return data with { ItemNotes = notes };
        });
        return None;
    }

    [Method("UnblockOwners")]
    public async ValueTask<PyValue> UnblockOwners(ServiceCall call)
    {
        var ownerIds = BoundedContactOwnerIds(call.Arg(0));
        await UpdatePersonalDataAsync(call, data => data with
        {
            BlockedSenders = data.BlockedSenders.Where(id => !ownerIds.Contains(id)).ToArray(),
        });
        return None;
    }

    [Method("GetRecentShipKillsAndLosses")]
    public async ValueTask<PyValue> GetRecentShipKillsAndLosses(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } characterId || characterId <= 0 ||
            await ReadCharacterByIdAsync(characterId, call.Cancellation) is null)
        {
            return None;
        }

        var beforeKillId = call.Arg(1) is PyNone ? 0L : IdOf(call.Arg(1));
        if (call.Args.Count < 2 ||
            !PageValue(call.Arg(0), out var num) ||
            beforeKillId is null or < 0 ||
            num == 0)
        {
            return new PyList([]);
        }

        return new PyList(await readRecentShipKillmailPage(
            characterId, Math.Min(num, 25), beforeKillId.Value, call.Cancellation));
    }
}

/// <summary>The station data shared by the homeStation and charMgr read paths.</summary>
public sealed record HomeStationLocation(
    long Id, int TypeId, string? Name, int SolarSystemId, int ConstellationId, int RegionId, long OwnerId, bool IsFallback);

public sealed record HomeStationCandidate(HomeStationLocation Location, bool IsCurrentStation, bool IsSchoolHQ);

public sealed record HomeStationStructure(HomeStationLocation? Location, bool PersistentlyDeployed, bool IsLost);

public sealed record HomeStationResolution(Character? Character, HomeStationLocation? Location);

public enum SelfDestructCloneError { Unavailable = 0, NotDocked = 1, NotInCapsule = 2, AlreadyHome = 3 }

public sealed class HomeStationResolver(
    Func<long, CancellationToken, Task<Character?>> readCharacter,
    StationCatalog stations,
    CreationCatalog creation,
    Func<long, CancellationToken, Task<HomeStationStructure?>> readStructure,
    Func<Character, CancellationToken, Task<IReadOnlyList<HomeStationLocation>>>? readCorporationOfficeCandidates = null)
{
    public async ValueTask<Character?> ReadCharacterAsync(ServiceCall call) =>
        call.Session.CharacterId is { } characterId
            ? await readCharacter(characterId, call.Cancellation)
            : null;

    public async ValueTask<HomeStationResolution> ResolveAsync(ServiceCall call)
    {
        if (await ReadCharacterAsync(call) is not { } character)
            return new(null, null);

        return new(character, await ResolveHomeAsync(character, call.Cancellation));
    }

    public async ValueTask<HomeStationLocation?> ResolveHomeAsync(Character character, CancellationToken cancellationToken = default)
    {
        if (stations.Get(character.HomeStationId) is { } home)
            return FromStation(home, false);

        var structure = await readStructure(character.HomeStationId, cancellationToken);
        if (structure is { PersistentlyDeployed: true, Location: { } location })
            return location with { IsFallback = false };

        if (character.HomeStationId > 0 && (structure is null || structure.IsLost))
            return ResolveNpcFallback(character);

        return stations.Get(character.StationId) is { } current
            ? FromStation(current, true)
            : null;
    }

    public async ValueTask<IReadOnlyList<HomeStationCandidate>> ResolveCandidatesAsync(Character character, ServiceCall call)
    {
        var school = SchoolStation(character);
        var currentId = CurrentLocationId(call.Session);
        var locations = new List<HomeStationLocation>();
        if (school is not null)
            locations.Add(FromStation(school, false));
        if (readCorporationOfficeCandidates is not null)
            locations.AddRange(await readCorporationOfficeCandidates(character, call.Cancellation));
        if (await ResolveLocationAsync(currentId, call.Cancellation) is { } current)
            locations.Add(current);

        var seen = new HashSet<long>();
        return locations
            .Where(location => location.Id > 0 && seen.Add(location.Id))
            .Select(location => new HomeStationCandidate(location, location.Id == currentId, location.Id == school?.Id))
            .ToArray();
    }

    public async ValueTask<HomeStationLocation?> ResolveLocationAsync(long id, CancellationToken cancellationToken = default)
    {
        if (id <= 0)
            return null;
        if (stations.Get(id) is { } station)
            return FromStation(station, false);
        return await readStructure(id, cancellationToken) is { PersistentlyDeployed: true, Location: { } location }
            ? location with { IsFallback = false }
            : null;
    }

    public HomeStationLocation? ResolveNpcFallback(Character character) =>
        (SchoolStation(character) ?? stations.Get(character.StationId)) is { } station ? FromStation(station, true) : null;

    private Station? SchoolStation(Character character)
    {
        var school = creation.SchoolFor(character.SchoolId, character.RaceId);
        var starter = school is null ? null : creation.StarterFor(school.CorporationId);
        return starter is null ? null : stations.Get(starter.StationId);
    }

    internal static long CurrentLocationId(ClientSession session)
    {
        var stationId = session.GetInt("stationid");
        if (stationId is not > 0)
            stationId = session.GetInt("stationID");
        if (stationId is > 0)
            return stationId.Value;

        var structureId = session.GetInt("structureid");
        if (structureId is not > 0)
            structureId = session.GetInt("structureID");
        if (structureId is > 0)
        {
            var shipId = session.GetInt("shipid");
            if (shipId is not > 0)
                shipId = session.GetInt("shipID");
            return structureId == shipId ? 0 : structureId.Value;
        }

        return 0;
    }

    private static HomeStationLocation FromStation(Station station, bool isFallback) =>
        new(station.Id, station.TypeId, station.Name, station.SolarSystemId, station.ConstellationId,
            station.RegionId, station.OwnerId, isFallback);
}

[Service("home_station")]
public sealed partial class HomeStationService(
    HomeStationResolver homeStations,
    Func<long, long, bool, long, CancellationToken, Task<HomeStationChangeResult>>? tryChangeHomeStationAsync = null,
    Func<long, CancellationToken, Task<bool>>? resetRemoteChangeTimeAsync = null,
    Func<long>? nowFileTime = null,
    Func<ServiceCall, Character, HomeStationLocation, long, long, Task>? destroyDockedClone = null)
{
    private const string ValidationErrorClass = "homestation.validation.ChangeHomeStationValidationError";
    private const string RemoteChangeNotExpectedErrorClass = "homestation.error.RemoteChangeNotExpectedError";
    private const int UnhandledException = 0;
    private const int StationInWormhole = 1;
    private const int AlreadyHomeStation = 2;
    private const int RemoteCooldown = 3;
    private const int InvalidCandidate = 5;
    private readonly Func<long> _nowFileTime = nowFileTime ?? (() => DateTime.UtcNow.ToFileTimeUtc());

    [Method("self_destruct_clone")]
    public async ValueTask<PyValue> SelfDestructClone(ServiceCall call)
    {
        var session = call.Session;
        var dock = HomeStationResolver.CurrentLocationId(session);
        var ship = session.GetInt("shipid") ?? session.GetInt("shipID");
        if (dock <= 0)
            throw SelfDestructError(SelfDestructCloneError.NotDocked);
        var (character, home) = await homeStations.ResolveAsync(call);
        if (character is null || home is null || destroyDockedClone is null)
            throw SelfDestructError(SelfDestructCloneError.Unavailable);
        if (home.Id == dock)
            throw SelfDestructError(SelfDestructCloneError.AlreadyHome);
        if (ship is not > 0 || ship != character.ShipId)
            throw SelfDestructError(SelfDestructCloneError.NotInCapsule);
        await destroyDockedClone(call, character, home, dock, ship.Value);
        return PyNone.Instance;
    }

    public static MachoWrappedException SelfDestructError(SelfDestructCloneError code) =>
        WrappedValidationError("homestation.validation.SelfDestructCloneValidationError", [(int)code]);

    [Method("get_home_station")]
    public async ValueTask<PyValue> GetHomeStation(ServiceCall call)
    {
        var resolution = await homeStations.ResolveAsync(call);
        if (resolution.Character is not { } character)
            throw new InvalidOperationException("The current character has no home-station record.");
        if (resolution.Location is not { } station)
            throw new InvalidOperationException($"Home station {character.HomeStationId} is unavailable.");

        var header = Py.Tuple(
            Py.Tuple(new PyToken("homestation.types.StationData")),
            Py.Dict(
                ("is_fallback", station.IsFallback ? PyBool.True : PyBool.False),
                ("solar_system_id", new PyInt(station.SolarSystemId)),
                ("id", new PyInt(station.Id)),
                ("type_id", new PyInt(station.TypeId))));
        return new PyObjectEx(ObjectExKind.Ex2, header, [], []);
    }

    [Method("get_home_station_candidates")]
    public async ValueTask<PyValue> GetHomeStationCandidates(ServiceCall call)
    {
        if (await homeStations.ReadCharacterAsync(call) is not { } character)
            return new PyList([]);

        var now = _nowFileTime();
        var remoteCooldown = character.NextRemoteHomeStationChangeFileTime > now;
        var candidates = await homeStations.ResolveCandidatesAsync(character, call);
        return new PyList(candidates.Select(candidate => CandidatePayload(candidate, character, remoteCooldown)).ToArray());
    }

    [Method("get_next_remote_change_time")]
    public async ValueTask<PyValue> GetNextRemoteChangeTime(ServiceCall call)
    {
        if (await homeStations.ReadCharacterAsync(call) is not { } character)
            return PyNone.Instance;

        var fileTime = character.NextRemoteHomeStationChangeFileTime;
        return fileTime > _nowFileTime()
            ? PythonDatetime(DateTime.FromFileTimeUtc(fileTime))
            : PyNone.Instance;
    }

    [Method("set_home_station")]
    public async ValueTask<PyValue> SetHomeStation(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } characterId ||
            await homeStations.ReadCharacterAsync(call) is not { } character)
            throw ValidationError(InvalidCandidate);

        var stationId = ParseStationId(call.Arg(0));
        var candidates = await homeStations.ResolveCandidatesAsync(character, call);
        var candidate = candidates.FirstOrDefault(item => item.Location.Id == stationId);
        if (stationId is null || candidate is null)
            throw ValidationError(InvalidCandidate);

        if (IsWormholeHomeStationSystem(candidate.Location.SolarSystemId))
            throw ValidationError(StationInWormhole);
        if (candidate.Location.Id == character.HomeStationId)
            throw ValidationError(AlreadyHomeStation);

        var isRemote = !candidate.IsCurrentStation && !candidate.IsSchoolHQ;
        if (isRemote && !call.Arg(1).Equals(PyBool.True))
            throw new MachoWrappedException(MachoErrors.Wrapped(
                RemoteChangeNotExpectedErrorClass,
                [],
                [new KeyValuePair<PyValue, PyValue>(new PyStr("msg"), new PyStr("RemoteChangeNotExpectedError"))]));

        var now = _nowFileTime();
        if (isRemote && character.NextRemoteHomeStationChangeFileTime > now)
            throw ValidationError(RemoteCooldown);
        if (tryChangeHomeStationAsync is null)
            throw new InvalidOperationException("Home-station mutation is not configured.");

        var result = await tryChangeHomeStationAsync(characterId, candidate.Location.Id, isRemote, now, call.Cancellation);
        switch (result)
        {
            case HomeStationChangeResult.Changed:
                SetSessionHomeStation(call.Session, candidate.Location.Id);
                call.Session.SendNotification("OnHomeStationChanged", "charid", new PyInt(candidate.Location.Id));
                return PyNone.Instance;
            case HomeStationChangeResult.AlreadyHome:
                throw ValidationError(AlreadyHomeStation);
            case HomeStationChangeResult.RemoteCooldown:
                throw ValidationError(RemoteCooldown);
            case HomeStationChangeResult.CharacterMissing:
                throw ValidationError(InvalidCandidate);
            default:
                throw ValidationError(UnhandledException);
        }
    }

    [Method("reset_remote_change_time")]
    public async ValueTask<PyValue> ResetRemoteChangeTime(ServiceCall call)
    {
        if (!GameMasterRoles.Has(call.Session, GameMasterRoles.Staff | GameMasterRoles.Programmer))
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("QA account role required")));
        if (call.Session.CharacterId is { } characterId)
        {
            if (resetRemoteChangeTimeAsync is null)
                throw new InvalidOperationException("Home-station cooldown reset is not configured.");
            await resetRemoteChangeTimeAsync(characterId, call.Cancellation);
        }
        return PyNone.Instance;
    }

    private static PyValue CandidatePayload(HomeStationCandidate candidate, Character character, bool remoteCooldown)
    {
        var errors = CandidateErrors(candidate, character, remoteCooldown);
        var location = candidate.Location;
        var header = Py.Tuple(
            Py.Tuple(new PyToken("homestation.types.StationCandidateData")),
            Py.Dict(
                ("errors", new PyList(errors)),
                ("solar_system_id", new PyInt(location.SolarSystemId)),
                ("type_id", new PyInt(location.TypeId)),
                ("is_current_station", candidate.IsCurrentStation ? PyBool.True : PyBool.False),
                ("is_school_hq", candidate.IsSchoolHQ ? PyBool.True : PyBool.False),
                ("id", new PyInt(location.Id))));
        return new PyObjectEx(ObjectExKind.Ex2, header, [], []);
    }

    private static List<PyValue> CandidateErrors(HomeStationCandidate candidate, Character character, bool remoteCooldown)
    {
        var errors = new List<PyValue>();
        if (IsWormholeHomeStationSystem(candidate.Location.SolarSystemId))
            errors.Add(new PyInt(StationInWormhole));
        if (candidate.Location.Id == character.HomeStationId)
            errors.Add(new PyInt(AlreadyHomeStation));
        if (errors.Count == 0 && remoteCooldown && !candidate.IsCurrentStation && !candidate.IsSchoolHQ)
            errors.Add(new PyInt(RemoteCooldown));
        return errors;
    }

    // Thera has wormhole space, but retail allows home stations in its NPC stations.
    private static bool IsWormholeHomeStationSystem(int solarSystemId) =>
        solarSystemId is >= 31_000_000 and <= 31_999_999 && solarSystemId != 31_000_005;

    private static long? ParseStationId(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => null,
    };

    private static void SetSessionHomeStation(ClientSession session, long stationId)
    {
        var value = new PyInt(stationId);
        session.Set("homeStationID", value);
        session.Set("homestationid", value);
        session.Set("cloneStationID", value);
        session.Set("clonestationid", value);
    }

    private static MachoWrappedException ValidationError(params int[] codes) =>
        WrappedValidationError(ValidationErrorClass, codes);

    private static MachoWrappedException WrappedValidationError(string errorClass, int[] codes)
    {
        var errors = new PyList(codes.Select(code => (PyValue)new PyInt(code)).ToArray());
        return new MachoWrappedException(MachoErrors.Wrapped(
            errorClass,
            [errors],
            [new KeyValuePair<PyValue, PyValue>(new PyStr("errors"), errors)]));
    }

    private static PyCPickled PythonDatetime(DateTime date)
    {
        Span<byte> datetime = stackalloc byte[10];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(datetime, (ushort)date.Year);
        datetime[2] = (byte)date.Month;
        datetime[3] = (byte)date.Day;
        datetime[4] = (byte)date.Hour;
        datetime[5] = (byte)date.Minute;
        datetime[6] = (byte)date.Second;
        var microsecond = (int)((date.Ticks % TimeSpan.TicksPerSecond) / 10);
        datetime[7] = (byte)(microsecond >> 16);
        datetime[8] = (byte)(microsecond >> 8);
        datetime[9] = (byte)microsecond;

        using var pickle = new System.IO.MemoryStream();
        pickle.WriteByte(0x80);
        pickle.WriteByte(0x02);
        pickle.Write(System.Text.Encoding.ASCII.GetBytes("cdatetime\ndatetime\nq\0c_codecs\nencode\nq\u0001X"));
        WriteUnicode(pickle, System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.Latin1.GetString(datetime)));
        pickle.Write(System.Text.Encoding.ASCII.GetBytes("q\u0002X"));
        WriteUnicode(pickle, System.Text.Encoding.ASCII.GetBytes("latin1"));
        pickle.Write(System.Text.Encoding.ASCII.GetBytes("q\u0003"));
        pickle.WriteByte(0x86);
        pickle.Write(System.Text.Encoding.ASCII.GetBytes("q\u0004Rq\u0005"));
        pickle.WriteByte(0x85);
        pickle.Write(System.Text.Encoding.ASCII.GetBytes("q\u0006Rq\u0007."));
        return new PyCPickled(pickle.ToArray());
    }

    private static void WriteUnicode(System.IO.Stream stream, byte[] value)
    {
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, value.Length);
        stream.Write(length);
        stream.Write(value);
    }
}
