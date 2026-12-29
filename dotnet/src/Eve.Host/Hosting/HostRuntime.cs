using System.Net;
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

/// <summary>What the host runs after composition: the server and the registry, and the disposables shut down in the original order.</summary>
internal sealed class HostRuntime(HostServer server, ServiceRegistry registry, LegacyGameStore? legacy, Foundations? foundations,
    SpaceSessions? space, Eve.Services.Crimewatch.CrimewatchRuntime? crimewatch, SimClient? simulation, CharacterSessions? characterSessions = null,
    PublicGateway.PublicGatewayRoutes? publicGateway = null, NpgsqlDataSource? dataSource = null,
    Eve.Host.Xmpp.XmppListener? xmppListener = null,
    System.Security.Cryptography.X509Certificates.X509Certificate2? xmppCertificate = null,
    Eve.Host.ProjectDiscovery.ScientificReplayComposition? scientificReplay = null, HttpClient? discoveryHttp = null,
    OnlineStatusNotifications? onlineStatusNotifications = null, ConnectedSessions? connectedSessions = null,
    WalletAnnouncer? raffleWalletAnnouncer = null, Eve.Market.IndustryCostIndexCache? industryCostIndexCache = null,
    Eve.Host.Modding.ModHost? mods = null, WalletAnnouncer? modWalletAnnouncer = null, OperatorCommands? operators = null)
{
    internal HostServer Server { get; } = server;
    internal OperatorCommands? Operators { get; } = operators;

    /// <summary>The sessions that have a character in the game (null when no characters are served: no EVE_PG_URL).</summary>
    internal CharacterSessions? CharacterSessions { get; } = characterSessions;

    internal OnlineStatusNotifications? OnlineStatusNotifications { get; } = onlineStatusNotifications;

    internal ServiceRegistry Registry { get; } = registry;

    internal SimClient? Simulation { get; } = simulation;

    internal Task<Exception>? OwnerLoss => legacy?.Owner.Loss;

    internal SpaceSessions? Space { get; } = space;

    /// <summary>The public protobuf gateway: the answers by request type, the notice streams and the authority of requests (no answers without PostgreSQL: no characters, no plans).</summary>
    internal PublicGateway.PublicGatewayRoutes PublicGateway { get; } = publicGateway ?? new PublicGateway.PublicGatewayRoutes(
        new Dictionary<string, PublicGateway.GatewayHandler>(), new PublicGateway.NoticeHub(),
        new PublicGateway.GatewayAuthority((_, _) => Task.FromResult<long?>(null), () => DateTimeOffset.UtcNow));

    /// <summary>The durable scheduler of the host (the expiry jobs of the market are kept in it); null when no foundations were built.</summary>
    internal Eve.Scheduler.DurableScheduler? Scheduler { get; } = foundations?.Scheduler;

    /// <summary>The event bus of the host (its subscribers are the host's own); null when no foundations were built.</summary>
    internal Eve.Events.EventBus? Events { get; } = foundations?.Events;

    /// <summary>The mods of the host; null when it was started without any (EVE_MODS_DIR).</summary>
    internal Eve.Host.Modding.ModHost? Mods { get; } = mods;

    internal static async Task<int> WaitForStopAsync(Task serving, Task? console, Task<int>? requestedExit,
        Task<Exception>? ownerLoss, CancellationTokenSource cancellation,
        Func<Task>? drainRequested = null, Func<Task>? stopOperatorWeb = null)
    {
        var candidates = new List<Task> { serving };
        if (console is not null) candidates.Add(console);
        if (requestedExit is not null) candidates.Add(requestedExit);
        if (ownerLoss is not null) candidates.Add(ownerLoss);
        var finished = await Task.WhenAny(candidates);
        var ownerWasLost = ownerLoss?.IsCompletedSuccessfully == true;
        if (ownerWasLost)
            Console.Error.WriteLine($"eve-host: persistence owner lost: {(await ownerLoss!).Message}");
        if (!ownerWasLost && finished == requestedExit && drainRequested is not null)
            await drainRequested();
        await cancellation.CancelAsync();
        if (stopOperatorWeb is not null) await stopOperatorWeb();
        await serving;
        if (console is not null)
        {
            try { await console; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        return ownerLoss?.IsCompletedSuccessfully == true ? 1 : finished == requestedExit ? await requestedExit! : 0;
    }

    internal async Task ShutdownAsync()
    {
        // Every connected client is told first, so the client shows the reason instead of a dropped socket.
        // The bounded pause lets the front write the notices before the services go away.
        if (connectedSessions is not null && connectedSessions.DisconnectAll("ACL_SHUTTINGDOWN") > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(500));
        try
        {
            if (xmppListener is not null) await xmppListener.DisposeAsync();
        }
        finally
        {
            xmppCertificate?.Dispose();
        }
        // Complete detached service cleanup while its persistence and scheduler dependencies are still alive.
        try
        {
            using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Registry.RetryPendingBoundReleasesAsync(cleanupTimeout.Token);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"eve-host: bound-object cleanup remains pending at shutdown: {error.Message}");
        }
        if (Mods is not null) await Mods.StopAsync();
        modWalletAnnouncer?.Dispose();
        if (scientificReplay is not null) await scientificReplay.DisposeAsync();
        discoveryHttp?.Dispose();
        raffleWalletAnnouncer?.Dispose();
        if (OnlineStatusNotifications is not null) await OnlineStatusNotifications.DisposeAsync();
        if (industryCostIndexCache is not null) await industryCostIndexCache.DisposeAsync();
        if (legacy is not null)
        {
            try { await legacy.DisposeAsync(); }
            catch (Exception error) when (legacy.Owner.IsLost)
            {
                Console.Error.WriteLine($"eve-host: gameStore shutdown after owner loss: {error.Message}");
            }
        }
        if (foundations is not null)
        {
            await foundations.DisposeAsync();
        }
        Space?.Dispose();
        crimewatch?.Dispose();
        if (Simulation is not null)
        {
            await Simulation.DisposeAsync();
        }
        if (dataSource is not null) await dataSource.DisposeAsync();
    }
}
