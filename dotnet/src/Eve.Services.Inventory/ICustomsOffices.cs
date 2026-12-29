using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Inventory;

public interface IOrbitalConstruction
{
    Task<Item?> OpenMaterialBayAsync(ClientSession session, long gantryId, CancellationToken token);

    Task<IReadOnlyList<long>> LoadMaterialsAsync(ClientSession session, long gantryId, long ship,
        IReadOnlyList<long> materialIds, long? quantity, CancellationToken token);
}

/// <summary>
/// The planetary customs offices: the inventory broker opens an office as an inventory (the client's <c>invCache</c> binds it) and hands
/// its import and export to the planets (<c>ImportExportWithPlanet</c>, the client's importExportUI.py:549).
/// </summary>
public interface ICustomsOffices
{
    /// <summary>Whether the id is a customs office of the server (its item exists).</summary>
    ValueTask<bool> IsOfficeAsync(long officeId, CancellationToken cancellationToken);

    /// <summary>The room of an office's hangar in m3 (the type's capacity: SDE types.capacity of the office type).</summary>
    double OfficeCapacity { get; }

    /// <summary>
    /// The import (office item id to quantity: the pilot's stacks in the office hangar) and the export (type to quantity: the launchpad's
    /// contents), with the rate the client saw; a rate that changed refuses with <c>TaxChanged</c> (importExportUI.py:551).
    /// </summary>
    ValueTask ImportExportAsync(ClientSession session, long officeId, long launchpadId, IReadOnlyDictionary<long, long> imports,
        IReadOnlyDictionary<int, long> exports, double taxRate, CancellationToken cancellationToken);

    /// <summary>
    /// The pilot's stack goes from its ship's hold into the office hangar (the client's importExportUI.MoveFromInventory); the stack keeps
    /// </summary>
    ValueTask<long> MoveToOfficeAsync(ClientSession session, long officeId, long itemId, long quantity, CancellationToken cancellationToken);
}
