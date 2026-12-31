namespace Eve.Planets;

/// <summary>What a change is allowed to depend on besides the colony: the character's skills, planets and wallet.</summary>
/// <param name="PlanetsOwned">The character's colonies on other planets.</param>
/// <param name="ConsolidationLevel">Interplanetary Consolidation (2495) trained level, -1 when untrained.</param>
/// <param name="CommandCenterSkill">Command Center Upgrades (2505) trained level.</param>
/// <param name="Balance">The character's ISK balance.</param>
public sealed record ColonyContext(int PlanetsOwned, int ConsolidationLevel, int CommandCenterSkill, long Balance);

/// <summary>One change of the command stream (commandStream.py ids 1 to 13). Pin and route ids are real ids: the host maps the client's temporary ids first.</summary>
public abstract record ColonyCommand;
public sealed record CreatePinCommand(long PinId, int TypeId, double Latitude, double Longitude) : ColonyCommand;
public sealed record RemovePinCommand(long PinId) : ColonyCommand;
public sealed record CreateLinkCommand(long End1, long End2, int TypeId, int Level) : ColonyCommand;
public sealed record RemoveLinkCommand(long End1, long End2) : ColonyCommand;
public sealed record SetLinkLevelCommand(long End1, long End2, int Level) : ColonyCommand;
public sealed record CreateRouteCommand(long RouteId, IReadOnlyList<long> Path, int TypeId, long Quantity) : ColonyCommand;
public sealed record RemoveRouteCommand(long RouteId) : ColonyCommand;
public sealed record SetSchematicCommand(long PinId, int SchematicId) : ColonyCommand;
public sealed record UpgradeCommandCenterCommand(long PinId, int Level) : ColonyCommand;
public sealed record AddExtractorHeadCommand(long PinId, int HeadId, double Latitude, double Longitude) : ColonyCommand;
public sealed record KillExtractorHeadCommand(long PinId, int HeadId) : ColonyCommand;
public sealed record MoveExtractorHeadCommand(long PinId, int HeadId, double Latitude, double Longitude) : ColonyCommand;
public sealed record InstallProgramCommand(long PinId, int? TypeId, double HeadRadius) : ColonyCommand;
public sealed record GmAddCommodityCommand(long PinId, int TypeId, long Quantity) : ColonyCommand;
public sealed record GmConvertCommandCenterCommand(long PinId) : ColonyCommand;
public sealed record GmForceInstallProgramCommand(long PinId, int TypeId, long CycleTime, long LifetimeTicks, long QtyPerCycle, double HeadRadius) : ColonyCommand;

/// <summary>The result of a batch: the ISK it costs (non-command pins, command center upgrades) and whether the command center went.</summary>
public sealed record CommandOutcome(long IskCost, bool Abandoned);

public sealed partial class Colony
{
    private const long NoCost = 0;

    /// <summary>
    /// UserUpdateNetwork: applies a batch in order, each change validated against the state the earlier ones left. A refusal
    /// rejects the whole batch (the caller discards the colony state it loaded). The colony must already be advanced to "now".
    /// </summary>
    public CommandOutcome ApplyCommands(IEnumerable<ColonyCommand> commands, ColonyContext ctx)
    {
        var cost = NoCost;
        var abandoned = false;
        var batch = commands as IReadOnlyList<ColonyCommand> ?? commands.ToArray();
        var editedPrograms = new HashSet<long>();
        var previewPrograms = batch.OfType<InstallProgramCommand>().Select(c => c.PinId).Distinct().Skip(1).Any()
            ? ProgramsForOverlap(Pins.Values, copyHeads: true).ToArray()
            : [];
        var previews = new Dictionary<long, SubmittedProgram>();
        var omittedRoutes = new HashSet<long>();
        var earlySchematics = new HashSet<int>();
        for (var i = 0; i < batch.Count; i++)
        {
            switch (batch[i])
            {
                case CreatePinCommand c:
                    cost += CreatePin(c.PinId, c.TypeId, c.Latitude, c.Longitude, ctx);
                    break;
                case RemovePinCommand c:
                    if (RemovePin(c.PinId)) abandoned = true;
                    break;
                case CreateLinkCommand c:
                    CreateLink(c.End1, c.End2, c.TypeId, c.Level);
                    break;
                case RemoveLinkCommand c:
                    RemoveLink(c.End1, c.End2);
                    break;
                case SetLinkLevelCommand c:
                    SetLinkLevel(c.End1, c.End2, c.Level);
                    break;
                case CreateRouteCommand c:
                    if (c.Path.Count >= 2)
                    {
                        PrimeRouteSchematic(c.Path[0], c.TypeId, source: true, batch, i, earlySchematics);
                        PrimeRouteSchematic(c.Path[^1], c.TypeId, source: false, batch, i, earlySchematics);
                    }
                    CreateSubmittedRoute(c, previewPrograms, previews, omittedRoutes);
                    break;
                case RemoveRouteCommand c:
                    if (!omittedRoutes.Remove(c.RouteId)) RemoveRoute(c.RouteId);
                    break;
                case SetSchematicCommand c:
                    if (earlySchematics.Remove(i)) RemoveObsoleteSchematicRoutes(PinOf(c.PinId));
                    else SetSchematic(c.PinId, c.SchematicId);
                    break;
                case UpgradeCommandCenterCommand c:
                    cost += UpgradeCommandCenter(c.PinId, c.Level, ctx);
                    break;
                case AddExtractorHeadCommand c:
                    AddExtractorHead(c.PinId, c.HeadId, c.Latitude, c.Longitude);
                    break;
                case KillExtractorHeadCommand c:
                    KillExtractorHead(c.PinId, c.HeadId);
                    break;
                case MoveExtractorHeadCommand c:
                    MoveExtractorHead(c.PinId, c.HeadId, c.Latitude, c.Longitude);
                    break;
                case InstallProgramCommand c:
                    InstallProgram(c.PinId, c.TypeId, c.HeadRadius, checkCooldown: editedPrograms.Add(c.PinId));
                    previews.Remove(c.PinId);
                    if (editedPrograms.Count > 1 && c.TypeId is { } type && Pins[c.PinId] is { Heads.Count: > 0 } ecu)
                        previews[c.PinId] = new SubmittedProgram(type, c.HeadRadius, ecu.Heads.ToArray());
                    break;
                case GmAddCommodityCommand c:
                    GmAddCommodity(c.PinId, c.TypeId, c.Quantity);
                    break;
                case GmConvertCommandCenterCommand c:
                    GmConvertCommandCenter(c.PinId);
                    break;
                case GmForceInstallProgramCommand c:
                    GmForceInstallProgram(c.PinId, c.TypeId, c.CycleTime, c.LifetimeTicks, c.QtyPerCycle, c.HeadRadius);
                    break;
                default:
                    throw new PlanetRefusal("InvalidCommand");
            }
            if (abandoned) break;
        }
        if (abandoned)
        {
            Pins.Clear();
            Links.Clear();
            Routes.Clear();
            return new CommandOutcome(cost, true);
        }
        if (cost > ctx.Balance) throw new PlanetRefusal("CannotBuildNotEnoughCash", null, ("cost", FormattableString.Invariant($"{cost:N2} ISK")));
        return new CommandOutcome(cost, false);
    }

