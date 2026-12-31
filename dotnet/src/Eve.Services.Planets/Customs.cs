using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Planets;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;
using Eve.Wallet;
using Npgsql;

namespace Eve.Services.Planets;

public sealed partial class PlanetMgrService
{
    private const long CustomsOfficeOwner = 1000125;
    /// <summary>The hangar flag of an office's stacks (the client's flagHangar).</summary>
    private const int HangarFlag = 4;
    private const int RefPlanetaryImportTax = 96;
    private const int RefPlanetaryExportTax = 97;

    public double OfficeCapacity => Customs.OfficeCapacity;

    public Func<NpgsqlConnection, NpgsqlTransaction?, long, CancellationToken, Task<SkyhookCustomsSite?>>?
        ReadActiveSkyhookCustomsAsync { get; set; }

    public async ValueTask<bool> IsOfficeAsync(long officeId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT type_id FROM {inventorySchema}.items WHERE id = $1", connection);
        command.Parameters.AddWithValue(officeId);
        return await command.ExecuteScalarAsync(cancellationToken) switch
        {
            Customs.OfficeTypeId => true,
            Customs.SkyhookTypeId => await ActiveSkyhookAsync(connection, null, officeId, cancellationToken) is not null,
            _ => false,
        };
    }

    private Task<SkyhookCustomsSite?> ActiveSkyhookAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long itemId, CancellationToken token) =>
        ReadActiveSkyhookCustomsAsync?.Invoke(connection, transaction, itemId, token) ?? Task.FromResult<SkyhookCustomsSite?>(null);

    private async Task<(long Planet, bool Skyhook)?> CustomsEndpointAsync(long itemId, CancellationToken token)
    {
        if (await OfficePlanetAsync(itemId, token) is { } planetId)
            return (planetId, false);

        await using var connection = await source.OpenConnectionAsync(token);
        return await ActiveSkyhookAsync(connection, null, itemId, token) is { } site
            ? (site.PlanetId, true) : null;
    }

    private static bool IsCustomsItem(Item item, SkyhookCustomsSite? skyhook) => skyhook is { } site
        ? item.TypeId == Customs.SkyhookTypeId && item.Flag == ItemFlags.InSpace &&
          item.LocationId == site.SolarSystemId && item.OwnerId == site.OwnerId
        : item.TypeId == Customs.OfficeTypeId;

    private Task<CustomsPolicy> TransferPolicyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item office,
        SkyhookCustomsSite? skyhook, CancellationToken token) => skyhook is { Settings: var settings }
        ? Task.FromResult(new CustomsPolicy(office.OwnerId, settings.AllowAlliance, settings.AllowStandings,
            settings.StandingLevel, settings.ReinforceHour, settings.TaxRates))
        : CustomsPolicyAsync(connection, transaction, office.Id, office.OwnerId, token);

    /// <summary>Serializes orbital custody changes with first-time customs office creation at the planet.</summary>
    public async Task LockOrbitalAssignmentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long planetId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, $2))", connection, transaction)
        {
            Parameters = { new() { Value = $"{store.Schema}:orbital" }, new() { Value = planetId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The planet's customs office item, created on first use (its id is the planet's office id).</summary>
    private async Task<Item?> EnsureOfficeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long planetId, long solarSystemId, CancellationToken cancellationToken)
    {
        await LockOrbitalAssignmentAsync(connection, transaction, planetId, cancellationToken);
        if (await ReadOrbitalSiteAsync(connection, transaction, planetId, byPlanet: true, cancellationToken) is { } site)
        {
            if (site.Destroyed) return null;
            var orbital = await items.LockAndGetAsync(connection, transaction, site.ItemId, cancellationToken);
            return orbital is { TypeId: Customs.OfficeTypeId } && orbital.LocationId == solarSystemId ? orbital : null;
        }
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {inventorySchema}.items (id, type_id, owner_id, location_id, flag, quantity, singleton, custom_name, blueprint_copy, blueprint_locked,
                blueprint_runs, material_efficiency, time_efficiency, custom_info)
            OVERRIDING SYSTEM VALUE VALUES ($1, $2, $3, $4, 0, 1, true, NULL, false, false, NULL, 0, 0, NULL)
            ON CONFLICT (id) DO NOTHING
            """, connection, transaction)
        {
            Parameters =
            {
                new() { Value = Customs.OfficeId(planetId) }, new() { Value = Customs.OfficeTypeId },
                new() { Value = CustomsOfficeOwner }, new() { Value = solarSystemId },
            },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using var state = new NpgsqlCommand($"""
            WITH office AS (
                SELECT id, owner_id FROM {inventorySchema}.items WHERE id = $1 AND type_id = $2 FOR NO KEY UPDATE
            ), sync_owner AS (
                INSERT INTO {store.Schema}.customs_offices (office_id, owner_corporation_id)
                SELECT id, owner_id FROM office
                ON CONFLICT (office_id) DO UPDATE SET owner_corporation_id = EXCLUDED.owner_corporation_id
                WHERE customs_offices.owner_corporation_id <> EXCLUDED.owner_corporation_id
            )
            SELECT owner_id FROM office
            """, connection, transaction)
        {
            Parameters = { new() { Value = Customs.OfficeId(planetId) }, new() { Value = Customs.OfficeTypeId } },
        };
        return await state.ExecuteScalarAsync(cancellationToken) is long
            ? await items.LockAndGetAsync(connection, transaction, Customs.OfficeId(planetId), cancellationToken) : null;
    }

    /// <summary>
    /// Puts the customs offices in space: all of them at the host's start (a simulation starts with none), and those of a system when a pilot
    /// enters it (the simulation drops a scene that has no pilot, and its balls with it). An office whose planet is not in the catalog is left
    /// out and reported; the others still go up.
    /// </summary>
    public async Task PlaceOfficesAsync(int? solarSystemId = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var offices = new List<long>();
            await using (var connection = await source.OpenConnectionAsync(cancellationToken))
            await using (var command = new NpgsqlCommand($"SELECT id FROM {inventorySchema}.items WHERE type_id = ANY($1) AND flag = 0 AND ($2::bigint IS NULL OR location_id = $2)", connection)
            {
                Parameters =
                {
                    new() { Value = new[] { Customs.OfficeTypeId, CustomsOfficeGantryTypeId } },
                    new() { Value = (object?)solarSystemId ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint },
                },
            })
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                    offices.Add(reader.GetInt64(0));
            }
            foreach (var officeId in offices)
            {
                try
                {
                    await RestoreCustomsOrbitalAsync(officeId, cancellationToken);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"eve-host: the customs orbital {officeId} was not put in space: {error.Message}");
                }
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"eve-host: the customs offices were not put in space: {error.Message}");
        }
    }

    /// <summary>The character's rate at a customs office or active Skyhook, if access is allowed.</summary>
    public async Task<double?> TaxRateAsync(long officeId, long characterId, CancellationToken cancellationToken)
    {
        if (await CustomsEndpointAsync(officeId, cancellationToken) is not { } endpoint) return null;
        var body = await BodyAsync(endpoint.Planet, cancellationToken);
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var skyhook = endpoint.Skyhook ? await ActiveSkyhookAsync(connection, transaction, officeId, cancellationToken) : null;
        if (endpoint.Skyhook && skyhook?.PlanetId != endpoint.Planet) return null;
        var office = endpoint.Skyhook
            ? await items.LockAndGetAsync(connection, transaction, officeId, cancellationToken)
            : await EnsureOfficeAsync(connection, transaction, endpoint.Planet, body.SolarSystemId, cancellationToken);
        if (office is null || office.Id != officeId || office.LocationId != body.SolarSystemId || !IsCustomsItem(office, skyhook))
            return null;

        var policy = await TransferPolicyAsync(connection, transaction, office, skyhook, cancellationToken);
        var ownerRate = await OwnerTaxRateAsync(connection, transaction, policy, characterId, cancellationToken);
        var npcRate = await NpcTaxRateAsync(connection, transaction, office, characterId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ownerRate is { } rate ? Customs.CombinedRate(npcRate, rate) : null;
    }

    private async Task<double> NpcTaxRateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item office,
        long characterId, CancellationToken token)
    {
        var skill = await skills.LevelAsync(connection, transaction, characterId, Customs.CustomsCodeExpertise, token);
        var security = await PlanetCatalogLoader.SecurityAsync(connection, transaction, office.LocationId, token);
        return office.OwnerId == CustomsOfficeOwner
            ? Customs.Rate(security, skill)
            : security >= Customs.HighSecurity ? Math.Max(0, Customs.NpcRateHighSecurity - 0.01 * Math.Clamp(skill, 0, 5)) : 0;
    }

    /// <summary>ImportExportWithPlanet: see <see cref="Eve.Services.Inventory.ICustomsOffices"/>.</summary>
    public async ValueTask ImportExportAsync(ClientSession session, long officeId, long launchpadId, IReadOnlyDictionary<long, long> imports,
        IReadOnlyDictionary<int, long> exports, double taxRate, CancellationToken cancellationToken)
    {
        try
        {
            await ImportExportCoreAsync(session, officeId, launchpadId, imports, exports, taxRate, cancellationToken);
        }
        catch (PlanetRefusal refusal)
        {
            throw PlanetMgrService.UserErrorOf(refusal);
        }
    }

    private async Task ImportExportCoreAsync(ClientSession session, long officeId, long launchpadId, IReadOnlyDictionary<long, long> imports,
    IReadOnlyDictionary<int, long> exports, double taxRate, CancellationToken cancellationToken)
{
    var owner = session.CharacterId ?? throw MachoErrors.ThrowUserError("CustomsOfficeAccessDenied");
    var endpoint = await CustomsEndpointAsync(officeId, cancellationToken) ?? throw MachoErrors.ThrowUserError("CustomsOfficeNotFound");
    var planetId = endpoint.Planet;
    var nowUnixMs = nowMs();
    var now = Py.FileTimeFromUnixMs(nowUnixMs);
    var body = await BodyAsync(planetId, cancellationToken);
    await using var connection = await source.OpenConnectionAsync(cancellationToken);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
    var skyhook = endpoint.Skyhook ? await ActiveSkyhookAsync(connection, transaction, officeId, cancellationToken) : null;
    var office = await items.LockAndGetAsync(connection, transaction, officeId, cancellationToken)
        ?? throw MachoErrors.ThrowUserError("CustomsOfficeNotFound");
    if (endpoint.Skyhook && skyhook?.PlanetId != planetId || !IsCustomsItem(office, skyhook) || office.LocationId != body.SolarSystemId)
        throw MachoErrors.ThrowUserError("CustomsOfficeNotFound");
    var doc = await store.LockAsync(connection, transaction, owner, planetId, cancellationToken)
        ?? throw MachoErrors.ThrowUserError("CannotManagePlanetWithoutCommandCenter");
    var colony = doc.ToColony(catalog, field);
    colony.RunTo(now);

    var policy = await TransferPolicyAsync(connection, transaction, office, skyhook, cancellationToken);
    var ownerRate = await OwnerTaxRateAsync(connection, transaction, policy, owner, cancellationToken);
    if (ownerRate is null)
        throw MachoErrors.ThrowUserError("PortStandingCheckFail", ("corpName", Py.Tuple(new PyInt(1), new PyLong(office.OwnerId))));
    var npcRate = await NpcTaxRateAsync(connection, transaction, office, owner, cancellationToken);
    var rate = Customs.CombinedRate(npcRate, ownerRate.Value);
    if (Math.Abs(rate - taxRate) > 1e-9) throw MachoErrors.ThrowUserError("TaxChanged");

    var pad = colony.Pins.GetValueOrDefault(launchpadId) ?? throw MachoErrors.ThrowUserError("CannotImportEndpointNotFound");
    foreach (var (type, quantity) in exports)
        colony.ExportFromLaunchpad(launchpadId, type, quantity);

    var imported = new Dictionary<int, long>();
    var changes = new List<ItemChanged>();
    foreach (var (itemId, quantity) in imports)
    {
        var item = await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken)
            ?? throw MachoErrors.ThrowUserError("CannotImportEndpointNotFound");
        if (item.LocationId != officeId || item.OwnerId != owner || item.Flag != HangarFlag)
            throw MachoErrors.ThrowUserError("CannotImportEndpointNotFound");
        if (quantity < 1 || quantity > item.Quantity)
            throw MachoErrors.ThrowUserError("RouteFailedValidationExpeditedSourceLacksCommodityQty",
                ("typeName", Py.Tuple(new PyInt(4), new PyInt(item.TypeId))), ("qty", new PyLong(quantity)));
        colony.ImportToLaunchpad(launchpadId, item.TypeId, quantity);
        imported[item.TypeId] = imported.GetValueOrDefault(item.TypeId) + quantity;
        var remaining = item.Quantity - quantity;
        if (remaining == 0) await items.DeleteAsync(connection, transaction, item.Id, cancellationToken);
        else await items.SetQuantityAsync(connection, transaction, item.Id, remaining, cancellationToken);
        var after = remaining == 0
            ? item with { LocationId = CharacterShips.JunkLocation }
            : item with { Quantity = remaining };
        changes.Add(new ItemChanged(after, officeId, item.Flag, item.Quantity));
    }
    foreach (var (type, quantity) in exports)
    {
        var change = await AddToOfficeAsync(connection, transaction, officeId, owner, type, quantity, cancellationToken);
        changes.Add(change with { PreviousLocationId = launchpadId });
    }
    if (exports.Count > 0)
        await EnsureOfficeHoldsAsync(connection, transaction, officeId, owner, exports, cancellationToken);

    colony.RouteLaunchpadImports(launchpadId, imported);
    var (importTax, exportTax, ownerImportTax, ownerExportTax) = Customs.RoundTaxes(
        Customs.Taxes(catalog, pad.TypeId, imported, exports, rate),
        Customs.Taxes(catalog, pad.TypeId, imported, exports, ownerRate.Value));
    var payerBalance = await ChargeCustomsAsync(connection, transaction, owner, office.OwnerId, planetId,
        importTax, exportTax, ownerImportTax, ownerExportTax, nowUnixMs, cancellationToken);
    var officeAfterImport = await CreditOfficeOwnerAsync(connection, transaction, office.OwnerId, owner, planetId,
        ownerImportTax, RefPlanetaryImportTax, nowUnixMs, cancellationToken);
    var officeAfterExport = await CreditOfficeOwnerAsync(connection, transaction, office.OwnerId, owner, planetId,
        ownerExportTax, RefPlanetaryExportTax, nowUnixMs, cancellationToken);
    await store.SaveAsync(connection, transaction, owner, planetId, ColonyDocument.From(colony), now, cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    await connection.CloseAsync();
    if (payerBalance is { } committedPayerBalance)
        wallets.AnnounceCommitted(new(owner, 1000, committedPayerBalance));
    if ((officeAfterExport ?? officeAfterImport) is { } officeBalance)
        wallets.AnnounceCommitted(new(office.OwnerId, 1000, officeBalance));
    await notify(owner, new PyInt(planetId));
    session.SendNotification("OnRefreshPins", "clientID", new PyList([InventoryWire.Id(launchpadId)]));
    await NotifyCustomsItemsAsync(session, changes, planetaryTransfer: true);
}

    public async ValueTask<long> MoveToOfficeAsync(ClientSession session, long officeId, long itemId, long quantity, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } owner || session.GetInt("shipid") is not { } shipId) return 0;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var skyhook = Customs.PlanetOf(officeId) is null
            ? await ActiveSkyhookAsync(connection, transaction, officeId, cancellationToken) : null;
        if (await items.LockAndGetAsync(connection, transaction, officeId, cancellationToken) is not { } office ||
            !IsCustomsItem(office, skyhook))
            return 0;
        var item = await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        // only out of a hold: a fitted module or a rig leaves the ship by being unfitted
        if (item is null || item.OwnerId != owner || item.LocationId != shipId || !CharacterShips.IsShipHoldFlag(item.Flag) || quantity <= 0 || quantity > item.Quantity)
            return 0;

        ItemChanged landed;
        List<ItemChanged> changes = [];
        if (quantity == item.Quantity)
        {
            await items.MoveAsync(connection, transaction, itemId, officeId, HangarFlag, cancellationToken);
            landed = new ItemChanged(item with { LocationId = officeId, Flag = HangarFlag }, shipId, item.Flag, item.Quantity);
        }
        else
        {
            var remaining = item.Quantity - quantity;
            await items.SetQuantityAsync(connection, transaction, itemId, remaining, cancellationToken);
            changes.Add(new ItemChanged(item with { Quantity = remaining }, shipId, item.Flag, item.Quantity));
            landed = await AddToOfficeAsync(connection, transaction, officeId, owner, item.TypeId, quantity, cancellationToken);
        }
        changes.Add(landed);
        await transaction.CommitAsync(cancellationToken);
        await NotifyCustomsItemsAsync(session, changes, planetaryTransfer: false);
        return landed.After.Id;
    }

    /// <summary>Refuses an export that leaves more in the pilot's office than fits, as the client does (importExportUI.CheckAvailableSpaceInCustoms).</summary>
    private async Task EnsureOfficeHoldsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long officeId, long owner,
        IReadOnlyDictionary<int, long> exports, CancellationToken cancellationToken)
    {
        if (dogma is null) return;
        var contents = (await items.InContainerAsync(connection, transaction, officeId, cancellationToken))
            .Where(item => item.OwnerId == owner && item.Flag == HangarFlag).ToArray();
        await dogma.EnsureTypesAsync(contents.Select(item => item.TypeId).Concat(exports.Keys).Distinct(), cancellationToken);
        var volume = dogma.AttributeId("volume");
        double VolumeOf(Item item) => dogma.Type(item.TypeId) is { } type
            ? ItemVolumes.Of(item, type.GroupId, volume is { } attribute ? type.Attributes.GetValueOrDefault(attribute) : 0, type.PackagedVolume)
            : 0;
        var exported = exports.Sum(export => VolumeOf(new Item(0, export.Key, owner, officeId, HangarFlag, export.Value, false, null)));
        var available = OfficeCapacity - (contents.Sum(VolumeOf) - exported);
        if (exported - available > 1e-5)
            throw MachoErrors.ThrowUserError("NotEnoughSpace", ("volume", new PyReal(exported)), ("available", new PyReal(available)));
    }

    private async Task<ItemChanged> AddToOfficeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long officeId, long owner, int typeId, long quantity, CancellationToken cancellationToken)
    {
        await using var find = new NpgsqlCommand($"""
            SELECT id, quantity FROM {inventorySchema}.items
            WHERE location_id = $1 AND owner_id = $2 AND type_id = $3 AND flag = $4 AND NOT singleton ORDER BY id LIMIT 1 FOR UPDATE
            """, connection, transaction)
        {
            Parameters = { new() { Value = officeId }, new() { Value = owner }, new() { Value = typeId }, new() { Value = HangarFlag } },
        };
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            var have = reader.GetInt64(1);
            await reader.CloseAsync();
            await items.SetQuantityAsync(connection, transaction, id, have + quantity, cancellationToken);
            return new ItemChanged(new Item(id, typeId, owner, officeId, HangarFlag, have + quantity, false, null),
                officeId, HangarFlag, have);
        }
        await reader.CloseAsync();
        var created = await items.CreateAsync(connection, transaction, new NewItem(typeId, owner, officeId, HangarFlag, quantity), cancellationToken);
        return new ItemChanged(new Item(created, typeId, owner, officeId, HangarFlag, quantity, false, null), 0, HangarFlag, 0);
    }

    private async Task NotifyCustomsItemsAsync(ClientSession session, IReadOnlyList<ItemChanged> changes, bool planetaryTransfer)
    {
        if (dogma is not null && changes.Count > 0)
            await dogma.EnsureTypesAsync(changes.Select(change => change.After.TypeId));

        ItemRow Row(Item item)
        {
            var type = dogma?.Type(item.TypeId);
            return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag,
                item.Singleton ? -1 : item.Quantity, type?.GroupId ?? 0, type?.CategoryId ?? 0);
        }

        foreach (var change in changes)
        {
            if (planetaryTransfer)
                ShipNotifications.SendItemsChanged(session, change, Row, idType: "charid");
            else
                ShipNotifications.SendItemChange(session, change, Row);
        }
    }

    private async Task<decimal?> ChargeCustomsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long owner, long officeOwnerId,
        long planetId, decimal import, decimal export, decimal ownerImport, decimal ownerExport, long nowUnixMs, CancellationToken cancellationToken)
    {
        decimal paid = 0;
        decimal? balance = null;
        try
        {
            await ChargeAsync(ownerImport, officeOwnerId, RefPlanetaryImportTax, "Planetary import tax", "office");
            await ChargeAsync(import - ownerImport, CustomsOfficeOwner, RefPlanetaryImportTax, "Planetary import tax", "concord");
            await ChargeAsync(ownerExport, officeOwnerId, RefPlanetaryExportTax, "Planetary export tax", "office");
            await ChargeAsync(export - ownerExport, CustomsOfficeOwner, RefPlanetaryExportTax, "Planetary export tax", "concord");
        }
        catch (InsufficientFundsException error)
        {
            throw NotEnoughPlanetaryFunds(import + export, (error.AvailableBalance ?? 0m) + paid);
        }
        return balance;

        async Task ChargeAsync(decimal fee, long payee, int reference, string description, string component)
        {
            if (fee <= 0) return;
            balance = await wallets.AdjustAsync(connection, transaction, owner, -fee, payee, reference, description, nowUnixMs,
                $"pi-customs:{owner}:{reference}:{component}:{nowUnixMs}:{Guid.NewGuid():N}", cancellationToken, planetId);
            paid += fee;
        }
    }
}
