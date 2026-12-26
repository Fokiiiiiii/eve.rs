namespace Eve.Services.Space;

public enum TournamentRestriction { Move, Warp, Lock, Drone }

public sealed partial class SpaceSessions
{
    public Func<ClientSession, long, CancellationToken, Task<bool>>? IsRefereeTargetAsync { get; set; }

    public async Task<ClientSession?> StaffShipAsync(ClientSession caller, long shipId, CancellationToken token)
    {
        if (SolarSystemOf(caller) is not { } system || !IsInPublicSystem(caller, system) ||
            _pilots.Values.FirstOrDefault(p => p.ShipId == shipId && p.SolarSystemId == system) is not { } target ||
            !IsInPublicSystem(target.Session, system) || !(await GridRecipientsAsync(caller, token))(target.Session))
            return null;
        if (!GameMasterRoles.Has(caller, GameMasterRoles.HealOthers | GameMasterRoles.Admin) &&
            (!GameMasterRoles.Has(caller, GameMasterRoles.Tournament) || IsRefereeTargetAsync is not { } allowed ||
                !await allowed(caller, shipId, token)))
            return null;
        return IsInPublicSystem(target.Session, system) && ShipIdOf(target.Session) == shipId ? target.Session : null;
    }

    // The Host supplies a query of the same durable match and participant rows
    // that own tournament membership and restriction state.
    public Func<long, TournamentRestriction, bool>? TournamentRestricted { get; set; }
}