    private void PrimeRouteSchematic(long pinId, int type, bool source, IReadOnlyList<ColonyCommand> batch,
        int routeIndex, HashSet<int> earlySchematics)
    {
        if (!Pins.TryGetValue(pinId, out var pin) || !IsProcessor(pin)) return;
        if ((source ? pin.Products : pin.Demands).ContainsKey(type)) return;

        // The client moves the last recipe command to the end of the stream but keeps compatible routes.
        for (var i = routeIndex + 1; i < batch.Count; i++)
        {
            if (batch[i] is RemovePinCommand removed && removed.PinId == pinId) return;
            if (batch[i] is not SetSchematicCommand schematic || schematic.PinId != pinId) continue;
            var recipe = Catalog.Schematic(schematic.SchematicId);
            if (recipe is not null && (source ? recipe.Outputs : recipe.Inputs).ContainsKey(type) && earlySchematics.Add(i))
                SetSchematic(pinId, schematic.SchematicId, removeObsoleteRoutes: false);
            return;
        }
    }

    private readonly record struct SubmittedProgram(int Type, double Radius, IReadOnlyList<Head> Heads,
        long? PreviewLimit = null, long Reduced = 0);

    private void CreateSubmittedRoute(CreateRouteCommand command, IReadOnlyList<ProgramOverlap> previewPrograms,
        Dictionary<long, SubmittedProgram> previews, HashSet<long> omittedRoutes)
    {
        var (routeId, path, type, quantity) = command;
        if (omittedRoutes.Contains(routeId)) throw new PlanetRefusal("RouteAlreadyExists");
        if (path.Count >= 2 && quantity > 0 && previews.TryGetValue(path[0], out var preview) && preview.Type == type &&
            Pins.TryGetValue(path[0], out var source))
        {
            var used = RoutedQuantity(source.Id, type);
            var available = Math.Max(0, (MaximumRouteOutput(source, type) ?? 0) - used);
            if (quantity > available)
            {
                // Quotes see the saved colony. Keep the route within the adjusted output after a sibling install.
                var limit = preview.PreviewLimit ?? PreviewRouteLimit(source, preview, previewPrograms);
                if (quantity <= limit - used - preview.Reduced)
                {
                    if (available > 0) CreateRoute(routeId, path, type, available);
                    else
                    {
                        ValidateRoute(path, type, 0, checkProduction: false);
                        if (Routes.ContainsKey(routeId)) throw new PlanetRefusal("RouteAlreadyExists");
                        omittedRoutes.Add(routeId);
                    }
                    previews[source.Id] = preview with { PreviewLimit = limit, Reduced = preview.Reduced + quantity - available };
                    return;
                }
            }
        }
        CreateRoute(routeId, path, type, quantity);
    }

    private long PreviewRouteLimit(Pin ecu, SubmittedProgram preview, IReadOnlyList<ProgramOverlap> previewPrograms)
    {
        var quoted = CalculateProgram(Catalog, Field, PlanetId, ecu, preview.Type, preview.Heads, preview.Radius, previewPrograms);
        return (long)PlanetRules.EcuMaxOutput(quoted.MaxValue, quoted.CycleTime, Catalog.Type(ecu.TypeId).Attr(PlanetAttr.EcuNoiseFactor));
    }

    private static double ClampLatitude(double latitude) => Math.Min(Math.PI, Math.Max(-Math.PI, latitude));

    private static double ClampLongitude(double longitude) => Math.Abs(longitude % (2 * Math.PI));

    private Pin PinOf(long pinId) =>
        Pins.TryGetValue(pinId, out var pin) ? pin : throw new PlanetRefusal("PinDoesNotExist");

    private Pin EcuOf(long pinId)
    {
        var pin = PinOf(pinId);
        return pin.Kind == PinKind.Ecu ? pin : throw new PlanetRefusal("PinDoesNotHaveHeads");
    }

    private static (long A, long B) Ordered(long a, long b) => a > b ? (b, a) : (a, b);

