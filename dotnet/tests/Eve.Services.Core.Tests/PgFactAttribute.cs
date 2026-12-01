namespace Eve.Services.Core.Tests;

internal sealed class PgFactAttribute : FactAttribute
{
    public PgFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("EVE_PG_URL") is null)
            Skip = "EVE_PG_URL is not set (see tools/dev/pg18.sh)";
    }
}
