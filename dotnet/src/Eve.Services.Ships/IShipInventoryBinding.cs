namespace Eve.Services.Ships;

/// <summary>Identifies a bound inventory for a specific hull, independently of its current location.</summary>
public interface IShipInventoryBinding
{
    bool IsShipInventory(string oid, ClientSession session, long shipId);
}