    /// <summary>
    /// CreatePin (clientPlanet.CreatePin, baseColony.ValidateCreatePin, clientColony.PostValidateCreatePin). Returns the ISK it
    /// costs (the base price; the command center is an item and costs nothing).
    /// </summary>
    public long CreatePin(long pinId, int typeId, double latitude, double longitude, ColonyContext ctx)
    {
        var kind = Catalog.KindOf(typeId) ?? throw new PlanetRefusal("InvalidPinType");
        if (Pins.ContainsKey(pinId)) throw new PlanetRefusal("PinAlreadyExists");
        var t = Catalog.Type(typeId);
        if (kind == PinKind.CommandCenter)
        {
            if (CommandCenter is not null) throw new PlanetRefusal("CannotBuildMultipleCommandPins");
            if (ctx.PlanetsOwned > 0)
            {
                if (ctx.ConsolidationLevel < 0) throw new PlanetRefusal("CannotPlaceCommandCenterNotEnoughSkill", "maxPlanets 1", ("maxPlanets", 1));
                if (ctx.ConsolidationLevel < ctx.PlanetsOwned)
                    throw new PlanetRefusal("CannotPlaceCommandCenterNotEnoughSkill", $"maxPlanets {ctx.PlanetsOwned}", ("maxPlanets", ctx.PlanetsOwned));
            }
        }
        else if (CommandCenter is null)
        {
            throw new PlanetRefusal("CannotManagePlanetWithoutCommandCenter");
        }
        var restriction = t.Attr(PlanetAttr.PlanetRestriction, -1);
        if (t.HasAttr(PlanetAttr.PlanetRestriction) && (int)restriction != PlanetTypeId)
            throw new PlanetRefusal("CannotCreatePinWrongPlanetType");
        var cpuUsage = t.Attr(PlanetAttr.CpuLoad);
        var powerUsage = t.Attr(PlanetAttr.PowerLoad);
        if (t.Attr(PlanetAttr.CpuOutput) <= 0 && cpuUsage + CpuUsage > CpuSupply)
            throw new PlanetRefusal("CannotAddToColonyCPUUsageExceeded", t.TypeId.ToString(), ("typeName", t.TypeId));
        if (t.Attr(PlanetAttr.PowerOutput) <= 0 && powerUsage + PowerUsage > PowerSupply)
            throw new PlanetRefusal("CannotAddToColonyPowerUsageExceeded", t.TypeId.ToString(), ("typeName", t.TypeId));

        var pin = new Pin { Id = pinId, TypeId = typeId, Kind = kind, OwnerId = OwnerId, LastRunTime = null, State = 0 };
        pin.Latitude = ClampLatitude(latitude);
        pin.Longitude = ClampLongitude(longitude);
        if (kind == PinKind.CommandCenter)
        {
            Level = 0;
            pin.LastRunTime = null;
        }
        Pins[pinId] = pin;
        return kind == PinKind.CommandCenter ? NoCost : t.BasePrice;
    }

    /// <summary>
    /// RemovePin. A command center removal abandons the colony (every pin, link and route goes): returns true then.
    /// </summary>
    public bool RemovePin(long pinId)
    {
        var pin = PinOf(pinId);
        if (pin.Kind == PinKind.CommandCenter) return true;
        foreach (var other in LinksOf(pinId).ToList()) RemoveLink(other.End1, other.End2);
        Pins.Remove(pinId);
        return false;
    }

    private IEnumerable<Link> LinksOf(long pinId) => Links.Values.Where(l => l.End1 == pinId || l.End2 == pinId).OrderBy(l => l.End1).ThenBy(l => l.End2);

    /// <summary>CreateLink (baseColony.ValidateCreateLink). The new link's CPU and power must fit the colony.</summary>
    public void CreateLink(long end1, long end2, int typeId, int level)
    {
        (end1, end2) = Ordered(end1, end2);
        level = Math.Max(0, level);
        if (!Catalog.IsLink(typeId)) throw new PlanetRefusal("InvalidLinkType");
        if (CommandCenter is null) throw new PlanetRefusal("CannotManagePlanetWithoutCommandCenter");
        if (Links.ContainsKey((end1, end2))) throw new PlanetRefusal("LinkAlreadyExists");
        if (!Pins.TryGetValue(end1, out var a) || !Pins.TryGetValue(end2, out var b)) throw new PlanetRefusal("PinDoesNotExist");
        if (end1 == end2) throw new PlanetRefusal("CannotLinkPinsToThemselves");
        var link = new Link { End1 = end1, End2 = end2, TypeId = typeId, Level = level };
        var addCpu = LinkCpuUsage(link, level);
        var addPower = LinkPowerUsage(link, level);
        if (addCpu + CpuUsage > CpuSupply) throw new PlanetRefusal("CannotAddToColonyCPUUsageExceeded", Catalog.Type(typeId).TypeId.ToString(), ("typeName", typeId));
        if (addPower + PowerUsage > PowerSupply) throw new PlanetRefusal("CannotAddToColonyPowerUsageExceeded", Catalog.Type(typeId).TypeId.ToString(), ("typeName", typeId));
        Links[(end1, end2)] = link;
    }

    /// <summary>RemoveLink: the routes that transit it go first.</summary>
    public void RemoveLink(long end1, long end2)
    {
        (end1, end2) = Ordered(end1, end2);
        if (!Links.TryGetValue((end1, end2), out var link)) return;
        foreach (var route in Routes.Values.Where(r => TransitsLink(r, link)).Select(r => r.Id).ToList()) RemoveRoute(route);
        Links.Remove((end1, end2));
    }

    /// <summary>SetLinkLevel (baseColony.ValidateSetLinkLevel): a raise must fit the colony's CPU and power.</summary>
    public void SetLinkLevel(long end1, long end2, int level)
    {
        (end1, end2) = Ordered(end1, end2);
        if (!Links.TryGetValue((end1, end2), out var link)) throw new PlanetRefusal("PinDoesNotExist");
        level = Math.Max(0, level);
        if (level > PlanetRules.LinkMaxLevel) throw new PlanetRefusal("CannotUpgradeLinkAlreadyMaxed", null, ("typeName", link.TypeId));
        if (level > link.Level)
        {
            var cpuDelta = LinkCpuUsage(link, level) - LinkCpuUsage(link, link.Level);
            var powerDelta = LinkPowerUsage(link, level) - LinkPowerUsage(link, link.Level);
            if (cpuDelta + CpuUsage > CpuSupply) throw new PlanetRefusal("CannotAddToColonyCPUUsageExceeded", null, ("typeName", link.TypeId));
            if (powerDelta + PowerUsage > PowerSupply) throw new PlanetRefusal("CannotAddToColonyPowerUsageExceeded", null, ("typeName", link.TypeId));
        }
        link.Level = level;
    }

