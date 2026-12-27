// Port of EVE.js server/src/services/market/marketRules.js (828823a), ADR 0009.
// Double arithmetic and operation order here are the external fee contract; settlement uses decimal cents.
using System.Globalization;

namespace Eve.Market;

public sealed record MarketSkillLevels(int Trade = 0, int Retail = 0, int Broker = 0, int Visibility = 0,
    int Daytrading = 0, int Wholesale = 0, int Margin = 0, int Marketing = 0, int Procurement = 0,
    int Accounting = 0, int Tycoon = 0);
public sealed record MarketLimits(int Count, double TransactionTaxRate, int SellRange, int BuyRange, int Visibility, int ModifyRange);
public sealed record MarketContext(double BrokerCommissionRate, double SccSurchargeRate, double ModificationFeeDiscount, MarketLimits Limits);
public sealed record FeeInfo(double Amount, double RawPercentage, bool UsingMinimumValue);

public static class MarketRules
{
    public const double MaximumOrderPrice = 9223372036854.0;
    public const int RangeStation = -1;
    public const int RangeSolarSystem = 0;
    // Existing ESI imports store four jumps with this sentinel.
    public const int RangeEsiFourJumps = -4;
    public const int RangeRegion = 32767;


    public const double SalesTaxPercent = 7.5;

    public const double ModificationDiscountPerLevel = 0.06;
    /// <summary>A modification waits this long after the later of the order's issue and its last modification (CCP-BR; the client's mktModificationDelay = 300).</summary>
    public const long ModificationDelayMs = 300_000;
    /// <summary>Order prices have at most this many significant figures (CCP-BR; the client's marketutil/ticks.py TICK_SIGNIFICANT_FIGURES = 4).</summary>
    public const int PriceSignificantFigures = 4;

