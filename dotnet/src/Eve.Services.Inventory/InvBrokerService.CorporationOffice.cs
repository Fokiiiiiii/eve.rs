using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Inventory;

public sealed record NpcCorporationOffice(long OfficeId, long ItemId, long CorporationId, long StationId)
{
    public bool Matches(long id) => id == OfficeId || id == ItemId;
    public bool Contains(long locationId) => locationId == StationId || Matches(locationId);
}

public sealed partial class InvBrokerService
{
    private async ValueTask<NpcCorporationOffice?> OfficeAtAsync(ClientSession session, CancellationToken token)
    {
        var corporation = CorporationIdOf(session);
        return readNpcCorporationOffice is not null && corporation > 0 && session.CharacterId is not null
            && DockedLocationOf(session) is { } location && location > 0
            ? await readNpcCorporationOffice(corporation, location, token) : null;
    }

    private ValueTask<NpcCorporationOffice?> NpcOfficeAtAsync(ClientSession session, CancellationToken token) =>
        StationOf(session) is { } station && stations.Get(station) is not null
            ? OfficeAtAsync(session, token)
            : ValueTask.FromResult<NpcCorporationOffice?>(null);

    private async ValueTask<NpcCorporationOffice?> CurrentOfficeAsync(Context context, ClientSession session, CancellationToken token) =>
        context.Office is { } office && await OfficeAtAsync(session, token) == office ? office : null;

    private static IEnumerable<int> CorporationDivisionFlags() =>
        Enumerable.Range(ItemFlags.CorpSAG1, ItemFlags.CorpSAG7 - ItemFlags.CorpSAG1 + 1).Append(ItemFlags.CorpDeliveries).Append(ItemFlags.Deliveries);

    private async Task<IReadOnlyList<ItemRow>> OfficeContentsAsync(Context context, ClientSession session,
        CancellationToken token, IEnumerable<int>? requestedFlags = null, bool subscribe = false)
    {
        if (session.CharacterId is not { } character || await CurrentOfficeAsync(context, session, token) is not { } office)
            return [];

        var allowed = new HashSet<int>();
        foreach (var division in (requestedFlags ?? CorporationDivisionFlags()).Distinct())
        {
            if (ItemFlags.IsCorporationHangar(division)
                && await CorporationAccessAsync(character, office.CorporationId, office.StationId, division,
                    CorporationHangarOperation.Query, token))
                allowed.Add(division);
        }
        if (allowed.Count == 0) return [];
        var contents = await OfficeItemsAsync(office, token);
        var rows = await RowsAsync(contents.Where(item => allowed.Contains(item.Flag))
            .Select(item => item with { LocationId = office.OfficeId }), token);
        if (subscribe)
            foreach (var flag in allowed)
                context.CorporationHangarFlags.TryAdd(flag, 0);
        return rows;
    }

    private Task<List<Item>> OfficeItemsAsync(NpcCorporationOffice office, CancellationToken token) =>
        items.InLocationsAsync([office.StationId, office.ItemId, office.OfficeId], office.CorporationId, token);

    private async ValueTask<NpcCorporationOffice> RequireOfficeDestinationAsync(Context context, ServiceCall call, int? flag)
    {
        if (await CurrentOfficeAsync(context, call.Session, call.Cancellation) is not { } office)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        if (call.Session.CharacterId is not { } character || flag is not { } division
            || !ItemFlags.IsCorporationHangar(division)
            || !await CorporationAccessAsync(character, office.CorporationId, office.StationId, division,
                division == ItemFlags.Deliveries ? CorporationHangarOperation.Deposit : CorporationHangarOperation.Query, call.Cancellation))
            throw OfficeAccessDenied();
        return office;
    }

