namespace Eve.Services;

/// <summary>The client history rowsets store damage in signed 32-bit integer columns.</summary>
public static class KillmailDamage
{
    public static int WirePoints(double damage) =>
        double.IsFinite(damage) ? (int)Math.Clamp(damage, 0, int.MaxValue) : 0;
}
