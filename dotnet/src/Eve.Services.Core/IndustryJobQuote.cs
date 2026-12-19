using Eve.Marshal;

namespace Eve.Services.Core;

public sealed record IndustryJobQuote(long? Cost, long Tax, long Time, IReadOnlyDictionary<int, long>? Materials)
{
    public void Validate(InstallCostParts parts, int seconds, IReadOnlyDictionary<int, long> required)
    {
        // A zero system index is a valid quote and can change before the player installs the job.
        if (Cost is { } quotedCost && quotedCost != parts.Cost)
            throw new IndustryJobUserErrorException(IndustryJobValidationCode.MismatchCost, new PyInt(quotedCost), new PyInt(parts.Cost));
        if (Tax != 0 && Tax != parts.Tax)
            throw new IndustryJobUserErrorException(IndustryJobValidationCode.MismatchTax, new PyInt(Tax), new PyInt(parts.Tax));
        if (Time != 0 && Time != seconds)
            throw new IndustryJobUserErrorException(IndustryJobValidationCode.MismatchTime, new PyReal(Time), new PyReal(seconds));
        if (Materials is not null && (Materials.Count != required.Count ||
            Materials.Any(pair => !required.TryGetValue(pair.Key, out var quantity) || quantity != pair.Value)))
            throw new IndustryJobUserErrorException(IndustryJobValidationCode.MismatchMaterial, Quantities(Materials), Quantities(required));
    }

    private static PyDict Quantities(IReadOnlyDictionary<int, long> quantities) =>
        new([.. quantities.Select(pair => new KeyValuePair<PyValue, PyValue>(new PyInt(pair.Key), new PyInt(pair.Value)))]);
}