    /// <summary>CreateRoute (baseColony.ValidateCreateRoute, then PrimeRoute and OnRouteCreated).</summary>
    public void CreateRoute(long routeId, IReadOnlyList<long> path, int typeId, long quantity)
    {
        ValidateRoute(path, typeId, quantity);
        if (Routes.ContainsKey(routeId)) throw new PlanetRefusal("RouteAlreadyExists");
        var route = new Route { Id = routeId, OwnerId = OwnerId, TypeId = typeId, Quantity = quantity, Path = [.. path] };
        Routes[routeId] = route;
        OnRouteCreated(route);
    }

    private void ValidateRoute(IReadOnlyList<long> path, int typeId, long quantity, bool checkProduction = true)
    {
        if (typeId <= 0 || (checkProduction && quantity < 1)) throw new PlanetRefusal("CreateRouteWithoutCommodities");
        if (path.Count < 2) throw new PlanetRefusal("CreateRouteTooShort");
        if (path.Count - 2 > PlanetRules.MaxWaypoints) throw new PlanetRefusal("CannotRouteTooManyWaypoints");
        var source = PinOf(path[0]);
        var dest = PinOf(path[^1]);
        if (IsStorageLike(source) && !IsConsumer(dest)) throw new PlanetRefusal("CannotRouteStorageMustGoToConsumer");
        if (!IsConsumer(dest) && !IsStorageLike(dest)) throw new PlanetRefusal("CannotRouteDestinationWillNotAccept");
        if (checkProduction && IsProducer(source))
        {
            var used = RoutedQuantity(source.Id, typeId);
            var made = MaximumRouteOutput(source, typeId) ?? throw new PlanetRefusal("CreateRouteCommodityNotProduced", null, ("typeName", typeId));
            if (quantity > made - used) throw new PlanetRefusal("CreateRouteCommodityProductionTooSmall", null, ("typeName", typeId));
        }
        if (IsConsumer(dest) && !dest.Demands.ContainsKey(typeId))
            throw new PlanetRefusal("CreateRouteDestinationCannotAcceptCommodity", null, ("typeName", typeId));
        var volume = Catalog.Type(typeId).Volume * quantity;
        long cycle;
        if (IsProducer(source)) cycle = CycleOf(source) ?? 0;
        else if (IsStorageLike(source) && IsConsumer(dest)) cycle = CycleOf(dest) ?? 0;
        else cycle = Math.Max(CycleOf(source) ?? 0, CycleOf(dest) ?? 0);
        var additional = cycle != 0 ? PlanetRules.Bandwidth(volume, cycle) : volume;
        for (var i = 0; i < path.Count; i++)
        {
            var pin = PinOf(path[i]);
            if (pin.OwnerId != OwnerId) throw new PlanetRefusal("RouteFailedValidationPinNotYours");
            if (i == 0) continue;
            if (!Links.TryGetValue(Ordered(path[i - 1], path[i]), out var link))
                throw new PlanetRefusal("RouteFailedValidationLinkDoesNotExist");
            if (LinkBandwidthUsage(link) + additional > LinkBandwidth(link))
                throw new PlanetRefusal("RouteFailedValidationCannotRouteCommodities");
        }
    }

    private long RoutedQuantity(long source, int type) =>
        Routes.Values.Where(r => r.Source == source && r.TypeId == type).Sum(r => r.Quantity);

    private long? MaximumRouteOutput(Pin pin, int typeId)
    {
        if (pin.Kind == PinKind.Ecu)
            return pin.ProgramType == typeId
                ? (long)PlanetRules.EcuMaxOutput(pin.QtyPerCycle, pin.CycleTime, Catalog.Type(pin.TypeId).Attr(PlanetAttr.EcuNoiseFactor))
                : null;
        return pin.Products.TryGetValue(typeId, out var quantity) ? quantity : null;
    }

    /// <summary>RemoveRoute</summary>
    public void RemoveRoute(long routeId)
    {
        if (!Routes.Remove(routeId)) throw new PlanetRefusal("RouteDoesNotExist");
    }

    /// <summary>SetSchematic (ProcessPin.InstallSchematic, SetSchematic, StimulateIdlePin, then the obsolete routes go).</summary>
    public void SetSchematic(long pinId, int schematicId) => SetSchematic(pinId, schematicId, removeObsoleteRoutes: true);

    private void SetSchematic(long pinId, int schematicId, bool removeObsoleteRoutes)
    {
        var pin = PinOf(pinId);
        if (pin.Kind != PinKind.Processor) throw new PlanetRefusal("CannotAssignSchematicToPinType");
        var s = Catalog.Schematic(schematicId) ?? throw new PlanetRefusal("InvalidSchematic");
        if (!s.PinTypes.Contains(pin.TypeId)) throw new PlanetRefusal("CannotAssignSchematicToPinType");
        pin.Demands.Clear();
        pin.Products.Clear();
        foreach (var (type, qty) in s.Inputs) pin.Demands[type] = qty;
        foreach (var (type, qty) in s.Outputs) pin.Products[type] = qty;
        pin.SchematicId = schematicId;
        pin.ProcessCycle = (long)(s.CycleSeconds * PlanetRules.Sec);
        var kept = pin.Contents.Where(kv => pin.Demands.ContainsKey(kv.Key))
            .ToDictionary(kv => kv.Key, kv => Math.Min(kv.Value, pin.Demands[kv.Key]));
        pin.Contents.Clear();
        foreach (var kv in kept) pin.Contents[kv.Key] = kv.Value;
        pin.State = 0;
        StimulateIdle(pin);
        if (removeObsoleteRoutes) RemoveObsoleteSchematicRoutes(pin);
    }

