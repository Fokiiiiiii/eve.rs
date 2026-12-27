using Eve.Dogma;
using Eve.Marshal;
using Eve.Ships;

namespace Eve.Services.Space.Scanning;

internal sealed record ProbeBonusSources(double Modules = 0, double Ship = 0, double Skills = 0, double Implants = 0, double Boosters = 0)
{
    public PyDict ToWire() => Py.Dict(
        ("modules", new PyReal(Modules)), ("ship", new PyReal(Ship)), ("skills", new PyReal(Skills)),
        ("implants", new PyReal(Implants)), ("boosters", new PyReal(Boosters)));
}

internal sealed record ProbeScanBonuses(ProbeBonusSources Strength, ProbeBonusSources Deviation, ProbeBonusSources Duration)
{
    private static readonly ProbeBonusSources Zero = new();
    public static ProbeScanBonuses Empty { get; } = new(Zero, Zero, Zero);

    public PyDict ToWire() => Py.Dict(("strength", Strength.ToWire()), ("deviation", Deviation.ToWire()), ("duration", Duration.ToWire()));
}

/// <summary>Effective attributes for one launched probe type, using the pilot's current fitting and augmentations.</summary>
internal sealed record ProbeScanProfile(double Strength, double DeviationAu, long DurationMs, ProbeScanBonuses Bonuses)
{
    private const int StrengthAttribute = 1371, DeviationAttribute = 1372, DurationAttribute = 73;
    private const int DurationBonus = 66, Astrometrics = 3412, AstrometricAcquisition = 25811;
    private const int SubsystemCategory = 32;
    private const long LaunchedCharge = -1;

    public static ProbeScanProfile Read(DogmaStatic statics, TypeDef? probeType, ShipSnapshot? snapshot)
    {
        var baseStrength = probeType?.Attributes.GetValueOrDefault(StrengthAttribute) ?? 0;
        var baseDeviation = probeType?.Attributes.GetValueOrDefault(DeviationAttribute) ?? 0;
        if (snapshot is null)
            return new(baseStrength, baseDeviation, SpaceProbeScans.DefaultDurationMs, ProbeScanBonuses.Empty);

        var world = snapshot.World;
        bool IsLauncher(DogmaItem item) => statics.Type(item.TypeId)?.GroupId == CharacterShips.ScanProbeLauncherGroup;
        var launcher = snapshot.Fitted.OrderBy(item => item.Id).Select(item => world.Item(item.Id))
            .FirstOrDefault(item => item is { State: >= ItemState.Online } && IsLauncher(item));
        bool Applies(DogmaItem item) => !IsLauncher(item) || item.Id == launcher?.Id;
        bool IsShip(DogmaItem item) => item.Id == world.ShipId || statics.Type(item.TypeId)?.CategoryId == SubsystemCategory;
        bool IsSkill(DogmaItem item) => item.LocationId == world.CharacterId && item.FlagId == ShipSnapshot.SkillFlag;
        bool IsImplant(DogmaItem item) => item.LocationId == world.CharacterId && item.FlagId == PilotAugmentations.ImplantFlag;
        bool IsBooster(DogmaItem item) => item.LocationId == world.CharacterId && item.FlagId == PilotAugmentations.BoosterFlag;
        bool IsModule(DogmaItem item) => Applies(item) && item.LocationId == world.ShipId && !IsShip(item);

        double Percent(long itemId, int attribute, double basis, Predicate<DogmaItem> source) =>
            (world.GetWithModifiersFrom(itemId, attribute, source) / basis - 1) * 100;

        ProbeBonusSources Breakdown(long itemId, int attribute, double basis) => basis > 0
            ? new(Percent(itemId, attribute, basis, IsModule), Percent(itemId, attribute, basis, IsShip),
                Percent(itemId, attribute, basis, IsSkill), Percent(itemId, attribute, basis, IsImplant),
                Percent(itemId, attribute, basis, IsBooster))
            : new();

        // The probe stack can be exhausted or another charge can be loaded by the time Analyze is pressed.
        if (probeType is not null)
            world.Add(new DogmaItem(LaunchedCharge, probeType.TypeId, world.CharacterId, world.ShipId, launcher?.FlagId ?? 0));
        try
        {
            var strength = probeType is null ? 0 : world.GetWithModifiersFrom(LaunchedCharge, StrengthAttribute, Applies);
            var deviation = probeType is null ? 0 : world.GetWithModifiersFrom(LaunchedCharge, DeviationAttribute, Applies);
            var duration = (double)SpaceProbeScans.DefaultDurationMs;
            ProbeBonusSources durationBonuses;
            var baseDuration = launcher is null ? 0 : statics.Type(launcher.TypeId)?.Attributes.GetValueOrDefault(DurationAttribute) ?? 0;
            if (launcher is not null && baseDuration > 0)
            {
                duration = world.Get(launcher.Id, DurationAttribute);
                durationBonuses = Breakdown(launcher.Id, DurationAttribute, baseDuration);
            }
            else
            {
                var skillFactor = 1.0;
                foreach (var skill in snapshot.Skills.Where(skill => skill.TypeId is Astrometrics or AstrometricAcquisition))
                {
                    var bonus = statics.Type(skill.TypeId)?.Attributes.GetValueOrDefault(DurationBonus) ?? 0;
                    skillFactor *= ProbeScanMath.DurationFactor(bonus, skill.Level);
                }
                duration *= skillFactor;
                durationBonuses = new(Skills: (skillFactor - 1) * 100);
            }
            var bonuses = new ProbeScanBonuses(Breakdown(LaunchedCharge, StrengthAttribute, baseStrength),
                Breakdown(LaunchedCharge, DeviationAttribute, baseDeviation), durationBonuses);
            return new(strength, deviation, Math.Max(1, (long)Math.Round(duration)), bonuses);
        }
        finally
        {
            if (probeType is not null)
                world.Remove(LaunchedCharge);
        }
    }
}