    /// <summary>
    /// A legal order price: positive, at most two decimals and at most four significant figures (the client's ticks.is_tick). Counted on the
    /// price in cents with its trailing zeros removed: 1234.00 is a tick, 1234.50 and 12345 are not.
    /// </summary>
    public static bool IsTick(decimal price)
    {
        if (price <= 0 || price > (decimal)MaximumOrderPrice) return false;
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents)) return false;
        var digits = decimal.Truncate(cents).ToString(CultureInfo.InvariantCulture).TrimEnd('0');
        return digits.Length <= PriceSignificantFigures;
    }

    public static bool IsAllowedDuration(int days) => days is 0 or 1 or 3 or 7 or 14 or 30 or 90;
    public static bool IsAllowedBuyRange(int range) => range is -1 or 0 or 1 or 2 or 3 or 4 or 5 or 10 or 20 or 30 or 40 or RangeRegion;
    private static int Skill(int level) => Math.Clamp(level, 0, 5);
    private static int RangeOf(int level) => Skill(level) switch { 0 => -1, 1 => 0, 2 => 5, 3 => 10, 4 => 20, _ => RangeRegion };

    /// <summary>JavaScript Math.round, including negative half values and its non-finite fallback.</summary>
    public static double RoundIsk(double amount)
    {
        if (!double.IsFinite(amount)) return 0;
        var cents = amount * 100;
        var whole = Math.Floor(cents);
        // Adding 0.5 to an already integral cent can change it once a double is spaced one cent apart.
        return (cents - whole >= 0.5 ? whole + 1 : whole) / 100;
    }

    /// <summary>Bring a cent-rounded quote into the wallet without losing digits to the 15-digit double-to-decimal cast.</summary>
    public static decimal ToWalletAmount(double roundedIsk) =>
        Math.Abs(roundedIsk) < 10_000_000_000_000d
            ? (decimal)roundedIsk
            : decimal.Parse(roundedIsk.ToString("F2", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    public static MarketContext Context(MarketSkillLevels skills, bool isStation, double factionStanding = 0,
        double corpStanding = 0, int warFaction = 0, int solarSystem = 0, int factionWarfareUpgradeLevel = 0,
        long stationId = 0)
    {
        // Amarr VIII (Oris) halves the commission before warfare and standing adjustments, and halves sales tax.
        var stationModifier = isStation && stationId == 60008494 ? 0.5 : 1.0;
        var broker = 3.0 / 100;
        if (isStation)
            broker -= Skill(skills.Broker) * 0.3 / 100;
        broker *= stationModifier;
        // The factional warfare system upgrade cuts the commission 10 percent per level, before the standing discounts (the client's
        // facwarCommon.GetAdjustedFeePercentage in marketutil/brokerFee.py).
        broker *= 1 - 0.1 * factionWarfareUpgradeLevel;
        if (isStation)
            broker -= factionStanding * 0.0003 + corpStanding * 0.0002;
        var tax = SalesTaxPercent / 100;
        tax *= 1 - Skill(skills.Accounting) * 0.11;
        tax *= 1 - (solarSystem == 30100000 && warFaction is 500010 or 500011 ? 0.5 : 0);
        tax *= stationModifier;
        return new MarketContext(broker, isStation ? 0 : 0.5 / 100, 0.5 + ModificationDiscountPerLevel * Skill(skills.Margin),
            new MarketLimits(5 + Skill(skills.Trade) * 4 + Skill(skills.Retail) * 8
                + Skill(skills.Wholesale) * 16 + Skill(skills.Tycoon) * 32, tax,
                RangeOf(skills.Marketing), RangeOf(skills.Procurement), RangeOf(skills.Visibility), RangeOf(skills.Daytrading)));
    }


    public static MarketContext StructureContext(MarketSkillLevels skills, double? configuredBrokerPercent,
        int factionWarfareUpgradeLevel = 0, int warFaction = 0, int solarSystem = 0)
    {
        var percent = configuredBrokerPercent is { } configured && double.IsFinite(configured)
            ? Math.Clamp(configured, 0, 11.5)
            : 1.0;
        var context = Context(skills, false, warFaction: warFaction, solarSystem: solarSystem,
            factionWarfareUpgradeLevel: factionWarfareUpgradeLevel);
        return context with { BrokerCommissionRate = percent / 100.0 * (1 - 0.1 * factionWarfareUpgradeLevel) };
    }

    public static FeeInfo BrokerFee(MarketContext context, double? oldAmount, double newAmount)
    {
        newAmount = RoundIsk(newAmount);
        if (newAmount < 0)
        {
            return new FeeInfo(0, context.BrokerCommissionRate, false);
        }
        var fee = 0.0;
        var modification = 0.0;
        if (oldAmount is null)
        {
            fee = newAmount * context.BrokerCommissionRate;
        }
        else
        {
            modification = newAmount * context.BrokerCommissionRate * (1 - context.ModificationFeeDiscount);
            if (newAmount > RoundIsk(oldAmount.Value))
            {
                fee = (newAmount - RoundIsk(oldAmount.Value)) * context.BrokerCommissionRate;
            }
        }
        // marketutil/brokerFee.py selects the minimum label before rounding the charge to wallet cents.
        var total = fee + modification;
        return new FeeInfo(total <= 100 ? 100 : RoundIsk(total), context.BrokerCommissionRate, total <= 100);
    }

    public static FeeInfo SccSurcharge(MarketContext context, double? oldAmount, double newAmount)
    {
        newAmount = RoundIsk(newAmount);
        var rate = context.SccSurchargeRate;
        if (newAmount < 0 || rate <= 0)
        {
            return new FeeInfo(0, rate, false);
        }
        var fee = 0.0;
        var modification = 0.0;
        if (oldAmount is null)
        {
            fee = newAmount * rate;
        }
        else
        {
            modification = newAmount * rate * (1 - context.ModificationFeeDiscount);
            if (newAmount > RoundIsk(oldAmount.Value))
            {
                fee = (newAmount - RoundIsk(oldAmount.Value)) * rate;
            }
        }
        var total = fee + modification;
        return new FeeInfo(total <= 25 ? 25 : RoundIsk(total), rate, total <= 25);
    }

    public static double SalesTax(MarketContext context, double grossAmount)
    {
        grossAmount = RoundIsk(grossAmount);
        return grossAmount > 0 ? RoundIsk(grossAmount * context.Limits.TransactionTaxRate) : 0;
    }


    public static int RangeForClient(int range) => range == RangeEsiFourJumps ? 4 : range;
}
