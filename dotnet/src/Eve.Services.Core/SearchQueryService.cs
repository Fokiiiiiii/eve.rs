namespace Eve.Services.Core;
using Eve.Marshal;
using Eve.Macho;

public sealed class SearchQueryService(
    ILookupDirectory directory,
    IReadOnlyList<LookupAgent>? agents = null,
    Func<CancellationToken, ValueTask<IReadOnlyList<LookupStructure>>>? structures = null) : IService
{
    private const string QueryMethod = "Query";
    private const string QuickQueryMethod = "QuickQuery";
    private const int MaxSearchLength = 256;
    private const int ItemType = 10;
    private const int StructureWithInlinedData = 13;

    public string Name => "search";

    public bool HasMethod(string method) => method is QueryMethod or QuickQueryMethod;

    public async ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        if (call.Method == QuickQueryMethod)
            return await QuickQueryAsync(call).ConfigureAwait(false);
        var search = JsSemantics.StringValue(call.Arg(0))?.Trim() ?? string.Empty;
        if (search.Length > MaxSearchLength)
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("Lookup text is too long.")));

        var exact = ReadExactMode(call.Kwarg("exact"));
        var matchesName = MatchName(search, exact);
        var resultTypes = ReadGroupIds(call.Arg(1));
        var entries = new List<KeyValuePair<PyValue, PyValue>>(resultTypes.Count);
        foreach (var resultType in resultTypes)
        {
            PyValue[] matches = search.Length == 0
                ? []
                : resultType == ItemType ? await ItemTypeIdsAsync(search, exact, call.Cancellation)
                : (await EntriesAsync(resultType, call.Cancellation).ConfigureAwait(false))
                    .Where(entry => entry.Id > 0 && !string.IsNullOrWhiteSpace(entry.Name) && matchesName(entry.Name))
                    .OrderBy(entry => Rank(entry.Name, search))
                    .ThenBy(entry => entry.Name, StringComparer.CurrentCulture)
                    .ThenBy(entry => entry.Id)
                    .Take(500)
                    .Select(entry => resultType == StructureWithInlinedData
                        ? Py.KeyVal(("structureID", InventoryWire.Id(entry.Id)), ("typeID", InventoryWire.Id(entry.TypeId)),
                            ("itemName", new PyWString(entry.Name)))
                        : (PyValue)new PyInt(entry.Id))
                    .ToArray();
            entries.Add(new KeyValuePair<PyValue, PyValue>(new PyInt(resultType), new PyList(matches)));
        }

        return new PyDict(entries);
    }

    private async ValueTask<PyValue> QuickQueryAsync(ServiceCall call)
    {
        var search = JsSemantics.StringValue(call.Arg(0))?.Trim() ?? string.Empty;
        if (search.Length > MaxSearchLength)
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("Lookup text is too long.")));
        if (search.Length == 0)
            return new PyList([]);

        var exact = ReadExactMode(call.Kwarg("exact"));
        var matchesName = MatchName(search, exact);
        var hideNpc = JsSemantics.Truthy(call.Kwarg("hideNPC") ?? PyNone.Instance);
        var onlyAltName = JsSemantics.Truthy(call.Kwarg("onlyAltName") ?? PyNone.Instance);
        var seen = new HashSet<long>();
        var matches = new List<PyValue>();
        foreach (var resultType in ReadGroupIds(call.Arg(1)))
        {
            if (resultType == StructureWithInlinedData)
                continue;
            if (resultType == ItemType)
            {
                if (!onlyAltName)
                    foreach (var id in await ItemTypeIdsAsync(search, exact, call.Cancellation))
                        if (seen.Add(id.Value)) matches.Add(id);
                continue;
            }
            var entries = await EntriesAsync(resultType, call.Cancellation).ConfigureAwait(false);
            var ranked = entries
                .Select(entry => (Entry: entry, Name: onlyAltName ? entry.AlternateName : entry.Name))
                .Where(row => row.Entry.Id > 0 && !(hideNpc && row.Entry.IsNpc) && !string.IsNullOrWhiteSpace(row.Name) &&
                    matchesName(row.Name!))
                .OrderBy(row => Rank(row.Name!, search))
                .ThenBy(row => row.Name, StringComparer.CurrentCulture)
                .ThenBy(row => row.Entry.Id)
                .Take(500);
            foreach (var row in ranked)
            {
                if (seen.Add(row.Entry.Id))
                    matches.Add(new PyInt(row.Entry.Id));
            }
        }
        return new PyList(matches);
    }

    private async ValueTask<IReadOnlyList<SearchEntry>> EntriesAsync(int resultType, CancellationToken cancellationToken)
    {
        switch (resultType)
        {
            case 1:
                return agents?.Select(row => new SearchEntry(row.Id, row.Name, IsNpc: true)).ToArray() ?? [];
            case 2:
                return (await directory.CharactersAsync(cancellationToken).ConfigureAwait(false))
                    .Select(row => new SearchEntry(row.Id, row.Name)).ToArray();
            case 3:
                return (await directory.CorporationNamesAsync(cancellationToken).ConfigureAwait(false))
                    .Select(row => new SearchEntry(row.Id, row.Name, row.TickerName, row.IsNpc)).ToArray();
            case 4:
                return (await directory.AlliancesAsync(cancellationToken).ConfigureAwait(false))
                    .Select(row => new SearchEntry(row.Id, row.Name, row.TickerName, row.IsNpc)).ToArray();
            case 5:
                return (await directory.FactionsAsync(cancellationToken).ConfigureAwait(false))
                    .Select(row => new SearchEntry(row.Id, row.Name)).ToArray();
            case 6:
                return LocationEntries(await directory.LocationsByGroupAsync(4, cancellationToken).ConfigureAwait(false));
            case 7:
                return LocationEntries(await directory.LocationsByGroupAsync(5, cancellationToken).ConfigureAwait(false));
            case 8:
                return LocationEntries(await directory.LocationsByGroupAsync(3, cancellationToken).ConfigureAwait(false));
            case 9:
                return LocationEntries(await directory.LocationsByGroupAsync(15, cancellationToken).ConfigureAwait(false));
            case StructureWithInlinedData when structures is not null:
                return (await structures(cancellationToken).ConfigureAwait(false))
                    .Select(row => new SearchEntry(row.Id, row.Name, TypeId: row.TypeId)).ToArray();
            default:
                return [];
        }
    }

    private static IReadOnlyList<SearchEntry> LocationEntries(IReadOnlyList<LookupLocation> locations) =>
        locations.Select(location => new SearchEntry(location.Id, location.Name ?? string.Empty)).ToArray();

    private async Task<PyInt[]> ItemTypeIdsAsync(string search, int exact, CancellationToken cancellationToken)
    {
        var key = LookupType.CollapseName(search);
        var terms = Words(search).Select(LookupType.CollapseName).Where(term => term.Length > 0).ToArray();
        var match = MatchName(search, exact);
        bool MatchesType(LookupType type)
        {
            if (type.Id <= 0) return false;
            if (exact is 1 or 2 or 3) return match(type.Name);
            foreach (var term in terms)
                if (!type.SearchKey.Contains(term, StringComparison.Ordinal)) return false;
            return terms.Length > 0;
        }
        var types = await directory.TypesAsync(cancellationToken).ConfigureAwait(false);
        return types.Where(MatchesType)
            .OrderBy(type => type.SearchKey == key ? 0 : type.SearchKey.StartsWith(key, StringComparison.Ordinal) ? 1 : 2)
            .ThenBy(type => type.Name, StringComparer.CurrentCulture)
            .ThenBy(type => type.Id)
            .DistinctBy(type => type.Id)
            .Take(500)
            .Select(type => new PyInt(type.Id)).ToArray();
    }

    private static IReadOnlyList<int> ReadGroupIds(PyValue value)
    {
        var values = value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => Array.Empty<PyValue>(),
        };
        var groupIds = new List<int>();
        var seen = new HashSet<int>();
        foreach (var item in values)
        {
            var number = JsSemantics.NumberValue(item);
            if (double.IsFinite(number) && Math.Truncate(number) == number && number is >= 0 and <= int.MaxValue)
            {
                var groupId = (int)number;
                if (seen.Add(groupId))
                    groupIds.Add(groupId);
            }
        }
        return groupIds;
    }

    private static int ReadExactMode(PyValue? value)
    {
        var number = JsSemantics.NumberValue(value ?? PyNone.Instance);
        return double.IsFinite(number) && Math.Truncate(number) is >= int.MinValue and <= int.MaxValue
            ? (int)Math.Truncate(number)
            : 0;
    }

    private static Func<string, bool> MatchName(string search, int exactMode)
    {
        var normalizedSearch = Normalize(search);
        if (exactMode == 3)
            return name => Normalize(name) == normalizedSearch;

        var terms = Words(normalizedSearch);
        if (exactMode == 1)
            return name =>
            {
                var nameWords = Words(Normalize(name));
                return terms.All(term => nameWords.Contains(term, StringComparer.Ordinal));
            };
        if (exactMode == 2)
            return name =>
            {
                var nameWords = Words(Normalize(name)).AsSpan();
                for (var start = 0; start <= nameWords.Length - terms.Length; start++)
                    if (nameWords.Slice(start, terms.Length).SequenceEqual(terms))
                        return true;
                return false;
            };

        var collapsedSearch = Collapse(normalizedSearch);
        if (collapsedSearch.Length == 0)
            return _ => false;
        var partialTerms = terms.Select(Collapse).Where(term => term.Length > 0).ToArray();
        return name =>
        {
            var collapsedName = Collapse(Normalize(name));
            return partialTerms.All(term => collapsedName.Contains(term, StringComparison.Ordinal));
        };
    }

    private static string[] Words(string value) => value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static int Rank(string name, string search)
    {
        var normalizedName = Normalize(name);
        var normalizedSearch = Normalize(search);
        var collapsedName = Collapse(normalizedName);
        var collapsedSearch = Collapse(normalizedSearch);
        if (normalizedName == normalizedSearch || collapsedName == collapsedSearch)
            return 0;
        if (normalizedName.StartsWith(normalizedSearch, StringComparison.Ordinal) ||
            collapsedName.StartsWith(collapsedSearch, StringComparison.Ordinal))
            return 1;
        return 2;
    }

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();

    private static string Collapse(string value)
    {
        var result = new System.Text.StringBuilder(value.Length);
        foreach (var character in value.ToLowerInvariant())
        {
            if (character is >= 'a' and <= 'z' or >= '0' and <= '9')
                result.Append(character);
        }
        return result.ToString();
    }

    private sealed record SearchEntry(long Id, string Name, string? AlternateName = null, bool IsNpc = false, long TypeId = 0);
}