    private static MachoWrappedException OfficeAccessDenied() => MachoErrors.ThrowUserError("CrpAccessDenied",
        ("reason", Py.Tuple(new PyInt(101), new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles"))));

    // The client passes the office from its item row; existing items can be stored at any of the office roots.
    private static bool MatchesOfficeSource(Item item, NpcCorporationOffice office) =>
        office.Contains(item.LocationId) && item.OwnerId == office.CorporationId && ItemFlags.IsCorporationHangar(item.Flag);

    private ValueTask<bool> CanTakeFromOfficeAsync(long character, Item item, NpcCorporationOffice office, CancellationToken token) =>
        CorporationAccessAsync(character, office.CorporationId, office.StationId, item.Flag, CorporationHangarOperation.Take, token);

    private ValueTask<bool> CanTakeOfficeDivisionAsync(long character, NpcCorporationOffice office, int flag, CancellationToken token) =>
        CorporationAccessAsync(character, office.CorporationId, office.StationId, flag, CorporationHangarOperation.Take, token);

    private async Task<bool> AuthorizeOfficeStackAsync(long character, NpcCorporationOffice office, int flag,
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, CancellationToken token) =>
        LockCorporationHangarTakeAsync is { } authorize &&
        await authorize(connection, transaction, character, office.CorporationId, office.StationId, flag, token);

    private async Task SendStackChangesAsync(ClientSession session, IReadOnlyList<ItemChanged> changes, NpcCorporationOffice? office)
    {
        foreach (var change in changes)
            ShipNotifications.SendItemChange(session, office is null ? change : ProjectOfficeChange(change, office), DogmaRow);
        if (characterSessions is not null && changes.Count > 0)
            await NotifyCorporationHangarObserversAsync(changes.GroupBy(change => change.After.Id)
                .Select(group => group.First() with { After = group.Last().After }).ToArray(), session);
    }

    private static long OfficeLocation(long id, long owner, int flag, NpcCorporationOffice office) =>
        office.Contains(id) && owner == office.CorporationId && ItemFlags.IsCorporationHangar(flag) ? office.OfficeId : id;

    private static ItemChanged ProjectOfficeChange(ItemChanged change, NpcCorporationOffice office) => change with
    {
        After = change.After with { LocationId = OfficeLocation(change.After.LocationId, change.After.OwnerId, change.After.Flag, office) },
        PreviousLocationId = OfficeLocation(change.PreviousLocationId, change.PreviousOwnerId ?? change.After.OwnerId,
            change.PreviousFlag, office),
    };

    public async Task NotifyContractSplitAsync(long characterId, IReadOnlyList<ItemChanged> changes)
    {
        if (characterSessions?.Of(characterId) is not { } session)
        {
            await NotifyCorporationHangarObserversAsync(changes, null);
            return;
        }
        var office = await OfficeAtAsync(session, CancellationToken.None);
        var item = changes[0].After;
        if (item.OwnerId != characterId)
        {
            var station = DockedLocationOf(session);
            var visible = station is { } location && CorporationIdOf(session) == item.OwnerId
                && (item.LocationId == location || office?.Contains(item.LocationId) == true)
                && await CorporationAccessAsync(characterId, item.OwnerId, location, item.Flag,
                    CorporationHangarOperation.Query, CancellationToken.None);
            if (!visible)
            {
                await NotifyCorporationHangarObserversAsync(changes, null);
                return;
            }
        }
        var outcome = new ShipChanged(changes[0].After.Id, 0, [], [], changes);
        await SendDockedMoveAsync(session, characterId, outcome, office);
    }

    private async Task SendDockedMoveAsync(ClientSession session, long character, ShipChanged changed, NpcCorporationOffice? office)
    {
        if (office is null)
        {
            ShipNotifications.Send(session, character, changed, DogmaRow, Py.FileTimeFromUnixMs(nowUnixMs()));
        }
        else
        {
            ShipNotifications.Send(session, character, changed with
            {
                Items = [.. changed.Items.Select(move => move with
                {
                    After = move.After with
                    {
                        LocationId = OfficeLocation(move.After.LocationId, move.After.OwnerId, move.After.Flag, office),
                    },
                    PreviousLocationId = OfficeLocation(move.PreviousLocationId, move.PreviousOwnerId ?? move.After.OwnerId,
                        move.PreviousFlag, office),
                })],
                Stacks = changed.Stacks?.Select(change => ProjectOfficeChange(change, office)).ToArray(),
            }, DogmaRow, Py.FileTimeFromUnixMs(nowUnixMs()));
        }

        if (characterSessions is not null)
        {
            await NotifyCorporationHangarObserversAsync(
                [.. changed.Items.Select(move => new ItemChanged(move.After, move.PreviousLocationId,
                    move.PreviousFlag, move.After.Quantity, move.PreviousOwnerId)), .. (changed.Stacks ?? [])], session);
        }
    }
}
