using System.Runtime.CompilerServices;
using Eve.FactionWarfare;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Universe;

namespace Eve.Host;

/// <summary>Executes the V24 shipcaster travel calls against the published network and persistent starter-use state.</summary>
internal sealed class ShipcasterTravel(
    PgShipcasterStore store,
    SpaceSessions? space,
    SolarSystemCatalog systems,
    Func<long, CancellationToken, ValueTask<long>> warFactionOf,
    Func<long> now)
{
    private const double InteractionRangeMeters = 5_000;
    private const string RegularFailure = "No active shipcaster destination is available.";
    private const string StarterFailure = "No starter shipcaster destination is available.";

    private sealed record AcceptedJump(
        string Method,
        long LauncherId,
        int? DestinationSystemId,
        long? DestinationLandingPadId,
        int SourceSystemId,
        PyValue Result);

    private sealed class SessionJumpState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public AcceptedJump? Accepted { get; set; }
    }

    private readonly ConditionalWeakTable<ClientSession, SessionJumpState> _sessionJumps = new();

    public async ValueTask<bool> CanCharacterJumpAsync(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } characterId || characterId <= 0 ||
            !await store.NetworkPublishedAsync(call.Cancellation).ConfigureAwait(false))
            return false;

        var currentSystem = space?.SolarSystemOf(call.Session) is { } inSpace
            ? inSpace
            : call.Session.GetInt("solarsystemid");
        return currentSystem is > 0 and <= int.MaxValue &&
            await store.HasUnusedStarterAtAsync(characterId, (int)currentSystem.Value, call.Cancellation).ConfigureAwait(false);
    }

    public async ValueTask<PyValue> TravelAsync(ServiceCall call)
    {
        var launcherId = WireRead.PositiveOrNull(call.Arg(0));
        if (launcherId is null)
            throw MachoErrors.Notice(call.Method == "CmdJumpThroughShipcaster" ? RegularFailure : StarterFailure);

        var request = call.Method == "CmdJumpThroughShipcaster"
            ? new AcceptedJump(call.Method, launcherId.Value, PositiveSystem(call.Arg(1)), WireRead.PositiveOrNull(call.Arg(2)), 0, PyNone.Instance)
            : new AcceptedJump(call.Method, launcherId.Value, null, null, 0, PyNone.Instance);
        var state = _sessionJumps.GetValue(call.Session, static _ => new SessionJumpState());
        await state.Gate.WaitAsync(call.Cancellation).ConfigureAwait(false);
        try
        {
            if (state.Accepted is { } accepted)
            {
                if (space?.IsStructureJumpPending(call.Session, accepted.LauncherId) == true)
                {
                    if (accepted.Method == request.Method && accepted.LauncherId == request.LauncherId &&
                        (request.Method == "CmdJumpThroughStarterShipcaster" ||
                            (accepted.DestinationSystemId == request.DestinationSystemId &&
                             accepted.DestinationLandingPadId == request.DestinationLandingPadId)))
                        return accepted.Result;
                    throw MachoErrors.Notice("Another shipcaster jump is still pending.");
                }

                state.Accepted = null;
            }

            return call.Method == "CmdJumpThroughShipcaster"
                ? await RegularJumpAsync(call, request, state).ConfigureAwait(false)
                : await StarterJumpAsync(call, request, state).ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async ValueTask<PyValue> RegularJumpAsync(ServiceCall call, AcceptedJump request, SessionJumpState state)
    {
        if (request.DestinationSystemId is not { } destinationSystemId ||
            request.DestinationLandingPadId is not { } destinationPadId)
            throw MachoErrors.Notice(RegularFailure);
        var pilot = PilotOf(call, RegularFailure);
        var network = await store.TravelNetworkStateAsync(
            request.LauncherId, Py.FileTimeFromUnixMs(now()), call.Cancellation).ConfigureAwait(false);
        var launcher = network?.Launcher;
        if (launcher is null || launcher.IsStarter || launcher.SolarSystemId != pilot.SystemId)
            throw MachoErrors.Notice(RegularFailure);
        await EnsureWithinInteractionRangeAsync(call, launcher.ItemId, RegularFailure).ConfigureAwait(false);

        var target = network?.ActiveTarget;
        if (target is null || target.SolarSystemId != destinationSystemId || target.LandingPadId != destinationPadId)
            throw MachoErrors.Notice(RegularFailure);
        var pad = network?.LandingPad;
        if (pad is null || !pad.IsBuilt || pad.IsDisrupted || pad.LinkTimestamp is null ||
            pad.SolarSystemId != target.SolarSystemId || pad.FactionId != target.FactionId ||
            !FwFactions.IsWarfareFaction(target.FactionId))
            throw MachoErrors.Notice(RegularFailure);

        var warFaction = await warFactionOf(pilot.CharacterId, call.Cancellation).ConfigureAwait(false);
        if (!FwFactions.IsWarfareFaction(warFaction) || warFaction != target.FactionId ||
            (launcher.FactionId != warFaction && !launcher.ExtraLinkedFactionIds.Contains((int)warFaction)))
            throw MachoErrors.Notice(RegularFailure);

        var result = await (space ?? throw MachoErrors.Notice(RegularFailure)).StructureJumpAsync(
            call.Session, launcher.ItemId, target.SolarSystemId, target.LandingPadId, call.BoundObjectId, call.Cancellation,
            shipcaster: true);
        state.Accepted = request with
        {
            DestinationSystemId = target.SolarSystemId,
            DestinationLandingPadId = target.LandingPadId,
            SourceSystemId = pilot.SystemId,
            Result = result,
        };
        return result;
    }

    private async ValueTask<PyValue> StarterJumpAsync(ServiceCall call, AcceptedJump request, SessionJumpState state)
    {
        var pilot = PilotOf(call, StarterFailure);
        var network = await store.TravelNetworkStateAsync(request.LauncherId, nowFileTime: null,
            cancellationToken: call.Cancellation).ConfigureAwait(false);
        var launcher = network?.Launcher;
        if (launcher is not { IsStarter: true, DestinationSolarSystemId: { } destinationSystemId,
                DestinationLandingPadId: { } destinationPadId } || launcher.SolarSystemId != pilot.SystemId)
            throw MachoErrors.Notice(StarterFailure);
        await EnsureWithinInteractionRangeAsync(call, launcher.ItemId, StarterFailure).ConfigureAwait(false);
        var pad = network?.LandingPad;
        if (pad is null || !pad.IsBuilt || pad.IsDisrupted || pad.SolarSystemId != destinationSystemId ||
            systems.Get(destinationSystemId) is null)
            throw MachoErrors.Notice(StarterFailure);

        // movementFunctions.py:609-612 and exit_block.py:13-23. A declined trip must not consume the one-way jump.
        if (space!.DeclineAcademyTravel(call.Session, destinationSystemId))
            return PyNone.Instance;

        var claimId = Guid.NewGuid();
        if (!await store.ClaimStarterJumpAsync(pilot.CharacterId, launcher.ItemId, destinationSystemId,
                destinationPadId, now(), claimId, call.Cancellation).ConfigureAwait(false))
            throw MachoErrors.Notice(StarterFailure);

        try
        {
            var result = await (space ?? throw MachoErrors.Notice(StarterFailure)).StructureJumpAsync(
                call.Session, launcher.ItemId, destinationSystemId, destinationPadId, call.BoundObjectId,
                call.Cancellation, complete: (connection, transaction, token) =>
                    store.CompleteStarterJumpAsync(connection, transaction, pilot.CharacterId, claimId, now(), token),
                shipcaster: true, cancel: token => store.ReleaseStarterJumpAsync(pilot.CharacterId, claimId, token));
            state.Accepted = request with
            {
                DestinationSystemId = destinationSystemId,
                DestinationLandingPadId = destinationPadId,
                SourceSystemId = pilot.SystemId,
                Result = result,
            };
            return result;
        }
        catch
        {
            await store.ReleaseStarterJumpAsync(pilot.CharacterId, claimId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask EnsureWithinInteractionRangeAsync(ServiceCall call, long launcherId, string failure)
    {
        var distance = await (space ?? throw MachoErrors.Notice(failure))
            .SurfaceDistanceToItemAsync(call.Session, launcherId, call.Cancellation).ConfigureAwait(false);
        if (distance is null || !double.IsFinite(distance.Value) || distance.Value > InteractionRangeMeters + 1)
            throw MachoErrors.Notice(failure);
    }

    private (long CharacterId, int SystemId) PilotOf(ServiceCall call, string failure)
    {
        if (space is null || call.Session.CharacterId is not { } characterId || characterId <= 0 ||
            space.ShipIdOf(call.Session) is null || !space.IsInSpace(call.Session) ||
            space.SolarSystemOf(call.Session) is not { } systemId || systems.Get(systemId) is null)
            throw MachoErrors.Notice(failure);
        return (characterId, systemId);
    }

    private static int? PositiveSystem(PyValue value) => value switch
    {
        PyInt integer when integer.Value is > 0 and <= int.MaxValue => (int)integer.Value,
        PyLong integer when integer.Value is > 0 and <= int.MaxValue => (int)integer.Value,
        _ => null,
    };
}
