namespace Eve.Modding;

/// <summary>The version of the mod API. A mod names the version it was written for in <c>mod.json</c>; the server loads it when it still serves that version.</summary>
public static class ModApi
{
    /// <summary>The version this server offers. It grows with every breaking change of a public type of this project.</summary>
    public const int Version = 1;

    /// <summary>The oldest version this server still loads.</summary>
    public const int OldestSupported = 1;
}

/// <summary>
/// A server mod. The class named by <c>entry</c> in <c>mod.json</c> implements it and has a constructor without parameters.
/// </summary>
public interface IMod
{
    /// <summary>
    /// Registers what the mod does (subscribers, jobs, commands, filters, content). Nothing it registers is active before every mod has been initialized; when this method throws,
    /// none of it is applied and the server starts without the mod.
    /// </summary>
    Task InitializeAsync(IModContext mod, CancellationToken cancellationToken);

    /// <summary>Called once when the server is built and about to accept clients.</summary>
    Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Called once when the server stops, while the database is still open. The mods stop in the reverse of their load order.</summary>
    Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