    private void RemoveObsoleteSchematicRoutes(Pin pin)
    {
        foreach (var route in Routes.Values.ToList())
        {
            if (route.Source == pin.Id && !pin.Products.ContainsKey(route.TypeId)) RemoveRoute(route.Id);
            else if (route.Destination == pin.Id && !pin.Demands.ContainsKey(route.TypeId)) RemoveRoute(route.Id);
        }
    }

    public long UpgradeCommandCenter(long pinId, int level, ColonyContext ctx)
    {
        var pin = PinOf(pinId);
        if (pin.Kind != PinKind.CommandCenter) throw new PlanetRefusal("CanOnlyLaunchFromCommandCenters");
        if (level <= Level) throw new PlanetRefusal("CannotDowngradeCommandCenter");
        if (level > PlanetRules.CommandCenterMaxLevel) throw new PlanetRefusal("CannotUpgradeCommandCenterAboveMax");
        if (level > ctx.CommandCenterSkill) throw new PlanetRefusal("CantUpgradeCommandCenterSkillRequired", null, ("skillName", 2505), ("requestedLevel", level), ("currentLevel", ctx.CommandCenterSkill));
        var cost = PlanetRules.UpgradeCost(Level, level);
        Level = level;
        return cost;
    }

    private double AreaOfInfluence(Pin ecu) => Catalog.Type(ecu.TypeId).Attr(PlanetAttr.EcuAreaOfInfluence);

    private void CheckHeadPosition(Pin ecu, double latitude, double longitude)
    {
        if (latitude < 0 || latitude > Math.PI) throw new PlanetRefusal("InvalidHeadPosition");
        if (longitude < 0 || longitude > 2 * Math.PI) throw new PlanetRefusal("InvalidHeadPosition");
        var angle = new SurfacePoint(Radius, ecu.Longitude, ecu.Latitude).AngleTo(new SurfacePoint(Radius, longitude, latitude));
        if (angle > AreaOfInfluence(ecu)) throw new PlanetRefusal("CannotPlaceHeadTooFarAway", null, ("maxDist", FormattableString.Invariant($"{AreaOfInfluence(ecu) * Radius / 1000:N0} km")));
    }

    /// <summary>AddExtractorHead (baseColony.ValidateAddExtractorHead). Heads are kept sorted by id.</summary>
    public void AddExtractorHead(long pinId, int headId, double latitude, double longitude)
    {
        var ecu = EcuOf(pinId);
        if (ecu.Heads.Any(h => h.Id == headId)) throw new PlanetRefusal("CannotAddHeadAlreadyExists");
        if (ecu.Heads.Count >= PlanetRules.EcuMaxHeads) throw new PlanetRefusal("CannotPlaceHeadLimitReached");
        if (IsActive(ecu)) throw new PlanetRefusal("PinProgramActive");
        var cpuDelta = PinCpuUsage(ecu, ecu.Heads.Count + 1) - PinCpuUsage(ecu);
        var powerDelta = PinPowerUsage(ecu, ecu.Heads.Count + 1) - PinPowerUsage(ecu);
        if (cpuDelta + CpuUsage > CpuSupply) throw new PlanetRefusal("CannotAddToColonyCPUUsageExceeded", "ExtractorHead", ("typeName", "Extractor Head"));
        if (powerDelta + PowerUsage > PowerSupply) throw new PlanetRefusal("CannotAddToColonyPowerUsageExceeded", "ExtractorHead", ("typeName", "Extractor Head"));
        CheckHeadPosition(ecu, latitude, longitude);
        ecu.Heads.Add(new Head(headId, latitude, longitude));
        ecu.Heads.Sort((x, y) => x.Id.CompareTo(y.Id));
    }

    /// <summary>The lowest head id not taken (ECU_MAX_HEADS ids).</summary>
    public int NextHeadId(long pinId)
    {
        var ecu = EcuOf(pinId);
        for (var i = 0; i < PlanetRules.EcuMaxHeads; i++)
            if (ecu.Heads.All(h => h.Id != i)) return i;
        throw new PlanetRefusal("CannotInstallMoreExtractors");
    }

    public void KillExtractorHead(long pinId, int headId)
    {
        var ecu = EcuOf(pinId);
        if (ecu.Heads.All(h => h.Id != headId)) throw new PlanetRefusal("CannotRemoveHeadNotPresent");
        if (IsActive(ecu)) throw new PlanetRefusal("PinProgramActive");
        ecu.Heads.RemoveAll(h => h.Id == headId);
    }

    public void MoveExtractorHead(long pinId, int headId, double latitude, double longitude)
    {
        var ecu = EcuOf(pinId);
        var index = ecu.Heads.FindIndex(h => h.Id == headId);
        if (index < 0) throw new PlanetRefusal("CannotMoveHeadNotPresent");
        CheckHeadPosition(ecu, latitude, longitude);
        ecu.Heads[index] = new Head(headId, latitude, longitude);
    }

    /// <summary>
    /// GetProgramResultInfo: the amount a program distributes per cycle, its cycle time and its number of cycles, for the heads
    /// given, against the other programs of the same resource on this colony.
    /// </summary>
    public ProgramMath.Result ProgramResult(long pinId, int resourceTypeId, IReadOnlyList<Head> heads, double headRadius)
    {
        var ecu = EcuOf(pinId);
        return CalculateProgram(Catalog, Field, PlanetId, ecu, resourceTypeId, heads, headRadius, ProgramsForOverlap(Pins.Values));
    }

