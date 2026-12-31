using System.Net;
using IR = Eve.Services.Core.IndustryRules;
using Validation = Eve.Services.Core.IndustryJobValidationCode;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

public sealed partial class PersistenceIndustryJobOperations : Eve.Services.Core.IIndustryJobOperations
{
    public sealed record IndustryFacility(
        long FacilityId, long SolarSystemId, long OwnerId, decimal TaxRate, double TimeMultiplier, bool IsOnline,
        double? ResearchTimeMultiplier = null, IReadOnlySet<int>? StationServices = null, IReadOnlySet<int>? Activities = null,
        IReadOnlyList<IndustryBonus>? Bonuses = null, IReadOnlyDictionary<int, decimal>? ServiceTaxRates = null,
        long StarbaseTowerId = 0, int StarbaseAssemblyTypeId = 0)
    {
        /// <summary>The facility's rig and role bonuses (null for none): the client's facility modifiers.</summary>
        public IReadOnlyList<IndustryBonus> ModifierBonuses => Bonuses ?? [];

        /// <summary>The time factor of the science activities (research, copying, invention); the job factor otherwise.</summary>
        public double ResearchFactor => ResearchTimeMultiplier ?? TimeMultiplier;
    }

    private sealed record Material(int TypeId, long Quantity);

    private sealed record Product(int TypeId, long Quantity, double Probability);

    private sealed record SkillRequirement(int TypeId, int Level);

    private sealed record ActivityRecipe(
        int TimeSeconds,
        IReadOnlyList<Material> Materials,
        IReadOnlyList<Product> Products,
        IReadOnlyList<SkillRequirement> Skills,
        int MaxProductionLimit,
        JsonElement Blueprint);

    private sealed record PreparedInstall(
        ActivityRecipe Recipe,
        IReadOnlyDictionary<int, long> Materials,
        IReadOnlyList<Product> Products,
        IndustryFacility Facility,
        long CostIsk,
        int TimeInSeconds,
        JsonObject Snapshot,
        string Fingerprint);

    private sealed record WalletNotice(long OwnerId, int AccountKey, decimal Balance);

    public ValueTask<JsonObject?> ReadJobsAsync(CancellationToken cancellationToken) =>
        ReadJobsAsync(null, cancellationToken);

    public ValueTask<JsonObject?> ReadJobsAsync(IndustryJobQuery query, CancellationToken cancellationToken) =>
        ReadJobsAsync((IndustryJobQuery?)query, cancellationToken);

