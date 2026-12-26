namespace Eve.Services.Ships;

/// <summary>Identifies inventory bindings that can follow a pilot through a location change.</summary>
public interface IShipInventoryBinding
{
    bool IsShipInventory(string oid, ClientSession session, long shipId);
    bool IsSolarSystemInventory(string oid, ClientSession session, long solarSystemId);
}
