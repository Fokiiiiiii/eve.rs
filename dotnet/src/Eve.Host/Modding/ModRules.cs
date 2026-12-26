using Eve.Modding;

namespace Eve.Host.Modding;

internal sealed partial class ModContext
{
    void IModRules.Multiply(ModRule rule, decimal factor)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(factor);
        Rules.Multiply(rule, (_, _) => factor);
    }

    void IModRules.Multiply(ModRule rule, Func<long, int, decimal> factor)
    {
        ArgumentNullException.ThrowIfNull(factor);
        if (!Enum.IsDefined(rule))
            throw new ArgumentOutOfRangeException(nameof(rule));
        Registrations.Add(() => _host.Rules.Add(rule, factor, Log));
    }
}

internal sealed class ModRules
{
    private readonly List<(ModRule Rule, Func<long, int, decimal> Factor, IModLog Log)> _rules = [];

    internal void Add(ModRule rule, Func<long, int, decimal> factor, IModLog log) => _rules.Add((rule, factor, log));

    internal decimal Bounty(long character, int system) => Product(ModRule.Bounty, character, system);
    internal decimal Loot(long character, int system) => Product(ModRule.NpcLootQuantity, character, system);

    private decimal Product(ModRule rule, long character, int system)
    {
        var product = 1m;
        foreach (var entry in _rules)
        {
            if (entry.Rule != rule)
                continue;
            try
            {
                var value = entry.Factor(character, system);
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                product *= value;
            }
            catch (Exception error) { entry.Log.Error($"ignored invalid {rule} factor", error); }
        }
        return product;
    }
}
