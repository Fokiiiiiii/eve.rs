using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

public sealed record AirNpeCharacterState(string EntryMode, int StoredState, long? BirthStationId = null, int? BirthSystemId = null)
{
    public int EffectiveState(string mode) =>
        mode == "tutorial" && EntryMode == "tutorial" ? StoredState : 2;
}

public interface IAirGraphRuntime
{
    Task<int> EnterAsync(ClientSession session, long character, AirNpeCharacterState entry, CancellationToken cancellation);
    ValueTask<PyValue> ProcessAsync(ServiceCall call);
    void Detach(ClientSession session);
    Task<int?> SkipAsync(ClientSession session, long character, CancellationToken cancellation);
}

public sealed class AirNpeService(
    Func<string> newCharacterExperienceMode,
    Func<long, CancellationToken, Task<AirNpeCharacterState?>> readCharacterState,
    Func<long, bool, CancellationToken, Task<int?>> markTutorialSkipped,
    Func<long, CancellationToken, Task<int>>? readCheckpoint = null,
    IAirGraphRuntime? runtime = null) : IService
{
    public IAirGraphRuntime? Runtime => runtime;

    public NodeGraphService? Graphs
    {
        get;
        set
        {
            field = value;
            if (value is not null) value.Runtime = runtime;
        }
    }

    public string Name => "air_npe";

    public bool HasMethod(string method) => method is
        "is_air_npe_enabled" or
        "get_air_npe_state" or
        "get_air_npe_checkpoint_for_player" or
        "skip_air_npe";

    public ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        if (!HasMethod(call.Method)) return ValueTask.FromResult<PyValue>(PyNone.Instance);
        call.Cancellation.ThrowIfCancellationRequested();
        if (call.Args.Count != 0 || call.Kwargs is not PyNone)
            throw MachoErrors.ThrowUserError("AIR_NPE_ARGUMENTS_INVALID");
        return call.Method switch
        {
            "is_air_npe_enabled" => ValueTask.FromResult<PyValue>(IsEnabled ? PyBool.True : PyBool.False),
            "get_air_npe_state" => GetStateAsync(call),
            "get_air_npe_checkpoint_for_player" => GetCheckpointAsync(call),
            "skip_air_npe" => SkipAsync(call),
            _ => ValueTask.FromResult<PyValue>(PyNone.Instance),
        };
    }

    private bool IsEnabled => newCharacterExperienceMode() is "tutorial" or "cinematic";

    private async ValueTask<PyValue> GetCheckpointAsync(ServiceCall call)
    {
        // The client maps an unset checkpoint to the entry scene.
        var character = CharacterId(call);
        var checkpoint = character > 0 && newCharacterExperienceMode() == "tutorial"
            ? await CheckpointAsync(character, call.Cancellation)
            : 0;
        return new PyInt(checkpoint);
    }

    private Task<int> CheckpointAsync(long character, CancellationToken cancellation) =>
        readCheckpoint?.Invoke(character, cancellation) ?? Task.FromResult(0);

    private async ValueTask<PyValue> GetStateAsync(ServiceCall call)
    {
        var characterId = CharacterId(call);
        var characterState = characterId > 0
            ? await readCharacterState(characterId, call.Cancellation)
            : null;
        var mode = newCharacterExperienceMode();
        var state = characterState?.EffectiveState(mode) ?? 2;
        if (characterState is not null && Graphs is { } graphs &&
            call.Session.CharacterId == characterId && !call.Session.IsClosed)
        {
            if (state == 1 && runtime is not null)
                return new PyInt(await runtime.EnterAsync(call.Session, characterId, characterState, call.Cancellation));
            if (state == 1 && !graphs.CanStartAir(await CheckpointAsync(characterId, call.Cancellation)))
            {
                // No authored server graph can take ownership of the pilot. Keep the normal starter
                // ship and station, and use the same committed exit as an explicit skip.
                var changed = await TrySkipAsync(call, characterId, mode);
                if (changed is { } skipped) return new PyInt(skipped);
                // A concurrent skip may already have committed. Never return the stale active state.
                return new PyInt((await readCharacterState(characterId, call.Cancellation))?.EffectiveState(mode) ?? 2);
            }
            if (state == 1)
                graphs.StartAir(call.Session, characterId, characterState);
            else
                graphs.StopAir(call.Session);
        }
        return new PyInt(state);
    }

    private async ValueTask<PyValue> SkipAsync(ServiceCall call)
    {
        await TrySkipAsync(call, CharacterId(call), newCharacterExperienceMode());
        return PyNone.Instance;
    }

    private async Task<int?> TrySkipAsync(ServiceCall call, long characterId, string mode)
    {
        if (characterId <= 0 || mode is not ("tutorial" or "cinematic") ||
            call.Session.CharacterId != characterId || call.Session.IsClosed)
            return null;
        var changed = runtime is not null && mode == "tutorial"
            ? await runtime.SkipAsync(call.Session, characterId, call.Cancellation)
            : await markTutorialSkipped(characterId, mode == "tutorial", call.Cancellation);
        if (call.Session.CharacterId == characterId && !call.Session.IsClosed)
        {
            Graphs?.StopAir(call.Session);
            if (changed is not null)
            {
                call.Session.SendNotification("OnTutorialSkipped", "clientID");
                AirNpeNotifications.NotifyStateChanged(call.Session, characterId, changed);
            }
        }
        return changed;
    }

    private static long CharacterId(ServiceCall call)
    {
        var characterId = call.Session.CharacterId.GetValueOrDefault();
        return characterId > 0 ? characterId : Positive(call.Session.Get("charid"));
    }

    private static long Positive(PyValue? value) => value switch
    {
        PyInt integer when integer.Value > 0 => integer.Value,
        PyLong integer when integer.Value > 0 => integer.Value,
        _ => 0,
    };
}