    /// <summary>Quotes a program from the saved ECU data without advancing the colony simulation.</summary>
    public static ProgramMath.Result ProgramResult(PlanetCatalog catalog, IResourceField field, long planetId,
        IReadOnlyList<Pin> pins, long pinId, int resourceTypeId, IReadOnlyList<Head> heads, double headRadius)
    {
        var ecu = pins.FirstOrDefault(pin => pin.Id == pinId) ?? throw new PlanetRefusal("PinDoesNotExist");
        if (ecu.Kind != PinKind.Ecu) throw new PlanetRefusal("PinDoesNotHaveHeads");
        return CalculateProgram(catalog, field, planetId, ecu, resourceTypeId, heads, headRadius, ProgramsForOverlap(pins));
    }

    private readonly record struct ProgramOverlap(long PinId, int Type, double Radius, IReadOnlyList<Head> Heads);

    private static IEnumerable<ProgramOverlap> ProgramsForOverlap(IEnumerable<Pin> pins, bool copyHeads = false) =>
        pins.Where(p => p.Kind == PinKind.Ecu && p.ProgramType is not null && p.QtyPerCycle > 0)
            .Select(p => new ProgramOverlap(p.Id, p.ProgramType!.Value, p.HeadRadius > 0 ? p.HeadRadius : 0.01,
                copyHeads ? p.Heads.ToArray() : p.Heads));

    private static ProgramMath.Result CalculateProgram(PlanetCatalog catalog, IResourceField field, long planetId,
        Pin ecu, int resourceTypeId, IReadOnlyList<Head> heads, double headRadius, IEnumerable<ProgramOverlap> programs)
    {
        var t = catalog.Type(ecu.TypeId);
        var others = programs.Where(p => p.PinId != ecu.Id && p.Type == resourceTypeId)
            .Select(p => (p.Radius, p.Heads)).ToArray();
        return ProgramMath.Create(planetId, resourceTypeId, heads, headRadius, t.Attr(PlanetAttr.EcuOverlapFactor),
            t.Attr(PlanetAttr.EcuMaxVolume), field, others);
    }

    /// <summary>
    /// InstallProgram (clientPlanet.InstallProgram). A null type clears the program. A program that replaces another
    /// re-creates the routes of the commodity from the output it now makes (the client's own rerouting).
    /// </summary>
    public void InstallProgram(long pinId, int? typeId, double headRadius) =>
        InstallProgram(pinId, typeId, headRadius, checkCooldown: true);

    private void InstallProgram(long pinId, int? typeId, double headRadius, bool checkCooldown)
    {
        var ecu = EcuOf(pinId);
        // a program is refused until its install cooldown ends, for a change and for a stop alike (ecuPin.CanInstallProgram)
        if (checkCooldown && ecu.ProgramType is not null && ecu.ExpiryTime > CurrentSimTime &&
            ecu.InstallTime + PlanetRules.ProgramInstallCooldown is { } ready && ready > CurrentSimTime)
            throw new PlanetRefusal("CantInstallProgramNeedsCooldown", null, ("ecu", ecu.TypeId),
                ("timeDiff", FormattableString.Invariant($"{Math.Ceiling(TimeSpan.FromTicks(ready - CurrentSimTime).TotalSeconds)} seconds")));
        if (ecu.Heads.Count < 1) typeId = null;
        if (!double.IsFinite(headRadius) || headRadius < PlanetRules.RadiusMin || headRadius > PlanetRules.RadiusMax) throw new PlanetRefusal("InvalidProgramRadius");

        long qtyToDistribute = 0;
        long cycle = 0;
        int numCycles = 0;
        if (typeId is { } type)
        {
            var result = ProgramResult(pinId, type, ecu.Heads, headRadius);
            if (result.MaxValue <= 0) return;
            (qtyToDistribute, cycle, numCycles) = (result.MaxValue, result.CycleTime, result.NumCycles);
        }
        var qtyToRoute = typeId is null ? 0 : (long)PlanetRules.EcuMaxOutput(qtyToDistribute, cycle, Catalog.Type(ecu.TypeId).Attr(PlanetAttr.EcuNoiseFactor));
        var routes = Routes.Values.Where(r => r.Source == pinId).OrderBy(r => r.Id).ToList();

        if (typeId is null)
        {
            ClearProgram(ecu);
            return;
        }
        var storageRouteQty = new List<(long Id, long Qty)>();
        var processRouteQty = new List<(long Id, long Qty)>();
        var pathsByID = new Dictionary<long, IReadOnlyList<long>>();
        long formerQtyToStorage = 0;
        foreach (var route in routes)
        {
            if (typeId != route.TypeId)
            {
                RemoveRoute(route.Id);
                continue;
            }
            if (!Pins.TryGetValue(route.Destination, out var dest)) continue;
            if (!IsStorageLike(dest) && !IsConsumer(dest)) continue;
            pathsByID[route.Id] = route.Path;
            if (IsStorageLike(dest))
            {
                storageRouteQty.Add((route.Id, route.Quantity));
                formerQtyToStorage += route.Quantity;
            }
            else processRouteQty.Add((route.Id, route.Quantity));
            RemoveRoute(route.Id);
        }

        InstallProgramOn(ecu, type: typeId.Value, headRadius, qtyToDistribute, cycle, numCycles);
        if (Field is ResourceDepletion depletion)
            depletion.Record(ecu, Catalog.Type(ecu.TypeId));
        if (processRouteQty.Count + storageRouteQty.Count == 0) return;

        foreach (var (routeId, formerQty) in processRouteQty)
        {
            var amount = formerQty;
            if (qtyToRoute <= 0) break;
            if (qtyToRoute < formerQty) amount = qtyToRoute;
            var path = pathsByID[routeId];
            if (TryCreateRoute(path, typeId.Value, amount)) qtyToRoute -= amount;
        }

        var storageTotalLeft = qtyToRoute;
        if (formerQtyToStorage > 0)
        {
            double qtyRemainder = 0.0;
            foreach (var (routeId, formerQty) in storageRouteQty)
            {
                if (qtyToRoute <= 0) break;
                var floatAmount = (double)formerQty / formerQtyToStorage * storageTotalLeft;
                var amount = (long)PlanetRules.PyRound(floatAmount);
                qtyRemainder += floatAmount - amount;
                amount += (long)PlanetRules.PyRound(qtyRemainder);
                var path = pathsByID[routeId];
                amount = RoutableQuantity(path, typeId.Value, amount, cycle);
                qtyRemainder -= PlanetRules.PyRound(qtyRemainder);
                if (TryCreateRoute(path, typeId.Value, amount)) qtyToRoute -= amount;
            }
        }
    }

