using Eve.Dogma;

namespace Eve.Services.Space;

// eve_public.academy.ships.api.DeclinedReason. The client displays the dialog or starts conversation 4273.
public enum AcademyDecline { Travel = 1, Undock = 2, Warp = 3, Eject = 4, Drone = 5 }

internal static class AcademySpace
{
    public const int Exordium = 10001004;

    public static bool Contains(int systemId, int? regionId) =>
        systemId > 0 && (regionId == Exordium || systemId is >= 32000000 and <= 32999999);

    public static bool Blocks(DogmaStatic statics, int shipTypeId, AcademyDecline reason,
        int systemId = 0, int? regionId = null, int droneTypeId = 0)
    {
        var academyShip = statics.IsAcademyType(shipTypeId) && statics.Type(shipTypeId)?.CategoryId == 6;
        return reason switch
        {
            AcademyDecline.Drone => !academyShip && statics.IsAcademyType(droneTypeId) && statics.Type(droneTypeId)?.CategoryId == 18,
            AcademyDecline.Eject => academyShip,
            _ => academyShip && !Contains(systemId, regionId),
        };
    }
}

public sealed partial class SpaceSessions
{
    public Action<long, AcademyDecline>? AcademyDeclined { get; set; }

    // Both starter shipcasters and stargates bypass the normal exit prompt for academy pilots.
    public bool DeclineAcademyTravel(ClientSession session, int destinationSystem) =>
        _pilots.TryGetValue((ulong)session.SessionId, out var pilot) &&
        pilot.CharacterId == session.CharacterId && pilot.ShipId == session.GetInt("shipid") &&
        DeclineAcademyAction(pilot.CharacterId, pilot.TypeId, AcademyDecline.Travel, destinationSystem);

    internal bool DeclineAcademyAction(long characterId, int shipTypeId, AcademyDecline reason,
        int systemId = 0, int droneTypeId = 0)
    {
        if (!AcademySpace.Blocks(_statics, shipTypeId, reason, systemId, RegionOfSystem(systemId), droneTypeId))
            return false;
        AcademyDeclined?.Invoke(characterId, reason);
        return true;
    }
}