    private async ValueTask<JsonObject?> ReadJobsAsync(IndustryJobQuery? query, CancellationToken cancellationToken)
    {
        var filter = query?.Kind switch
        {
            IndustryJobReadKind.ById => "WHERE job_id = $1",
            IndustryJobReadKind.ByOwner => "WHERE owner_id = $1",
            IndustryJobReadKind.ByInstaller => "WHERE installer_id = $1",
            null => "",
            _ => throw new ArgumentOutOfRangeException(nameof(query)),
        };
        if (query is { IncludeCompleted: false })
            filter += $" AND status < {IndustryJobQuery.CompletedStatus}";
        var jobs = new JsonObject();
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new Npgsql.NpgsqlCommand($"""
            SELECT job_id, activity_id, blueprint_item_id, blueprint_type_id, blueprint_copy,
                   blueprint_location_id, blueprint_location_flag_id, facility_id, owner_id, status,
                   installer_id, completed_character_id, solar_system_id, station_id,
                   start_date_filetime, end_date_filetime, pause_date_filetime, runs, licensed_runs,
                   successful_runs, cost_isk, time_in_seconds, probability, product_type_id,
                   optional_type_id, optional_type_id2, output_location_id, output_flag_id,
                   payment_owner_id, payment_account_key, activity_snapshot, output_item_ids
              FROM {_schema}.jobs
              {filter}
             ORDER BY job_id
            """, connection);
        if (query is { } scoped)
            command.Parameters.AddWithValue(scoped.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            jobs[Key(reader.GetInt64(0))] = ReadWireJob(reader);
        return new JsonObject { ["jobs"] = jobs };
    }

    public async ValueTask<long> InstallJobAsync(
        Eve.Services.Core.IndustryJobInstallRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Context.OperationId))
            throw InvalidJob();
        request = request with { Job = await WithDecryptorAsync(request.Job, cancellationToken) };
        var fingerprint = Fingerprint(request.Job);
        try
        {
            return await InstallOnceAsync(request, fingerprint, cancellationToken);
        }
        catch (Npgsql.PostgresException error) when (error.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation)
        {
            var replay = await FindInstallReplayAsync(request.Context.OperationId, cancellationToken);
            if (replay is null)
                throw;
            if (!StringComparer.Ordinal.Equals(replay.Value.Fingerprint, fingerprint))
                throw InvalidJob();
            return replay.Value.JobId;
        }
    }

    /// <summary>
    /// The client chooses a decryptor in the materials dictionary, not as an optional type: an invention takes the first
    /// listed item that is a decryptor (it carries a decryptor attribute) and is not a material of the activity.
    /// </summary>
    private async Task<Eve.Services.Core.IndustryJobInstallSubmission> WithDecryptorAsync(
        Eve.Services.Core.IndustryJobInstallSubmission job,
        CancellationToken cancellationToken)
    {
        if (job.ActivityId != InventionActivity || job.OptionalTypeId is not null || job.Quote?.Materials is not { Count: > 0 } listed)
            return job;
        var recipe = await ReadRecipeAsync(job.BlueprintTypeId, job.ActivityId, cancellationToken);
        foreach (var typeId in listed.Keys)
        {
            if (recipe.Materials.Any(material => material.TypeId == typeId))
                continue;
            if (await ReadTypeAttributeAsync(typeId, 1112, cancellationToken) is not null ||
                await ReadTypeAttributeAsync(typeId, 1113, cancellationToken) is not null ||
                await ReadTypeAttributeAsync(typeId, 1114, cancellationToken) is not null ||
                await ReadTypeAttributeAsync(typeId, 1124, cancellationToken) is not null)
                return job with { OptionalTypeId = typeId };
        }
        return job;
    }

    private static Eve.Services.Core.IndustryJobLocation? ResolveRequestedIndustryLocation(
        IReadOnlyList<Eve.Services.Core.IndustryJobLocation> authorizedLocations,
        Eve.Services.Core.IndustryJobLocation requested)
    {
        var matching = authorizedLocations.FirstOrDefault(location =>
            location.CanView &&
            location.LocationId == requested.LocationId &&
            location.FlagId == requested.FlagId &&
            (requested.OwnerId <= 0 || location.OwnerId == requested.OwnerId) &&
            (requested.InventoryLocationId <= 0 ||
                location.EffectiveInventoryLocationId == requested.InventoryLocationId) &&
            (requested.InventoryFlagId < 0 ||
                location.EffectiveInventoryFlagId == requested.InventoryFlagId));
        return matching is null
            ? null
            : authorizedLocations.FirstOrDefault(location =>
                location.CanView && location.LocationId == matching.LocationId &&
                location.FlagId == matching.FlagId && location.OwnerId == matching.OwnerId &&
                location.EffectiveInventoryFlagId == matching.EffectiveInventoryFlagId) ?? matching;
    }

    private async ValueTask<long> InstallOnceAsync(
        Eve.Services.Core.IndustryJobInstallRequest request,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        var job = request.Job;
        var actor = request.Context.Actor;
        var facility = await _resolveFacility(
            job.FacilityId, job.StationId, job.SolarSystemId, actor.CharacterId, cancellationToken);
        if (facility is null)
            throw new IndustryJobUserErrorException(Validation.MissingFacility);
        if (facility.FacilityId != job.FacilityId || facility.SolarSystemId != job.SolarSystemId || facility.OwnerId <= 0 ||
            !double.IsFinite(facility.TimeMultiplier) || facility.TimeMultiplier <= 0 ||
            !double.IsFinite(facility.ResearchFactor) || facility.ResearchFactor <= 0)
            throw new IndustryJobUserErrorException(Validation.InvalidFacility);
        if (!facility.IsOnline)
            throw new IndustryJobUserErrorException(Validation.FacilityOffline);

        var recipe = await ReadRecipeAsync(job.BlueprintTypeId, job.ActivityId, cancellationToken);
        var relic = job.ActivityId == InventionActivity &&
            (await ReadProductContextAsync(job.BlueprintTypeId, cancellationToken)).CategoryId == IR.AncientRelicCategoryId;
        if (facility.StationServices is { } services && !StationRunsActivity(services, job.ActivityId) ||
            facility.Activities is { } supported && !supported.Contains(job.ActivityId))
            throw new IndustryJobUserErrorException(Validation.FacilityActivity, new PyInt(job.ActivityId));
        await ValidateStarbaseAssemblyRestrictionAsync(job, facility, cancellationToken);
        var products = SelectProducts(job, recipe);
        if (job.ActivityId == InventionActivity && products.Count != 1)
            throw new IndustryJobUserErrorException(Validation.InvalidProduct);
        var costIndex = await ReadCostIndexAsync(job.SolarSystemId, job.ActivityId, cancellationToken);
        var safeSecurity = await IsSafeSecurityAsync(job.SolarSystemId, cancellationToken);
        // The facility's rig and role bonuses: the product's category and group decide the manufacturing and reaction targets.
        var (productCategory, productGroup) = job.ActivityId is ManufacturingActivity or ReactionActivity && products.Count > 0
            ? await ReadProductContextAsync(products[0].TypeId, cancellationToken)
            : ((int?)null, (int?)null);
        var taxRate = facility.TaxRate;
        int? structureServiceId = null;
        if (facility.ServiceTaxRates is { } serviceTaxRates)
        {
            var serviceId = StructureServiceForActivity(job.ActivityId, productGroup);
            if (serviceId <= 0 || !serviceTaxRates.TryGetValue(serviceId, out taxRate))
                throw new IndustryJobUserErrorException(Validation.FacilityDenied);
            structureServiceId = serviceId;
        }
        var bonuses = facility.ModifierBonuses;
        var materialBonuses = IndustryBonuses.Amounts(bonuses, IndustryBonusKind.Material, job.ActivityId, productCategory, productGroup).ToArray();
        var timeBonuses = IndustryBonuses.Amounts(bonuses, IndustryBonusKind.Time, job.ActivityId, productCategory, productGroup);
        var costBonuses = IndustryBonuses.Amounts(bonuses, IndustryBonusKind.Cost, job.ActivityId, productCategory, productGroup);

        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var replay = await ReadInstallReplayAsync(connection, transaction, request.Context.OperationId, cancellationToken);
        if (replay is not null)
        {
            if (!StringComparer.Ordinal.Equals(replay.Value.Fingerprint, fingerprint))
                throw InvalidJob();
            await ValidateActorAsync(actor, replay.Value.OwnerId, job.Wallet, job.StationId, job.ActivityId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return replay.Value.JobId;
        }

        if (structureServiceId is { } requiredService && _structureStore is { } structures &&
            !await structures.LockOnlineServiceAsync(connection, transaction, job.FacilityId, requiredService, cancellationToken))
            throw new IndustryJobUserErrorException(Validation.FacilityOffline);

        var blueprint = await _items.LockAndGetAsync(connection, transaction, job.BlueprintId, cancellationToken);
        // The blueprint's own location and copy flag are authoritative; a client value of zero means the client did not send it.
        if (blueprint is null)
            throw new IndustryJobUserErrorException(Validation.MissingBlueprint);
        if (job.OwnerId != 0 && blueprint.OwnerId != job.OwnerId)
            throw new IndustryJobUserErrorException(Validation.InvalidOwner);
        if (blueprint.TypeId != job.BlueprintTypeId)
            throw new IndustryJobUserErrorException(Validation.InvalidProduct);
        if (_resolveIndustryLocations is null &&
            (job.BlueprintLocationId > 0 && blueprint.LocationId != job.BlueprintLocationId ||
             job.BlueprintLocationFlagId > 0 && blueprint.Flag != job.BlueprintLocationFlagId))
            throw new IndustryJobUserErrorException(Validation.InvalidBlueprintLocation, new PyInt(blueprint.LocationId));
        if (relic ? blueprint.Singleton || blueprint.BlueprintCopy :
            !blueprint.Singleton && (blueprint.BlueprintCopy || blueprint.Quantity <= 0))
            throw new IndustryJobUserErrorException(Validation.IncompatibleActivity);
        var corporate = blueprint.OwnerId != actor.CharacterId;
        job = job with
        {
            OwnerId = blueprint.OwnerId,
            OutputLocation = job.OutputLocation with
            {
                LocationId = job.OutputLocation.LocationId > 0 ? job.OutputLocation.LocationId :
                    corporate ? job.FacilityId : job.InputLocation.LocationId,
                FlagId = job.OutputLocation.FlagId >= 0 ? job.OutputLocation.FlagId :
                    corporate ? IR.CorporationDeliveriesFlag : job.InputLocation.FlagId,
            },
        };
        await ValidateActorAsync(actor, job.OwnerId, job.Wallet, job.StationId, job.ActivityId, cancellationToken);
        if (blueprint.BlueprintLocked)
            throw new IndustryJobUserErrorException(Validation.BlueprintInstalled);
        if (job.Runs <= 0 || job.Runs > IR.MaxRunsOf(job.ActivityId))
            throw new IndustryJobUserErrorException(Validation.InvalidRuns, new PyInt(blueprint.BlueprintRuns ?? -1));
        if (relic && blueprint.Quantity < job.Runs)
            throw new IndustryJobUserErrorException(Validation.InvalidRuns, new PyInt(blueprint.Quantity));
        if (blueprint.BlueprintCopy &&
            (blueprint.BlueprintRuns is not { } remainingRuns || remainingRuns < job.Runs))
            throw new IndustryJobUserErrorException(Validation.InvalidRuns, new PyInt(blueprint.BlueprintRuns ?? 0));
        // The client's activity compatibility: invention needs a copy; copying, research and reactions need an original.
        if (job.ActivityId == InventionActivity && !relic && !blueprint.BlueprintCopy)
            throw new IndustryJobUserErrorException(Validation.IncompatibleActivity);
        if (job.ActivityId is CopyingActivity or TimeResearchActivity or MaterialResearchActivity or ReactionActivity &&
            blueprint.BlueprintCopy)
            throw new IndustryJobUserErrorException(Validation.IncompatibleActivity);
        if (job.ActivityId == CopyingActivity && (job.LicensedRuns <= 0 || job.LicensedRuns > recipe.MaxProductionLimit))
            throw new IndustryJobUserErrorException(Validation.InvalidLicensedRuns, new PyInt(job.LicensedRuns));
        if (job.ActivityId is TimeResearchActivity or MaterialResearchActivity)
        {
            var materialResearch = job.ActivityId == MaterialResearchActivity;
            var current = materialResearch ? blueprint.MaterialEfficiency : blueprint.TimeEfficiency;
            var maximum = materialResearch ? IR.MaxMaterialEfficiency : IR.MaxTimeEfficiency;
            var step = materialResearch ? 1 : IR.StepTimeEfficiency;
            var left = IR.ResearchRunsLeft(current, maximum, step);
            if (job.Runs > left)
                throw new IndustryJobUserErrorException(Validation.ResearchLimit, new PyInt(current / step), new PyInt(maximum / step));
        }
        var requiredMaterials = RequiredMaterials(job, blueprint, recipe, materialBonuses);
        long[] inputInventoryLocationIds = [job.InputLocation.EffectiveInventoryLocationId];
        if (_resolveIndustryLocations is not null)
        {
            var locations = await _resolveIndustryLocations(
                job.FacilityId, job.OwnerId, actor.CharacterId, cancellationToken);
            var blueprintLocation = locations.FirstOrDefault(location =>
                location.OwnerId == blueprint.OwnerId && location.CanView &&
                location.EffectiveInventoryLocationId == blueprint.LocationId &&
                location.EffectiveInventoryFlagId == blueprint.Flag);
            if (blueprintLocation is null)
                throw new IndustryJobUserErrorException(Validation.BlueprintWrongFacility);
            if (job.BlueprintLocationId > 0 && job.BlueprintLocationId != blueprintLocation.LocationId ||
                job.BlueprintLocationFlagId > 0 && job.BlueprintLocationFlagId != blueprintLocation.FlagId)
                throw new IndustryJobUserErrorException(Validation.InvalidBlueprintLocation, new PyInt(blueprint.LocationId));

            var inputLocation = ResolveRequestedIndustryLocation(locations, job.InputLocation);
            var outputLocation = ResolveRequestedIndustryLocation(locations, job.OutputLocation);
            if (inputLocation is null || inputLocation.FlagId == IR.CorporationDeliveriesFlag)
                throw new IndustryJobUserErrorException(Validation.InvalidInputLocation);
            if (requiredMaterials.Count > 0 && !inputLocation.CanTake)
                throw new IndustryJobUserErrorException(Validation.InputAccess);
            if (outputLocation is null)
                throw new IndustryJobUserErrorException(Validation.InvalidOutputLocation);

            inputInventoryLocationIds = locations
                .Where(location => location.CanView && location.LocationId == inputLocation.LocationId &&
                    location.FlagId == inputLocation.FlagId && location.OwnerId == inputLocation.OwnerId &&
                    location.EffectiveInventoryFlagId == inputLocation.EffectiveInventoryFlagId)
                .Select(location => location.EffectiveInventoryLocationId)
                .Distinct()
                .OrderBy(locationId => locationId)
                .ToArray();

            // Capability and storage fields from the request are untrusted. Continue with the provider's canonical locations.
            job = job with
            {
                BlueprintLocationId = blueprintLocation.LocationId,
                BlueprintLocationFlagId = blueprintLocation.FlagId,
                InputLocation = inputLocation,
                OutputLocation = outputLocation,
            };
        }
        else
        {
            // Direct persistence tests without Host's facility-location provider retain station/corporation guards.
            if (job.OwnerId != actor.CharacterId &&
                (job.OutputLocation.LocationId != job.FacilityId || !IR.IsCorporationOutputFlag(job.OutputLocation.FlagId)))
                throw new IndustryJobUserErrorException(Validation.InvalidOutputLocation);
            if (job.OwnerId == actor.CharacterId && _stations.Get(job.FacilityId) is not null)
            {
                if (!IR.IsPersonalStationLocation(job.FacilityId, blueprint.LocationId, blueprint.Flag))
                    throw new IndustryJobUserErrorException(
                        blueprint.LocationId != job.FacilityId
                            ? Validation.BlueprintWrongFacility
                            : Validation.InvalidBlueprintLocation,
                        new PyInt(blueprint.LocationId));
                if (!IR.IsPersonalStationLocation(job.FacilityId, job.OutputLocation.LocationId, job.OutputLocation.FlagId))
                    throw new IndustryJobUserErrorException(Validation.InvalidOutputLocation);
                if (requiredMaterials.Count > 0 &&
                    !IR.IsPersonalStationLocation(job.FacilityId, job.InputLocation.LocationId, job.InputLocation.FlagId))
                    throw new IndustryJobUserErrorException(Validation.InvalidInputLocation);
            }
        }

        var trained = await _skills.ForCharacterAsync(connection, transaction, actor.CharacterId, cancellationToken);
        var effective = _expertSystems is { } expertSystems
            ? ExpertSystemRules.Effective(trained,
                await expertSystems.GrantsAsync(connection, transaction, actor.CharacterId, cancellationToken))
            : trained;
        var skillLevels = effective.ToDictionary(skill => skill.TypeId, skill => skill.Level);
        foreach (var requirement in recipe.Skills)
        {
            var level = skillLevels.GetValueOrDefault(requirement.TypeId);
            if (level < requirement.Level)
                throw new IndustryJobUserErrorException(Validation.MissingSkill,
                    new PyInt(requirement.TypeId), new PyInt(requirement.Level), new PyInt(level));
        }
        // The facility's jumps from the installer against the distance skill of the activity (the client's FACILITY_DISTANCE).
        var installerSystemId = await _installerSystem(actor.CharacterId, cancellationToken) ??
            throw new IndustryJobUserErrorException(Validation.FacilityDistance);
        var jumps = await JumpsAsync(installerSystemId, job.SolarSystemId, cancellationToken);
        var distanceLevel = skillLevels.GetValueOrDefault(DistanceSkill(job.ActivityId));
        var maxDistance = IR.MaxDistanceJumps(distanceLevel);
        if (jumps is null || jumps > maxDistance)
            throw new IndustryJobUserErrorException(Validation.FacilityDistance,
                jumps is { } distance ? new PyInt(distance) : PyNone.Instance, new PyInt(maxDistance));
        await CheckSlotsAsync(connection, transaction, actor.CharacterId, job.ActivityId, skillLevels, cancellationToken);

        var duration = await TimeInSecondsAsync(
            actor.CharacterId, skillLevels, job, recipe, facility, blueprint, timeBonuses, cancellationToken);
        var baseCost = await ReadBaseCostAsync(job, blueprint, products, recipe, cancellationToken);
        // The blueprint's own job cost multiplier (dogma 1954) applies to every activity (the client's BLUEPRINT_MODIFIERS).
        var blueprintCostMultiplier = await ReadTypeAttributeAsync(job.BlueprintTypeId, JobCostMultiplierAttribute, cancellationToken) ?? 1d;
        var parts = IR.CostParts(
            baseCost, (double)costIndex, (double)taxRate, safeSecurity, job.ActivityId,
            alphaClone: job.IsAlphaClone, modifiersBeforeIndex: [blueprintCostMultiplier, .. costBonuses]);
        job.Quote?.Validate(parts, duration, requiredMaterials);
        var cost = IR.Total(parts);

        var probability = 1d;
        JsonObject? invention = null;
        if (job.ActivityId == InventionActivity)
        {
            var decryptor = await ReadDecryptorAsync(job.OptionalTypeId, job.OptionalTypeId2, cancellationToken);
            var lowerSkills = await LowerInventionSkillsAsync(cancellationToken);
            probability = IR.InventionProbability(
                recipe.Products.Select(product => product.Probability).ToArray(),
                IR.InventionSkillBonus(recipe.Skills.Select(skill => (skillLevels.GetValueOrDefault(skill.TypeId), lowerSkills.Contains(skill.TypeId)))),
                decryptor.ProbabilityMultiplier);
            invention = new JsonObject
            {
                ["runs"] = (int)Math.Round(products[0].Quantity + decryptor.Runs, MidpointRounding.AwayFromZero),
                ["me"] = IR.InventionMaterialEfficiency + (int)Math.Truncate(decryptor.MaterialEfficiency),
                ["te"] = IR.InventionTimeEfficiency + (int)Math.Truncate(decryptor.TimeEfficiency),
            };
        }

        var inventoryChanges = await ConsumeMaterialsAsync(
            connection, transaction, job, blueprint.Id, requiredMaterials, inputInventoryLocationIds, cancellationToken);
        var reservedQuantity = relic ? job.Runs : 1;
        var assembleOriginal = !relic && !blueprint.Singleton;
        var blueprintBefore = blueprint;
        if ((relic || assembleOriginal) && blueprint.Quantity > reservedQuantity)
        {
            blueprint = await _items.MoveStackAsync(connection, transaction, blueprintBefore, reservedQuantity,
                blueprintBefore.OwnerId, blueprintBefore.LocationId, blueprintBefore.Flag, cancellationToken);
            inventoryChanges.Add(InventoryChangeOf(
                blueprintBefore with { Quantity = blueprintBefore.Quantity - reservedQuantity }, blueprintBefore));
        }
        if (assembleOriginal)
        {
            await _items.MakeSingletonAsync(connection, transaction, blueprint.Id, cancellationToken);
            blueprint = blueprint with { Singleton = true };
        }
        if (blueprint.Id != blueprintBefore.Id)
            inventoryChanges.Add(InventoryChangeOf(blueprint, null));
        else if (assembleOriginal)
            inventoryChanges.Add(InventoryChangeOf(blueprint, blueprintBefore));
        await _items.SetJobBlueprintLockedAsync(
            connection, transaction, job.OwnerId, blueprint.Id, blueprint.TypeId,
            blueprint.LocationId, blueprint.Flag, blueprint.BlueprintCopy, true, cancellationToken, relicStack: relic);

        var now = _nowUnixMs();
        var startFileTime = FileTime(now);
        var endFileTime = FileTime(checked(now + (long)duration * 1000));
        var snapshot = ActivitySnapshot(job, blueprint, recipe, requiredMaterials, products, cost, duration,
            facility with { TaxRate = taxRate }, invention);
        if (relic)
            snapshot["blueprintRelic"] = true;
        var snapshotJson = snapshot.ToJsonString();

        var insert = new Npgsql.NpgsqlCommand($"""
            INSERT INTO {_schema}.jobs (
                install_operation_id, install_request_fingerprint, activity_id, blueprint_item_id,
                blueprint_type_id, blueprint_copy, blueprint_location_id, blueprint_location_flag_id,
                facility_id, owner_id, installer_id, completed_character_id, solar_system_id, station_id,
                input_location_id, input_flag_id, output_location_id, output_flag_id, status,
                start_date_filetime, end_date_filetime, runs, licensed_runs, successful_runs, cost_isk,
                time_in_seconds, probability, product_type_id, optional_type_id, optional_type_id2,
                payment_owner_id, payment_account_key, activity_snapshot, structure_service_id
            )
            VALUES (
                $1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,0,$12,$13,$14,$15,$16,$17,1,
                $18,$19,$20,$21,0,$22,$23,$24,$25,$26,$27,$28,$29,$30::jsonb,$31
            )
            RETURNING job_id
            """, connection, transaction);
        Add(insert,
            request.Context.OperationId, fingerprint, job.ActivityId, blueprint.Id, blueprint.TypeId,
            blueprint.BlueprintCopy, job.BlueprintLocationId, job.BlueprintLocationFlagId, job.FacilityId, job.OwnerId,
            actor.CharacterId, job.SolarSystemId, job.StationId,
            job.InputLocation.LocationId, job.InputLocation.FlagId,
            job.OutputLocation.LocationId, job.OutputLocation.FlagId,
            startFileTime, endFileTime, job.Runs, job.LicensedRuns, cost, duration,
            probability,
            (object?)job.ProductTypeId ?? DBNull.Value,
            (object?)job.OptionalTypeId ?? DBNull.Value,
            (object?)job.OptionalTypeId2 ?? DBNull.Value,
            job.Wallet.OwnerId, job.Wallet.AccountKey, snapshotJson, (object?)structureServiceId ?? DBNull.Value);
        var jobId = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;

        Eve.Wallet.WalletSettlement? settlement = null;
        Eve.Wallet.WalletSettlement? facilityTaxSettlement = null;
        if (structureServiceId is not null && facility.OwnerId > 0 && parts.Tax > 0)
        {
            await _wallets.EnsureAsync(connection, transaction, facility.OwnerId, cancellationToken);
            await _wallets.LockBalancesAsync(connection, transaction,
                new[] { new Eve.Wallet.WalletAccount(job.Wallet.OwnerId, job.Wallet.AccountKey), new Eve.Wallet.WalletAccount(facility.OwnerId) }
                    .Distinct().OrderBy(account => account.OwnerId).ThenBy(account => account.AccountKey), cancellationToken);
        }
        if (cost > 0)
        {
            try
            {
                settlement = await _wallets.AdjustAsync(
                    connection, transaction,
                    new Eve.Wallet.WalletAccount(job.Wallet.OwnerId, job.Wallet.AccountKey),
                    -cost, actor.CharacterId, WalletReferenceTypeForActivity(job.ActivityId),
                    "Industry job installation", now, request.Context.OperationId,
                    "industry-job-install", cancellationToken,
                    jobId);
            }
            catch (InsufficientFundsException error)
            {
                throw new IndustryJobUserErrorException(Validation.AccountFunds,
                    error.AvailableBalance is { } balance ? new PyReal((double)balance) : PyNone.Instance, new PyInt(cost));
            }
        }

        if (structureServiceId is not null && facility.OwnerId > 0 && parts.Tax > 0)
        {
            facilityTaxSettlement = await _wallets.AdjustAsync(connection, transaction,
                new Eve.Wallet.WalletAccount(facility.OwnerId), parts.Tax, job.Wallet.OwnerId,
                WalletReferenceTypeForActivity(job.ActivityId), "Industry facility tax", now,
                request.Context.OperationId + ":facility-tax", "industry-facility-tax", cancellationToken, jobId);
        }

        await _readyJobs.ScheduleAsync(connection, transaction, jobId, endFileTime, cancellationToken);
        await PublishChangedAsync(connection, transaction, jobId, job.OwnerId, blueprint.Id,
            actor.CharacterId, 1, 0, request.Context.OperationId, cancellationToken,
            facilityId: job.FacilityId, blueprintsChanged: true, inventoryChanges: inventoryChanges.ToArray(), installedActivityId: job.ActivityId,
            manufacturedTypeId: job.ActivityId == ManufacturingActivity ? products.FirstOrDefault()?.TypeId : null,
            manufacturedQuantity: job.ActivityId == ManufacturingActivity && products.Count > 0 ? checked(products[0].Quantity * job.Runs) : 0);
        await transaction.CommitAsync(cancellationToken);
        _wallets.AnnounceSettlements(settlement, facilityTaxSettlement);
        return jobId;
    }

    private async Task ValidateStarbaseAssemblyRestrictionAsync(
        Eve.Services.Core.IndustryJobInstallSubmission job,
        IndustryFacility facility,
        CancellationToken cancellationToken)
    {
        if (facility.StarbaseAssemblyTypeId <= 0)
            return;
        if (!StarbaseAssemblyProfiles.TryGet(facility.StarbaseAssemblyTypeId, out var profile))
            throw new IndustryJobUserErrorException(Validation.FacilityType);
        if (!profile.Activities.TryGetValue(job.ActivityId, out var activity))
            throw new IndustryJobUserErrorException(Validation.FacilityActivity);
        if (activity.Categories.Count == 0 && activity.Groups.Count == 0)
            return;

        // The array filters the product of the source blueprint. Copying and invention jobs still use
        // that original product even though their selected job output may itself be a blueprint copy.
        var rows = await _sde.ReadAsync("blueprints", [job.BlueprintTypeId], cancellationToken);
        var productTypeId = 0;
        if (rows.Count > 0 && rows[0].Doc.TryGetProperty("activities", out var activities))
        {
            foreach (var sourceActivity in new[] { Eve.Services.Core.IndustryRules.Manufacturing, Eve.Services.Core.IndustryRules.Reaction })
            {
                if (!activities.TryGetProperty(Eve.Services.Core.IndustryRules.ActivityKey(sourceActivity), out var source) ||
                    !source.TryGetProperty("products", out var products) || products.ValueKind != System.Text.Json.JsonValueKind.Array)
                    continue;
                foreach (var product in products.EnumerateArray())
                    if (product.TryGetProperty("typeID", out var type) && type.ValueKind == System.Text.Json.JsonValueKind.Number)
                    {
                        productTypeId = type.GetInt32();
                        break;
                    }
                if (productTypeId > 0)
                    break;
            }
        }
        if (productTypeId <= 0)
            throw new IndustryJobUserErrorException(Validation.InvalidProduct);
        var (categoryId, groupId) = await ReadProductContextAsync(productTypeId, cancellationToken);
        if ((categoryId is null || !activity.Categories.Contains(categoryId.Value)) &&
            (groupId is null || !activity.Groups.Contains(groupId.Value)))
            throw new IndustryJobUserErrorException(Validation.FacilityType);
    }

    /// <summary>
    /// The client's job base cost (Activity.job_cost): the estimated item value of the materials per run, scaled
    /// by the activity (copying and research by 2 percent of the blueprint's value, invention by the product's).
    /// </summary>
    private async Task<double> ReadBaseCostAsync(
        Eve.Services.Core.IndustryJobInstallSubmission job,
        Eve.Inventory.Item blueprint,
        IReadOnlyList<Product> products,
        ActivityRecipe recipe,
        CancellationToken cancellationToken)
    {
        Task<double> Value(int typeId, int activityId, JsonElement? loadedBlueprint) =>
            ReadEstimatedValueAsync(typeId, activityId, loadedBlueprint,
                (ids, token) => _sde.ReadAsync("blueprints", ids, token), _adjustedPrices.GetAsync, cancellationToken);
        switch (job.ActivityId)
        {
            case ManufacturingActivity:
                return await Value(job.BlueprintTypeId, ManufacturingActivity, recipe.Blueprint) * job.Runs;
            case TimeResearchActivity:
            case MaterialResearchActivity:
                var level = job.ActivityId == MaterialResearchActivity
                    ? blueprint.MaterialEfficiency
                    : blueprint.TimeEfficiency / IR.StepTimeEfficiency;
                return IR.ResearchJobCost(await Value(job.BlueprintTypeId, ManufacturingActivity, recipe.Blueprint),
                    recipe.TimeSeconds, level, job.Runs);
            case CopyingActivity:
                return await Value(job.BlueprintTypeId, ManufacturingActivity, recipe.Blueprint) * IR.CostPercentage * job.LicensedRuns * job.Runs;
            case InventionActivity:
                return await Value(products[0].TypeId, ManufacturingActivity, null) * IR.CostPercentage * job.Runs;
            case ReactionActivity:
                return await Value(job.BlueprintTypeId, ReactionActivity, recipe.Blueprint) * job.Runs;
            default:
                throw new Eve.Services.Core.IndustryJobUserErrorException(
                    Eve.Services.Core.IndustryJobValidationCode.InvalidActivity);
        }
    }

    /// <summary>The category and group of a product type from the SDE (types, then groups); a missing row leaves its part null.</summary>
    private async Task<(int? CategoryId, int? GroupId)> ReadProductContextAsync(int typeId, CancellationToken cancellationToken)
    {
        var types = await _sde.ReadAsync("types", [(long)typeId], cancellationToken);
        if (types.Count == 0 || !types[0].Doc.TryGetProperty("groupID", out var group) ||
            group.ValueKind != System.Text.Json.JsonValueKind.Number)
            return (null, null);
        var groupId = group.GetInt32();
        var groups = await _sde.ReadAsync("groups", [(long)groupId], cancellationToken);
        if (groups.Count == 0 || !groups[0].Doc.TryGetProperty("categoryID", out var category) ||
            category.ValueKind != System.Text.Json.JsonValueKind.Number)
            return (null, groupId);
        return (category.GetInt32(), groupId);
    }

    /// <summary>The exact Upwell service that accepts a product/activity and supplies its profile tax setting.</summary>
    internal static int StructureServiceForActivity(int activityId, int? productGroup) => activityId switch
    {
        ManufacturingActivity when productGroup is 659 or 30 => Eve.Structures.StructureServiceIds.ManufacturingSupercapital,
        ManufacturingActivity when productGroup is 1538 or 547 or 485 or 883 or 4594 or 5120 => Eve.Structures.StructureServiceIds.ManufacturingCapital,
        ManufacturingActivity => Eve.Structures.StructureServiceIds.ManufacturingBasic,
        ReactionActivity when productGroup is 712 or 4096 => Eve.Structures.StructureServiceIds.ReactionsBiochemical,
        ReactionActivity when productGroup == 974 => Eve.Structures.StructureServiceIds.ReactionsHybrid,
        ReactionActivity when productGroup is 428 or 429 or 4932 => Eve.Structures.StructureServiceIds.ReactionsComposite,
        ReactionActivity => Eve.Structures.StructureServiceIds.Reactions,
        TimeResearchActivity => Eve.Structures.StructureServiceIds.LaboratoryResearchTime,
        MaterialResearchActivity => Eve.Structures.StructureServiceIds.LaboratoryResearchMaterial,
        CopyingActivity => Eve.Structures.StructureServiceIds.LaboratoryCopying,
        InventionActivity => Eve.Structures.StructureServiceIds.LaboratoryInvention,
        _ => 0,
    };

    /// <summary>Assigns the required service to Upwell jobs installed before it was persisted.</summary>
    internal async Task RestoreStructureJobServicesAsync(CancellationToken token)
    {
        if (_structureStore is not { } structures)
            return;

        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var active = new List<(long JobId, long Facility, int Activity, int? ProductType)>();
        await using (var read = new NpgsqlCommand($"""
            SELECT job_id, facility_id, activity_id, (activity_snapshot->'products'->0->>'typeID')::integer
              FROM {_schema}.jobs
             WHERE structure_service_id IS NULL AND status = {IndustryReadyJobs.StatusInstalled} AND station_id = 0
               AND NOT (activity_snapshot ? 'starbaseTowerID')
            """, connection, transaction))
        await using (var reader = await read.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                active.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetInt32(3)));

        var productGroups = new Dictionary<int, int?>();
        foreach (var facility in active.GroupBy(job => job.Facility))
        {
            if (await structures.GetAsync(connection, transaction, facility.Key, true, token) is not { Snapshot.DestroyedMs: 0 })
                continue;
            var ids = new List<long>();
            var required = new List<int>();
            foreach (var job in facility)
            {
                int? group = null;
                if (job.ProductType is { } type && job.Activity is ManufacturingActivity or ReactionActivity)
                {
                    if (!productGroups.TryGetValue(type, out group))
                        productGroups[type] = group = (await ReadProductContextAsync(type, token)).GroupId;
                }
                var service = StructureServiceForActivity(job.Activity, group);
                if (service <= 0)
                    continue;
                ids.Add(job.JobId);
                required.Add(service);
            }
            await using var write = new NpgsqlCommand($"""
                UPDATE {_schema}.jobs AS job SET structure_service_id = legacy.service_id
                 FROM unnest($1::bigint[], $2::integer[]) AS legacy(job_id, service_id)
                 WHERE job.job_id = legacy.job_id AND job.structure_service_id IS NULL
                """, connection, transaction);
            Add(write, ids.ToArray(), required.ToArray());
            await write.ExecuteNonQueryAsync(token);
            var states = await structures.ServicesAsync(connection, transaction, facility.Key, token);
            foreach (var service in required.Distinct())
                if (states.GetValueOrDefault(service) != Eve.Structures.ServiceState.Online)
                    await _readyJobs.ChangeStructureServiceAsync(connection, transaction, facility.Key, service, false, _nowUnixMs(), token);
        }
        await transaction.CommitAsync(token);
    }

    /// <summary>
    /// The decryptor of an invention: its probability multiplier (dogma 1112), the extra runs (1124) and the ME
    /// (1113) and TE (1114) of the output. A selected item without those attributes is not a decryptor.
    /// </summary>
    private async Task<(double ProbabilityMultiplier, double Runs, double MaterialEfficiency, double TimeEfficiency)> ReadDecryptorAsync(
        int? first,
        int? second,
        CancellationToken cancellationToken)
    {
        double probability = 1, runs = 0, materialEfficiency = 0, timeEfficiency = 0;
        foreach (var typeId in new[] { first, second })
        {
            if (typeId is not { } id)
                continue;
            var multiplier = await ReadTypeAttributeAsync(id, 1112, cancellationToken);
            var me = await ReadTypeAttributeAsync(id, 1113, cancellationToken);
            var te = await ReadTypeAttributeAsync(id, 1114, cancellationToken);
            var extraRuns = await ReadTypeAttributeAsync(id, 1124, cancellationToken);
            if (multiplier is null && me is null && te is null && extraRuns is null)
                throw new IndustryJobUserErrorException(Validation.InvalidProduct);
            probability *= multiplier ?? 1;
            runs += extraRuns ?? 0;
            materialEfficiency += me ?? 0;
            timeEfficiency += te ?? 0;
        }
        return (probability, runs, materialEfficiency, timeEfficiency);
    }

    /// <summary>
    /// The job slots of an installer: manufacturing has one base slot plus Mass Production and Advanced Mass
    /// Production; science has its Laboratory Operation slots and reactions have their own Mass Reactions slots.
    /// </summary>
    private async Task CheckSlotsAsync(
        Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction,
        long characterId,
        int activityId,
        IReadOnlyDictionary<int, int> skillLevels,
        CancellationToken cancellationToken)
    {
        int[] activities;
        long slots;
        if (activityId == ManufacturingActivity)
        {
            activities = [ManufacturingActivity];
            slots = 1 + await SlotBonusAsync(MassProductionSkillId, 450, skillLevels, cancellationToken)
                      + await SlotBonusAsync(AdvancedMassProductionSkillId, 450, skillLevels, cancellationToken);
        }
        else if (activityId is TimeResearchActivity or MaterialResearchActivity or CopyingActivity or InventionActivity)
        {
            activities = [TimeResearchActivity, MaterialResearchActivity, CopyingActivity, InventionActivity];
            slots = 1 + await SlotBonusAsync(LaboratoryOperationSkillId, 471, skillLevels, cancellationToken)
                      + await SlotBonusAsync(AdvancedLaboratoryOperationSkillId, 471, skillLevels, cancellationToken);
        }
        else if (activityId == ReactionActivity)
        {
            activities = [ReactionActivity];
            slots = 1 + await SlotBonusAsync(MassReactionsSkillId, ReactionSlotsPerLevelAttribute, skillLevels, cancellationToken)
                      + await SlotBonusAsync(AdvancedMassReactionsSkillId, ReactionSlotsPerLevelAttribute, skillLevels, cancellationToken);
        }
        else
        {
            return;
        }
        // One character's installs are serialised so two requests cannot both pass the count.
        await using (var locked = new Npgsql.NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction))
        {
            locked.Parameters.Add(new Npgsql.NpgsqlParameter
            {
                Value = "industry-slots:" + characterId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
            await locked.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var count = new Npgsql.NpgsqlCommand($"""
            SELECT COUNT(*) FROM {_schema}.jobs
             WHERE installer_id = $1 AND status < 100 AND activity_id = ANY($2)
            """, connection, transaction);
        count.Parameters.Add(new Npgsql.NpgsqlParameter { Value = characterId });
        count.Parameters.Add(new Npgsql.NpgsqlParameter { Value = activities });
        var used = (long)(await count.ExecuteScalarAsync(cancellationToken))!;
        if (used >= slots)
            throw new IndustryJobUserErrorException(Validation.SlotsFull, new PyInt(slots), new PyInt(used));
    }

    /// <summary>The slot bonus of a skill: its SDE attribute per level times the character's level (0 when it has none).</summary>
    private async Task<long> SlotBonusAsync(
        int skillTypeId,
        int attributeId,
        IReadOnlyDictionary<int, int> skillLevels,
        CancellationToken cancellationToken)
    {
        var level = skillLevels.GetValueOrDefault(skillTypeId);
        if (level == 0)
            return 0;
        var perLevel = await ReadTypeAttributeAsync(skillTypeId, attributeId, cancellationToken) ?? 0;
        return (long)perLevel * level;
    }

    /// <summary>The skill set that gives the jump allowance of an activity (the client's DISTANCE_SKILL_FOR_ACTIVITY).</summary>
    private static int DistanceSkill(int activityId) => activityId switch
    {
        ManufacturingActivity => ScmSkillId,
        ReactionActivity => RemoteReactionsSkillId,
        _ => ScientificNetworkingSkillId,
    };

    /// <summary>The skill types on the lower invention probability list (the SDE type list the client reads).</summary>
    private async Task<IReadOnlySet<int>> LowerInventionSkillsAsync(CancellationToken cancellationToken)
    {
        var skills = new HashSet<int>();
        var rows = await _sde.ReadAsync("typeLists", [(long)LowerInventionSkillTypeListId], cancellationToken);
        if (rows.Count > 0 && rows[0].Doc.TryGetProperty("includedTypeIDs", out var ids) && ids.ValueKind == System.Text.Json.JsonValueKind.Array)
            foreach (var id in ids.EnumerateArray())
                if (id.ValueKind == System.Text.Json.JsonValueKind.Number)
                    skills.Add(id.GetInt32());
        return skills;
    }

    /// <summary>The jumps between two solar systems over the stargate graph (the SDE neighbours), or null when none within the allowance.</summary>
    private async Task<int?> JumpsAsync(long from, long to, CancellationToken cancellationToken)
    {
        if (from == to)
            return 0;
        _jumpGraph ??= LoadJumpGraphAsync();
        var graph = await _jumpGraph;
        var distance = new Dictionary<long, int> { [from] = 0 };
        var queue = new Queue<long>();
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            var system = queue.Dequeue();
            var jumps = distance[system];
            if (jumps >= IR.MaxIndustryDistanceJumps)
                continue;
            foreach (var neighbour in graph.TryGetValue(system, out var neighbours) ? neighbours : [])
            {
                if (distance.ContainsKey(neighbour))
                    continue;
                if (neighbour == to)
                    return jumps + 1;
                distance[neighbour] = jumps + 1;
                queue.Enqueue(neighbour);
            }
        }
        return null;
    }

    /// <summary>The stargate graph: each gate joins its system to its destination (the pinned SDE carries no neighbour lists).</summary>
    private async Task<IReadOnlyDictionary<long, long[]>> LoadJumpGraphAsync()
    {
        var rows = await _sde.ReadAsync("mapStargates", cancellationToken: CancellationToken.None);
        var graph = new Dictionary<long, HashSet<long>>();
        foreach (var row in rows)
        {
            if (!row.Doc.TryGetProperty("solarSystemID", out var from) || from.ValueKind != System.Text.Json.JsonValueKind.Number ||
                !row.Doc.TryGetProperty("destination", out var destination) ||
                !destination.TryGetProperty("solarSystemID", out var to) || to.ValueKind != System.Text.Json.JsonValueKind.Number)
                continue;
            var origin = from.GetInt64();
            var target = to.GetInt64();
            if (!graph.TryGetValue(origin, out var origins)) graph[origin] = origins = [];
            origins.Add(target);
        }
        return graph.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray());
    }

    /// <summary>
    /// The NPC station services that run an activity (the SDE station operation's service list): the Factory
    /// (14) runs manufacturing, the Laboratory (15) the science activities. No NPC station service runs reactions.
    /// </summary>
    private static bool StationRunsActivity(IReadOnlySet<int> services, int activityId) => activityId switch
    {
        ManufacturingActivity => services.Contains(FactoryServiceId),
        ReactionActivity => false,
        _ => services.Contains(LaboratoryServiceId),
    };

    public async ValueTask CompleteJobAsync(
        Eve.Services.Core.IndustryJobAction request,
        CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await CompleteInTransactionAsync(connection, transaction, request, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async ValueTask CompleteManyJobsAsync(
        Eve.Services.Core.IndustryJobBatch request,
        CancellationToken cancellationToken)
    {
        if (request.Jobs.Count == 0)
            return;
        if (request.Jobs.Select(job => job.JobId).Distinct().Count() != request.Jobs.Count)
            throw InvalidJob();
        foreach (var job in request.Jobs)
            await CompleteJobAsync(job, cancellationToken);
    }

    public async ValueTask CancelJobAsync(
        Eve.Services.Core.IndustryJobAction request,
        CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var row = await ReadJobAsync(connection, transaction, request.JobId, cancellationToken);
        if (row is null)
            throw new IndustryJobUserErrorException("IndustryJobNotFound");
        var ownerId = Long(row["ownerID"]);
        var installerId = Long(row["installerID"]);
        if (!await CanManageExistingJobAsync(request.Context.Actor, ownerId, installerId,
                Int(row["stationID"]), cancellationToken))
            throw new IndustryJobUserErrorException("IndustryJobAccessDenied");
        var status = Int(row["status"]);
        if (status == IndustryReadyJobs.StatusCancelled)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        if (status != IndustryReadyJobs.StatusPaused &&
            (status != IndustryReadyJobs.StatusInstalled || Long(row["endDate"]) <= FileTime(_nowUnixMs())))
            throw MachoErrors.Notice("That industry job can no longer be cancelled.");
        if (Long(row["solarSystemID"]) != request.SolarSystemId)
            throw InvalidJob();

        var blueprintId = Long(row["blueprintID"]);
        var blueprint = await _items.LockAndGetAsync(connection, transaction, blueprintId, cancellationToken);
        if (blueprint is null)
            throw new IndustryJobUserErrorException(Validation.MissingBlueprint);
        if (!blueprint.BlueprintLocked)
            throw new IndustryJobUserErrorException(Validation.InvalidActivity);
        await _items.SetJobBlueprintLockedAsync(
            connection, transaction, ownerId, blueprint.Id, blueprint.TypeId, blueprint.LocationId,
            blueprint.Flag, blueprint.BlueprintCopy, false, cancellationToken, relicStack: IsRelicJob(row));
        await using var update = new Npgsql.NpgsqlCommand($"""
            UPDATE {_schema}.jobs
               SET status = 102, completed_character_id = $2, completed_at = clock_timestamp()
             WHERE job_id = $1 AND status < 100
            """, connection, transaction);
        Add(update, request.JobId, request.Context.Actor.CharacterId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new IndustryJobUserErrorException("IndustryJobAlreadyCompleted");
        await PublishChangedAsync(connection, transaction, request.JobId, ownerId, blueprintId,
            installerId, 102, Long(row["successfulRuns"]),
            request.Context.OperationId + ":" + request.JobId, cancellationToken, blueprintsChanged: true);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task CompleteInTransactionAsync(
        Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction,
        Eve.Services.Core.IndustryJobAction request,
        CancellationToken cancellationToken)
    {
        var row = await ReadJobAsync(connection, transaction, request.JobId, cancellationToken);
        if (row is null)
            throw new IndustryJobUserErrorException("IndustryJobNotFound");
        var ownerId = Long(row["ownerID"]);
        var installerId = Long(row["installerID"]);
        var stationId = Int(row["stationID"]);
        if (!await CanManageExistingJobAsync(request.Context.Actor, ownerId, installerId,
                stationId, cancellationToken))
            throw new IndustryJobUserErrorException("IndustryJobAccessDenied");
        var status = Int(row["status"]);
        if (status >= 100)
            throw new IndustryJobUserErrorException("IndustryJobAlreadyCompleted");
        if (Long(row["solarSystemID"]) != request.SolarSystemId)
            throw InvalidJob();
        if (status != IndustryReadyJobs.StatusPaused && Long(row["endDate"]) > FileTime(_nowUnixMs()))
            throw new IndustryJobUserErrorException("IndustryJobNotReady");
        if (status == IndustryReadyJobs.StatusPaused)
            throw new IndustryJobUserErrorException("IndustryJobPaused");
        var activityId = Int(row["activityID"]);
        var facility = await _resolveFacility(
            Long(row["facilityID"]), Long(row["stationID"]), request.SolarSystemId,
            request.Context.Actor.CharacterId, cancellationToken);
        if (facility is null)
            throw new IndustryJobUserErrorException(Validation.MissingFacility);
        // Finished Upwell jobs can still be delivered after their production service loses fuel.
        if (!facility.IsOnline && (facility.StarbaseTowerId > 0 || facility.StationServices is not null))
            throw new IndustryJobUserErrorException(Validation.FacilityOffline);
        if (facility.SolarSystemId != request.SolarSystemId)
            throw new IndustryJobUserErrorException(Validation.InvalidFacility);

        var blueprintId = Long(row["blueprintID"]);
        var blueprint = await _items.LockAndGetAsync(connection, transaction, blueprintId, cancellationToken);
        if (blueprint is null)
            throw new IndustryJobUserErrorException(Validation.MissingBlueprint);
        if (!blueprint.BlueprintLocked)
            throw new IndustryJobUserErrorException(Validation.InvalidActivity);
        var relic = IsRelicJob(row);
        await _items.SetJobBlueprintLockedAsync(
            connection, transaction, ownerId, blueprint.Id, blueprint.TypeId, blueprint.LocationId,
            blueprint.Flag, blueprint.BlueprintCopy, false, cancellationToken, relicStack: relic);

        var runs = Int(row["runs"]);
        var licensedRuns = Int(row["licensedRuns"]);
        var productRows = (row["activitySnapshot"] as System.Text.Json.Nodes.JsonObject)?["products"] as System.Text.Json.Nodes.JsonArray ?? [];
        var outputIds = new List<long>();
        var inventoryChanges = new List<Eve.Services.Core.IndustryJobInventoryChange>();
        var consumeBlueprint = relic;
        long successfulRuns = runs;
        var nextMaterialEfficiency = blueprint.MaterialEfficiency;
        var nextTimeEfficiency = blueprint.TimeEfficiency;

        if (activityId == MaterialResearchActivity)
            nextMaterialEfficiency = Math.Min(IR.MaxMaterialEfficiency, checked(nextMaterialEfficiency + runs));
        else if (activityId == TimeResearchActivity)
            nextTimeEfficiency = Math.Min(IR.MaxTimeEfficiency, checked(nextTimeEfficiency + IR.StepTimeEfficiency * runs));
        else
        {
            if (blueprint.BlueprintCopy && activityId != CopyingActivity)
            {
                var remaining = (blueprint.BlueprintRuns ?? 0) - runs;
                if (remaining <= 0)
                    consumeBlueprint = true;
                else
                    await _items.SetIndustryBlueprintStateAsync(
                        connection, transaction, ownerId, blueprint.Id, blueprint.TypeId, true,
                        remaining, blueprint.MaterialEfficiency, blueprint.TimeEfficiency, cancellationToken);
            }

            successfulRuns = await CreateOutputsAsync(
                connection, transaction, row, productRows, outputIds, request.Context.Actor.CharacterId, cancellationToken);
        }

        if (blueprint.BlueprintCopy && activityId is MaterialResearchActivity or TimeResearchActivity)
        {
            var remaining = (blueprint.BlueprintRuns ?? 0) - runs;
            if (remaining <= 0)
                consumeBlueprint = true;
            else
                await _items.SetIndustryBlueprintStateAsync(
                    connection, transaction, ownerId, blueprint.Id, blueprint.TypeId, true,
                    remaining, nextMaterialEfficiency, nextTimeEfficiency, cancellationToken);
        }
        else if (!blueprint.BlueprintCopy && activityId is MaterialResearchActivity or TimeResearchActivity)
        {
            await _items.SetIndustryBlueprintStateAsync(
                connection, transaction, ownerId, blueprint.Id, blueprint.TypeId, false,
                null, nextMaterialEfficiency, nextTimeEfficiency, cancellationToken);
        }

        var outputArray = new Npgsql.NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bigint,
            Value = outputIds.ToArray(),
        };
        await using var update = new Npgsql.NpgsqlCommand($"""
            UPDATE {_schema}.jobs
               SET status = {IndustryReadyJobs.StatusDelivered}, completed_character_id = $2, successful_runs = $3,
                    output_item_ids = $4, result_snapshot = $5::jsonb, completed_at = clock_timestamp(),
                    output_location_id = $6, output_flag_id = $7
             WHERE job_id = $1 AND status < 100
            """, connection, transaction);
        update.Parameters.Add(new Npgsql.NpgsqlParameter { Value = request.JobId });
        update.Parameters.Add(new Npgsql.NpgsqlParameter { Value = request.Context.Actor.CharacterId });
        update.Parameters.Add(new Npgsql.NpgsqlParameter { Value = successfulRuns });
        update.Parameters.Add(outputArray);
        update.Parameters.Add(new Npgsql.NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb,
            Value = new System.Text.Json.Nodes.JsonObject
            {
                ["blueprintMaterialEfficiency"] = nextMaterialEfficiency,
                ["blueprintTimeEfficiency"] = nextTimeEfficiency,
                ["outputItemIDs"] = new System.Text.Json.Nodes.JsonArray(outputIds.Select(id => (System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(id)).ToArray()),
            }.ToJsonString(),
        });
        Add(update, Long(row["outputLocationID"]), Int(row["outputFlagID"]));
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new IndustryJobUserErrorException("IndustryJobAlreadyCompleted");

        if (consumeBlueprint)
        {
            await _items.DeleteAsync(connection, transaction, blueprint.Id, cancellationToken);
            inventoryChanges.Add(InventoryChangeOf(
                blueprint with { OwnerId = 0, LocationId = 0, Flag = 0, Quantity = 0 }, blueprint));
        }

        await PublishChangedAsync(connection, transaction, request.JobId, ownerId, blueprintId,
            installerId, IndustryReadyJobs.StatusDelivered, successfulRuns,
            request.Context.OperationId + ":" + request.JobId, cancellationToken,
            outputIds.ToArray(), Long(row["facilityID"]), blueprintsChanged: true,
            inventoryChanges: inventoryChanges.ToArray());
    }

    private static bool IsRelicJob(JsonObject job) =>
        (job["activitySnapshot"] as JsonObject)?["blueprintRelic"]?.GetValue<bool>() == true;
}