    private bool TryCreateRoute(IReadOnlyList<long> path, int typeId, long amount)
    {
        try
        {
            CreateRoute(NewRouteId(), path, typeId, amount);
            return true;
        }
        catch (PlanetRefusal)
        {
            return false;
        }
    }

    internal static void ClearProgram(Pin ecu)
    {
        ecu.ProgramType = null;
        ecu.QtyPerCycle = 0;
        ecu.ExpiryTime = null;
        ecu.InstallTime = null;
        ecu.CycleTime = 0;
        ecu.State = 0;
    }

    /// <summary>
    /// GMAddCommodity (the client's processor container, shown to ROLE_GML only): the pin takes what its own rules accept
    /// (<c>CanAccept</c>: the free volume of storage or the demand of a processor). Nothing taken is refused.
    /// </summary>
    public void GmAddCommodity(long pinId, int typeId, long quantity)
    {
        var pin = PinOf(pinId);
        if (!Catalog.Exists(typeId) || quantity <= 0) throw new PlanetRefusal("InvalidCommand");
        var added = CanAccept(pin, typeId, quantity);
        if (added <= 0) throw new PlanetRefusal("CannotImportCapacityExceeded");
        pin.Contents[typeId] = pin.Contents.GetValueOrDefault(typeId) + added;
    }

    /// <summary>
    /// GMConvertCommandCenter (the client's pin menu, ROLE_GML only): the command center becomes the command center type of this
    /// planet's type. The SDE gives each command center type its planet type (the planetRestriction attribute), the same rule the
    /// placement check uses. A planet type with no such command center is refused.
    /// </summary>
    public void GmConvertCommandCenter(long pinId)
    {
        var pin = PinOf(pinId);
        if (pin.Kind != PinKind.CommandCenter) throw new PlanetRefusal("InvalidPinType");
        var target = Catalog.TypesInGroup(PlanetGroups.CommandCenter)
            .FirstOrDefault(t => t.HasAttr(PlanetAttr.PlanetRestriction) && (int)t.Attr(PlanetAttr.PlanetRestriction) == PlanetTypeId)
            ?? throw new PlanetRefusal("InvalidPinType");
        pin.TypeId = target.TypeId;
    }

    /// <summary>
    /// GMForceInstallProgram (the client's GM deposit designer, clientPlanet.GMInstallProgram): the program starts now with the given cycle,
    /// output and lifetime. No head, install cooldown or resource check applies; routes of another commodity from this unit are removed.
    /// </summary>
    public void GmForceInstallProgram(long pinId, int typeId, long cycleTime, long lifetimeTicks, long qtyPerCycle, double headRadius)
    {
        var ecu = EcuOf(pinId);
        if (cycleTime <= 0 || lifetimeTicks <= 0 || qtyPerCycle < 0 || headRadius <= 0) throw new PlanetRefusal("InvalidCommand");
        foreach (var route in Routes.Values.Where(r => r.Source == pinId && r.TypeId != typeId).OrderBy(r => r.Id).ToList()) RemoveRoute(route.Id);
        InstallProgramOn(ecu, typeId, headRadius, qtyPerCycle, cycleTime, 0);
        ecu.ExpiryTime = CurrentSimTime + lifetimeTicks;
    }

    private void InstallProgramOn(Pin ecu, int type, double headRadius, long qtyPerCycle, long cycle, int numCycles)
    {
        var start = CurrentSimTime;
        ecu.ProgramType = type;
        ecu.QtyPerCycle = qtyPerCycle;
        ecu.CycleTime = cycle;
        ecu.ExpiryTime = start + cycle * numCycles;
        ecu.HeadRadius = headRadius;
        ecu.State = 1;
        ecu.LastRunTime = start;
        ecu.InstallTime = start;
        Schedule(ecu);
    }

    /// <summary>FindRoutableQuantityOfResource (clientPlanet.py:611): what the path's narrowest link can carry at this cycle.</summary>
    private long RoutableQuantity(IReadOnlyList<long> path, int typeId, long quantity, long cycle)
    {
        double? minimum = null;
        for (var i = 1; i < path.Count; i++)
        {
            var link = Links[Ordered(path[i - 1], path[i])];
            var available = LinkBandwidth(link) - LinkBandwidthUsage(link);
            if (minimum is null || available < minimum) minimum = available;
        }
        var volume = Catalog.Type(typeId).Volume;
        var required = PlanetRules.Bandwidth(volume * quantity, cycle);
        if (minimum is not null && required > minimum)
            quantity = (long)(minimum.Value * cycle / (PlanetRules.Hour * volume));
        return quantity;
    }

    /// <summary>
    /// UserLaunchCommodities: takes the commodities out of the command center and records the launch. Returns the launch time.
    /// </summary>
    public long Launch(long commandPinId, IReadOnlyDictionary<int, long> commodities)
    {
        var pin = PinOf(commandPinId);
        if (pin.Kind != PinKind.CommandCenter) throw new PlanetRefusal("CanOnlyLaunchFromCommandCenters");
        if (commodities.Count < 1) throw new PlanetRefusal("PleaseSelectCommoditiesToLaunch");
        if (pin.LastLaunchTime is { } last && last + PlanetRules.LaunchCooldown > CurrentSimTime)
            throw new PlanetRefusal("CannotLaunchCommandPinNotReady");
        foreach (var (type, quantity) in commodities)
        {
            if (quantity < 1) throw new PlanetRefusal("PleaseSelectCommoditiesToLaunch");
            if (pin.Contents.GetValueOrDefault(type) < quantity) throw new PlanetRefusal("CannotLaunchCommoditiesNotFound");
        }
        foreach (var (type, qty) in commodities) RemoveCommodity(pin, type, qty);
        pin.LastLaunchTime = CurrentSimTime;
        return CurrentSimTime;
    }

