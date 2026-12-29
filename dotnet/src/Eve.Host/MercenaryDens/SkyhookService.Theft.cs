using System.Collections.Concurrent;
using Eve.Services;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Space;

namespace Eve.Host.MercenaryDens;

public sealed record SkyhookSilo(long ItemId, long StartMs, bool Opened = false, double Shield = 1)
{
    public const int TypeId = 81933;
    public long EndMs => StartMs + 3_600_000;
    public bool Open(long now) => StartMs <= now && now < EndMs;

    internal static SkyhookSilo Schedule(long id, long now, int hour)
    {
        var random = Random.Shared;
        var day = DateTimeOffset.FromUnixTimeMilliseconds(now).AddDays(3 + random.NextDouble()).Date;
        var offset = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(Math.Tau * random.NextDouble());
        var start = new DateTimeOffset(day, TimeSpan.Zero).AddHours(hour + 3 * offset).ToUnixTimeMilliseconds();
        return new(id, Math.Max(start, now + 86_400_000));
    }
}

public sealed partial class SkyhookService
{
    // The session owns the link. A restart disconnects the pilot and leaves all uncommitted stock in the silo.
    private sealed record Link(ClientSession Session, long Character, long Ship, long Started, long Due, long Window, Func<bool> Present)
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool Completed { get; set; }
        public int NextAlert { get; set; }
    }

    private readonly ConcurrentDictionary<long, long> _parents = new();
    private readonly ConcurrentDictionary<long, Link> _links = new();

    private async Task<int> HourAsync(long id, CancellationToken token) =>
        _sources.ReinforceHour is { } read ? await read(id, token) : _sources.ExitHour;

    private async Task UpdateWindowAsync(Skyhook hook, CancellationToken token)
    {
        if (!hook.Online || ReagentOf(hook) is null)
            return;
        var now = _world.Now;
        var id = hook.ItemId;
        var previous = hook.Silo;
        SkyhookSilo next;
        if (previous is null || now >= previous.EndMs)
        {
            var item = previous?.ItemId ?? await _world.Ships.AllocateSiloIdAsync(token);
            next = SkyhookSilo.Schedule(item, now, hook.Settings?.ReinforceHour ?? await HourAsync(id, token));
        }
        else if (previous.Opened != (hook.Producing && previous.Open(now)))
            next = previous with { Opened = !previous.Opened, Shield = 1 };
        else
            next = previous;

        if (next != previous)
        {
            if (await _store.ChangeAsync(id, current => current.Silo == previous && current.Producing == hook.Producing
                ? current with { Silo = next } : current, cancellationToken: token) is not { } rows)
                return;
            hook = rows.After;
            _parents[next.ItemId] = id;
            if (previous is null)
                await PlaceSiloAsync(hook, token);
            else
                _world.Sim.SetStructureState(new SimSetStructureState(hook.SolarSystemId, next.ItemId, SiloStatus(hook)));
            if (previous is { Opened: true })
                _sources.WindowChanged?.Invoke(hook, "Ended");
            if (previous?.StartMs != next.StartMs)
                _sources.WindowChanged?.Invoke(hook, "Scheduled");
            if (next.Opened)
            {
                _sources.WindowChanged?.Invoke(hook, "Started");
                await NotifyAsync(hook, 6031, $"theft:{id}:{next.StartMs}", []);
            }
            else if (_links.TryGetValue(id, out var interrupted) && !interrupted.Completed)
                BreakLink(id, interrupted);
        }

        if (_sources.Timers is { } timers)
        {
            var key = $"skyhook.window:{id}";
            if (previous == next && timers.IsSet(key))
                return;
            var due = now < next.StartMs ? next.StartMs : next.EndMs;
            timers.Set(key, TimeSpan.FromMilliseconds(due - now), async () =>
            {
                if (Get(id) is { } current)
                    await UpdateWindowAsync(current, CancellationToken.None);
            });
        }
    }

    private static SimStructureStatus SiloStatus(Skyhook hook) =>
        OrbitalWorld.Status(hook.Silo is { Opened: true } && hook.Producing ? OrbitalState.ShieldVulnerable : OrbitalState.Offline, 0, 0);

    private async Task<double[]> SiloPositionAsync(Skyhook hook)
    {
        var radius = await _world.AttributeAsync(SkyhookSilo.TypeId, 162);
        return [hook.Position[0] + hook.Radius + radius, hook.Position[1], hook.Position[2]];
    }

    private async Task PlaceSiloAsync(Skyhook hook, CancellationToken token, bool requirePlacement = false)
    {
        if (!_world.Space.HasPilotsIn(hook.SolarSystemId) || hook.Silo is not { } silo)
            return;
        await _world.PlaceAsync(silo.ItemId, hook.SolarSystemId, SkyhookSilo.TypeId, await SiloPositionAsync(hook),
            hook.CorporationId, hook.CorporationId, hook.AllianceId, hook.ItemId, SiloStatus(hook), token, requirePlacement);
        if (Get(hook.ItemId)?.Silo is not { } current)
        {
            _world.Sim.RemoveStructure(silo.ItemId);
            return;
        }
        if (current.Shield < 1)
            _world.Sim.SetSlimField(silo.ItemId, "shieldCharge", new SimSlimReal(current.Shield));
        TellLink(silo.ItemId, _links.GetValueOrDefault(hook.ItemId));
    }

    private async Task SiloHitAsync(long id, SimStructureDamaged hit)
    {
        var fraction = hit.Depleted == 1 ? 0 : hit.Attack?.Shield;
        if (fraction is not (>= 0 and <= 1))
            return;
        if (Get(id)?.Silo is not { } target || target.ItemId != hit.StructureId)
            return;
        if (hit.Depleted == 1)
            await StructureDamagePersistence.RetryBoundaryAsync(hit.StructureId, PersistAsync, _world.Log);
        else
            await PersistAsync();

        async Task PersistAsync() =>
            await _store.ChangeAsync(id, hook => hook.Producing && hook.Silo is { Opened: true } silo
                && silo.ItemId == target.ItemId && silo.StartMs == target.StartMs
                && silo.Open(_world.Now) && fraction < silo.Shield
                ? hook with { Silo = silo with { Shield = fraction.Value } } : hook);
    }

    private void TellLink(long silo, Link? link)
    {
        _world.Sim.SetSlimField(silo, "component_linkWithShip", new SimSlimTuple([
            link is null ? new SimSlimNone() : new SimSlimInt(OrbitalWorld.FileTime(link.Started)),
            new SimSlimInt(link is null ? 1 : link.Completed ? 3 : 2),
            link is null ? new SimSlimNone() : new SimSlimInt(OrbitalWorld.FileTime(link.Due)),
            link is null ? new SimSlimNone() : new SimSlimInt(link.Ship)]));
    }

    private bool CanRaid(Skyhook hook, long now) => hook.Producing && hook.Silo is { Opened: true, Shield: <= 0.1 } silo
        && silo.Open(now) && ReagentSnapshot(hook, now).ReagentStock is { Unsecured: > 0 };

    internal async Task<bool> TryLinkAsync(ClientSession session, long siloId, CancellationToken token)
    {
        if (!_parents.TryGetValue(siloId, out var id) || Get(id) is not { } hook)
            return false;
        var (character, ship, system) = _world.Pilot(session);
        var space = _world.Space;
        if (hook.SolarSystemId != system || space.TrackShipLink(session, ship, system) is not { } present || !present()
            || space.ShipTypeIdOf(session) is not { } type || _sources.HasOmega is not { } omega || !omega(session)
            || _sources.LinkableHull is not { } eligible || !await eligible(type, token))
            throw OrbitalWorld.Refuse("This ship cannot link to the silo.");
        await UpdateWindowAsync(hook, token);
        if (await space.SurfaceDistanceToItemAsync(session, siloId, token) is not <= 30_000)
            throw MachoErrors.ThrowUserError("GenericTooFarAway");
        var friendly = await MayExtractAsync(character, hook, token);
        var now = _world.Now;
        if (Get(id) is not { Silo: { } silo } current || !CanRaid(current, now) || !present())
            throw OrbitalWorld.Refuse("The silo is not vulnerable, has no surplus, or still has more than 10% shield.");
        var link = new Link(session, character, ship, now, now + (friendly ? 300_000 : 600_000), silo.StartMs, () => present() && omega(session));
        lock (_links)
        {
            if (_links.Values.Any(active => active.Ship == ship) || !_links.TryAdd(id, link))
                throw OrbitalWorld.Refuse("The ship or silo already has a link.");
            TellLink(siloId, link);
        }
        try
        {
            await AlertAsync(current, link);
        }
        finally
        {
            ScheduleCheck(id, link);
        }
        return true;
    }

    private async Task AlertAsync(Skyhook hook, Link link)
    {
        if (_sources.NearbyCharacters is not { } nearby)
            return;
        var friendly = link.Due - link.Started == 300_000;
        var wave = link.NextAlert;
        var elapsed = _world.Now - link.Started;
        if (wave > 2 || friendly && wave > 0 || wave == 1 && elapsed < 120_000 || wave == 2 && elapsed < 300_000)
            return;
        var recipients = nearby(hook.SolarSystemId, friendly ? 2 : wave, null).Where(id => id != link.Character);
        await _sources.NotifyAsync(link.Character, 6030, recipients, $"skyhook-link:{hook.ItemId}:{link.Ship}:{link.Started}:{wave}", new()
        {
            ["planetID"] = hook.PlanetId,
            ["characterID"] = link.Character,
            ["linkTime"] = OrbitalWorld.FileTime(link.Started),
            ["reminderNumber"] = wave,
            ["remainingMinutes"] = (link.Due - _world.Now + 59_999) / 60_000,
        }, CancellationToken.None);
        link.NextAlert++;
    }

    private void BreakLink(long id, Link link)
    {
        lock (_links)
        {
            if (_links.TryRemove(new KeyValuePair<long, Link>(id, link)) && Get(id)?.Silo is { } silo)
                TellLink(silo.ItemId, null);
        }
    }

    private void ScheduleCheck(long id, Link link)
    {
        var remaining = link.Due + (link.Completed ? 10_000 : 0) - _world.Now;
        _sources.Timers?.Set($"skyhook.link:{id}", TimeSpan.FromMilliseconds(Math.Clamp(remaining, 1, 1000)),
            () => CheckLinkAsync(id, link, CancellationToken.None));
    }

    private async Task CheckLinkAsync(long id, Link link, CancellationToken token)
    {
        await link.Gate.WaitAsync(token);
        try
        {
            if (!ReferenceEquals(_links.GetValueOrDefault(id), link))
                return;
            if (link.Completed)
            {
                if (_world.Now >= link.Due + 10_000)
                    BreakLink(id, link);
                return;
            }
            if (Get(id) is not { Silo: { } silo } hook || silo.StartMs != link.Window || !CanRaid(hook, _world.Now)
                || !link.Present() || await _world.Space.SurfaceDistanceToItemAsync(link.Session, silo.ItemId, token) is not <= 30_000)
            {
                BreakLink(id, link);
                return;
            }
            if (_world.Now >= link.Due)
                await CompleteLinkAsync(hook, link, token);
            else
                await AlertAsync(hook, link);
        }
        finally
        {
            if (ReferenceEquals(_links.GetValueOrDefault(id), link))
                ScheduleCheck(id, link);
            link.Gate.Release();
        }
    }

    private async Task CompleteLinkAsync(Skyhook hook, Link link, CancellationToken token)
    {
        var id = hook.ItemId;
        var can = await _world.TypeAsync(CharacterShips.CargoContainerTypeId, token);
        var position = await SiloPositionAsync(hook);
        position[0] += 100;
        var pose = new SpaceItem(0, hook.SolarSystemId, position, [1, 0, 0], can.Attributes.GetValueOrDefault(162, 14),
            can.GroupId, 0, 0, 0, 0, 0, _world.Now + (long)SpaceContainers.CanLifetime.TotalMilliseconds);
        var hour = await HourAsync(id, token);
        long quantity = 0, container = 0;
        var result = await _store.ChangeAsync(id, row =>
        {
            var now = _world.Now;
            if (row.Silo is not { } silo || silo.StartMs != link.Window || !CanRaid(row, now) || !link.Present())
                return row;
            var settled = ReagentSnapshot(row, now);
            var stock = settled.ReagentStock!;
            quantity = stock.Unsecured;
            return settled with
            {
                Silo = SkyhookSilo.Schedule(silo.ItemId, now, hour),
                ReagentStock = stock with { Unsecured = 0 },
            };
        }, async (connection, transaction, after) =>
        {
            if (quantity <= 0 || ReagentOf(after) is not { } definition)
                return false;
            container = await _world.Ships.CreateReagentCanAsync(connection, transaction, link.Character, pose, definition.TypeId, quantity, token);
            return link.Present() && ReferenceEquals(_links.GetValueOrDefault(id), link) && hook.Silo!.Open(_world.Now);
        }, token);
        if (result is not { } committed)
        {
            BreakLink(id, link);
            return;
        }
        link.Completed = true;
        var next = committed.After;
        var placement = new SimPlaceWreck(SimSceneKey.SolarSystem(hook.SolarSystemId), container, can.GroupId,
            new SimWreckKind(can.TypeId, "Orbital Skyhook Reagents", can.GraphicId), pose.Position, pose.Direction, pose.Radius, 0, SimCredit.Nobody, false);
        if (_world.Space.PlacePersistedWreckAsync is { } place)
            await place(placement, CancellationToken.None);
        else
            _world.Sim.PlaceWreck(placement);
        TellLink(next.Silo!.ItemId, link);
        _world.Sim.SetStructureState(new SimSetStructureState(next.SolarSystemId, next.Silo.ItemId, SiloStatus(next)));
        TellReagents(next);
        _sources.WindowChanged?.Invoke(next, "Ended");
        _sources.WindowChanged?.Invoke(next, "Scheduled");
        _sources.Timers?.Cancel($"skyhook.window:{id}");
        await UpdateWindowAsync(next, token);
    }
}
