namespace Eve.Planets;

/// <summary>
/// Customs offices of the planets (the import and export of commodities between a launchpad and the customs office). The rates and
/// the tax formula are the client's (eve-logic <c>eve/common/script/planet/entities/spaceportPin.py</c> GetImportTax / GetExportTax, and
/// <c>eveplanet/taxRate.py</c>); the numbers are the SDE's dogma attributes 1638 (importTax), 1639 (exportTax), 1640 (importTaxMultiplier;
/// </summary>
public static class Customs
{
    /// <summary>The office of a planet has the id 1.2e12 + the planet id (the id range of the reference's customs offices, DEVIATIONS 16).</summary>
    public const long OfficeIdBase = 1_200_000_000_000L;
    /// <summary>The planetary customs office type (SDE type 2233 "Customs Office", group 1025 Orbital Infrastructure, category Orbital): the client's office window and planet orbitals read this group.</summary>
    public const int OfficeTypeId = 2233;
    /// <summary>The group of <see cref="OfficeTypeId"/> (the client's groupPlanetaryCustomsOffices).</summary>
    public const int OfficeGroupId = 1025;
    public const int SkyhookTypeId = 81080;
    /// <summary>The office's hangar room in m3 (SDE types.capacity of type 2233).</summary>
    public const double OfficeCapacity = 35_000;
    /// <summary>The radius of the office's ball (SDE types.radius of type 2233).</summary>
    public const double OfficeRadius = 8000;

    /// <summary>
    /// Where a planet's office hangs in its system: two radii above the planet's centre. The place is the server's (the reference's orbit of a
    /// customs office is not in the snapshot); it is outside the planet and stays the same for every visit.
    /// </summary>
    public static double[] OfficePosition(PlanetBody body) => [body.X, body.Y, body.Z + 2 * body.Radius];
    /// <summary>Customs Code Expertise (SDE type 33467): one percent off the high-security rate per level.</summary>
    public const int CustomsCodeExpertise = 33467;
    /// <summary>The security status from which a system is high-security for the rate (EVE: 0.5 displayed; 0.45 rounds to it).</summary>
    public const double HighSecurity = 0.45;

    public const double NpcRateHighSecurity = 0.10;

    public const double NpcRateOutside = 0.17;

    public static long OfficeId(long planetId) => OfficeIdBase + planetId;

    /// <summary>The planet of an office id, or null when the id is not an office id.</summary>
    public static long? PlanetOf(long officeId) =>
        officeId > OfficeIdBase && officeId < OfficeIdBase + 1_000_000_000L ? officeId - OfficeIdBase : null;

    /// <summary>The office rate for a character in a system of this security, with its Customs Code Expertise level.</summary>
    public static double Rate(double security, int customsCodeExpertiseLevel) =>
        security >= HighSecurity ? Math.Max(0, NpcRateHighSecurity - 0.01 * Math.Clamp(customsCodeExpertiseLevel, 0, 5)) : NpcRateOutside;

    /// <summary>The five standing bands used by the V24.01 customs-office tax calculator.</summary>
    public enum StandingTier { Excellent, Good, Neutral, Bad, Terrible }

    public sealed record OwnerTaxRates(
        double Corporation,
        double Alliance,
        double Excellent,
        double Good,
        double Neutral,
        double Bad,
        double Terrible)
    {
        public static OwnerTaxRates Default { get; } = new(0.05, 0.05, 0.05, 0.05, 0.05, 0.05, 0.05);

        public double ForPilot(bool sameCorporation, bool sameAlliance, double standing)
        {
            if (sameCorporation) return Corporation;
            if (sameAlliance) return Alliance;
            return TierRate(standing);
        }

        public double TierRate(double standing) => standing switch
        {
            >= 10 => Excellent,
            >= 5 => Good,
            >= 0 => Neutral,
            >= -5 => Bad,
            _ => Terrible,
        };
    }

    public static double CombinedRate(double npcRate, double ownerRate) => npcRate + ownerRate;

    /// <summary>
    /// The import and export fees of a transfer (spaceportPin.GetImportTax, GetExportTax): sum of quantity x the launchpad's rate x the
    /// commodity's multiplier, times the office rate. Imports use the launchpad's import rate, exports its export rate.
    /// </summary>
    public static (double Import, double Export) Taxes(PlanetCatalog catalog, int launchpadType, IReadOnlyDictionary<int, long> imports,
        IReadOnlyDictionary<int, long> exports, double rate)
    {
        var importRate = catalog.Type(launchpadType).Attr(PlanetAttr.ImportTax);
        return (CommodityTax(catalog, imports, importRate) * rate, ExportTax(catalog, launchpadType, exports, rate));
    }

    public static double ExportTax(PlanetCatalog catalog, int pinType, IReadOnlyDictionary<int, long> commodities, double rate) =>
        CommodityTax(catalog, commodities, catalog.Type(pinType).Attr(PlanetAttr.ExportTax)) * rate;

    private static double CommodityTax(PlanetCatalog catalog, IReadOnlyDictionary<int, long> commodities, double pinRate)
    {
        double total = 0;
        foreach (var (type, qty) in commodities)
            total += qty * pinRate * catalog.Type(type).Attr(PlanetAttr.ImportTaxMultiplier, 1.0);
        return total;
    }

    /// <summary>Rounds the combined bill and owner share, allocating their cents to the two journal references.</summary>
    public static (decimal Import, decimal Export, decimal OwnerImport, decimal OwnerExport) RoundTaxes(
        (double Import, double Export) total, (double Import, double Export) owner)
    {
        static decimal Amount(double value) => value < 10_000_000_000_000d ? (decimal)value
            : decimal.Parse(value.ToString("R", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);

        var bill = Math.Round(Amount(total.Import) + Amount(total.Export), 2);
        var import = Math.Round(Amount(total.Import), 2);
        var export = bill - import;
        var ownerBill = Math.Clamp(Math.Round(Amount(owner.Import) + Amount(owner.Export), 2), 0m, bill);
        var ownerImport = Math.Clamp(Math.Round(Amount(owner.Import), 2),
            Math.Max(0m, ownerBill - export), Math.Min(import, ownerBill));
        return (import, export, ownerImport, ownerBill - ownerImport);
    }
}