    /// <summary>
    /// UserTransferCommodities (expedited): moves from a storage pin at the end of the path, at once, and locks the source for the
    /// transfer time. Returns (time, the source's next time).
    /// </summary>
    public (long SimTime, long SourceRunTime) ExpeditedTransfer(IReadOnlyList<long> path, IReadOnlyDictionary<int, long> commodities)
    {
        if (path.Count < 2) throw new PlanetRefusal("CreateRouteTooShort");
        if (commodities.Count < 1) throw new PlanetRefusal("CreateRouteWithoutCommodities");
        var source = PinOf(path[0]);
        var dest = PinOf(path[^1]);
        if (!IsStorageLike(source)) throw new PlanetRefusal("RouteFailedValidationExpeditedSourceNotStorage");
        foreach (var (type, qty) in commodities)
        {
            if (!source.Contents.TryGetValue(type, out var have)) throw new PlanetRefusal("RouteFailedValidationExpeditedSourceLacksCommodity", null, ("typeName", type));
            if (qty > have) throw new PlanetRefusal("RouteFailedValidationExpeditedSourceLacksCommodityQty", null, ("typeName", type), ("qty", qty));
            if (CanAccept(dest, type, qty) < 1) throw new PlanetRefusal("RouteFailedValidationExpeditedDestinationCannotAccept", null, ("typeName", type));
        }
        double? minimum = null;
        for (var i = 1; i < path.Count; i++)
        {
            if (!Links.TryGetValue(Ordered(path[i - 1], path[i]), out var link)) throw new PlanetRefusal("RouteFailedValidationLinkDoesNotExist");
            var total = LinkBandwidth(link);
            if (minimum is null || total < minimum) minimum = total;
        }
        if (minimum is null || minimum < 0) throw new PlanetRefusal("RouteFailedValidationNoBandwidthAvailable");
        if (source.LastRunTime is { } next && next > CurrentSimTime) throw new PlanetRefusal("RouteFailedValidationExpeditedSourceNotReady");

        var runTime = CurrentSimTime;
        var moved = new Dictionary<int, long>();
        foreach (var (type, qty) in commodities)
        {
            var amount = Math.Min(source.Contents[type], qty);
            if (amount < 1) continue;
            moved[type] = AddCommodity(dest, type, amount);
        }
        foreach (var (type, amount) in moved) RemoveCommodity(source, type, amount);
        var volume = moved.Sum(kv => Catalog.Type(kv.Key).Volume * kv.Value);
        source.LastRunTime = runTime + PlanetRules.ExpeditedTransferTime(minimum.Value, volume);
        StimulateIdle(dest);
        return (runTime, source.LastRunTime.Value);
    }

    // ----- customs: the launchpad's side of an import or export -----

    /// <summary>A launchpad takes a commodity from a customs office; the volume must fit (spaceportPin.CanImportCommodities).</summary>
    public void ImportToLaunchpad(long pinId, int typeId, long quantity)
    {
        var pad = PinOf(pinId);
        if (pad.Kind != PinKind.Launchpad) throw new PlanetRefusal("CannotImportEndpointNotFound");
        if (quantity < 1) throw new PlanetRefusal("PleaseSelectCommoditiesToImport");
        if (CanAccept(pad, typeId, quantity) != quantity) throw new PlanetRefusal("CannotImportCapacityExceeded");
        pad.Contents[typeId] = pad.Contents.GetValueOrDefault(typeId) + quantity;
    }

    /// <summary>Delivers newly available imports through the existing routes after both sides of the customs transfer.</summary>
    public void RouteLaunchpadImports(long pinId, IReadOnlyDictionary<int, long> imported)
    {
        if (imported.Count == 0) return;
        foreach (var route in Routes.Values.Where(route => route.Source == pinId && imported.ContainsKey(route.TypeId))
                     .OrderBy(route => route.Id))
            OnRouteCreated(route);
    }

    /// <summary>A launchpad gives a commodity to a customs office; the launchpad must hold it.</summary>
    public void ExportFromLaunchpad(long pinId, int typeId, long quantity)
    {
        var pad = PinOf(pinId);
        if (pad.Kind != PinKind.Launchpad) throw new PlanetRefusal("CannotImportEndpointNotFound");
        if (quantity < 1 || pad.Contents.GetValueOrDefault(typeId) < quantity) throw new PlanetRefusal("RouteFailedValidationExpeditedSourceLacksCommodityQty", null, ("typeName", typeId), ("qty", quantity));
        RemoveCommodity(pad, typeId, quantity);
    }

    /// <summary>Route removal of a pin's routes, for an abandoned colony's or a removed pin's links (exposed for tests).</summary>
    public IReadOnlyList<Route> RoutesFrom(long pinId) => Routes.Values.Where(r => r.Source == pinId).OrderBy(r => r.Id).ToList();

    /// <summary>The resource type of the active program of a pin, or null.</summary>
    public int? ProgramOf(long pinId) => Pins.TryGetValue(pinId, out var p) ? p.ProgramType : null;

    /// <summary>The volume a commodity list takes (planetCommon.GetCommodityTotalVolume).</summary>
    public double VolumeOf(IReadOnlyDictionary<int, long> commodities) => commodities.Sum(kv => Catalog.Type(kv.Key).Volume * kv.Value);

    private bool TryGetCommandCenterCount(out int count)
    {
        count = Pins.Values.Count(p => p.Kind == PinKind.CommandCenter);
        return count > 0;
    }
}
