using Eve.Marshal;
using Eve.Modding;
using Eve.Services;

namespace Eve.Host.Modding;

/// <summary>
/// The loaded mods and what they added. The host makes one when <c>EVE_MODS_DIR</c> is set: it initializes the mods before the foundations start, because everything that runs jobs or
/// receives events must be registered by then, and connects their services and filters once the registry is complete.
/// </summary>
internal sealed class ModHost
{
    internal const string FailedCommand = "The command failed. The server log has the details.";
    internal const string GameMasterOnly = "This command needs a game master role.";

    private sealed record LoadedMod(ModManifest Manifest, IMod Instance, ModContext Context);
    private sealed record LoadedCommand(ModCommand Command, IModLog Log);

    private readonly ModServices _services;
    internal ModChat Chat { get; } = new();
    internal ModRules Rules { get; } = new();
    internal ModWebhooks Webhooks { get; } = new();
    private readonly List<LoadedMod> _mods = [];
    private readonly SortedDictionary<string, LoadedCommand> _commands = new(StringComparer.Ordinal);
    private readonly List<(IService Service, IModLog Log)> _addedServices = [];
    private readonly List<(string Service, string Method, ModRpcFilter Filter, IModLog Log)> _addedFilters = [];
    private readonly Dictionary<(string Service, string Method), ModRpcFilter[]> _filters = [];
    private readonly CancellationTokenSource _stop = new();

    private ModHost(ModServices services)
    {
        _services = services;
        AddCommand(new ModCommand("modui", "Answers a window: code number [value].", services.Players.Windows.ChatAsync),
            new ModLog("modui", services.Log));
    }

    /// <summary>Begins every name of a mod on the bus and in the scheduler.</summary>
    internal const string NamePrefix = "mod.";

    internal static string Prefix(string modId) => $"{NamePrefix}{modId}.";

    internal IReadOnlyList<ModManifest> Loaded => [.. _mods.Select(mod => mod.Manifest)];

    /// <summary>Loads and initializes the mods of a folder. A mod that cannot be used is left out and logged; with <paramref name="strict"/> it stops the start instead.</summary>
    internal static async Task<ModHost> LoadAsync(ModServices services, string directory, bool strict, CancellationToken cancellationToken = default)
    {
        var host = new ModHost(services);
        directory = Path.GetFullPath(directory);
        if (!Directory.Exists(directory))
        {
            host.Problem($"the folder {directory} does not exist", strict);
            return host;
        }
        await ModStorage.MigrateSharedAsync(services.Source, services.StorageSchema);
        var (folders, problems) = ModLoader.Discover(directory);
        foreach (var problem in problems)
            host.Problem(problem, strict);
        foreach (var folder in folders)
        {
            var id = folder.Manifest.Id;
            if (folder.Manifest.Dependencies.FirstOrDefault(dependency => host._mods.All(mod => mod.Manifest.Id != dependency)) is { } missing)
            {
                host.Problem($"{id}: the mod it depends on, '{missing}', could not be started", strict);
                continue;
            }
            IMod instance;
            var context = new ModContext(host, services, folder);
            try
            {
                instance = ModLoader.CreateInstance(folder);
                await instance.InitializeAsync(context, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                host.Problem($"{id}: {(error is ModLoadException ? error.Message : error.ToString())}", strict, error);
                continue;
            }
            finally
            {
                context.Registrations.Close();
            }
            await context.Registrations.ApplyAsync(cancellationToken);
            host._mods.Add(new LoadedMod(folder.Manifest, instance, context));
            services.Log($"mod {id} {folder.Manifest.Version} loaded");
        }
        // events are kept for every known subscriber: a mod that was taken away must not hold them, one that failed today keeps its place
        if (host._mods.Count == folders.Count && problems.Count == 0)
            await services.Foundations.Events.ForgetUnregisteredAsync(NamePrefix, cancellationToken);
        if (host._mods.Count > 0)
            services.Slash?.TryAdd("mods", (_, _) =>
                Task.FromResult("Mods: " + string.Join(", ", host._mods.Select(mod => $"{mod.Manifest.Name} {mod.Manifest.Version}"))));
        return host;
    }

    private void Problem(string message, bool strict, Exception? cause = null)
    {
        if (strict)
            throw new ModLoadException("mods: " + message, cause);
        _services.Log("mod not loaded: " + message);
    }

    // --- commands

    internal bool CommandTaken(string name) => name is "help" or "mods" || _commands.ContainsKey(name) || _services.Slash?.Has(name) == true;

    internal void AddCommand(ModCommand command, IModLog log)
    {
        var loaded = new LoadedCommand(command, log);
        _commands.Add(command.Name, loaded);
        _services.Slash?.TryAdd(command.Name, async (call, argument) => call.Session.CharacterId is { } character
            ? await RunAsync(loaded, new ModPlayer(character, call.Session), argument, call.Cancellation) ?? ""
            : "Select a character before using this command.");
    }

    private static async Task<string?> RunAsync(LoadedCommand loaded, ModPlayer player, string argument, CancellationToken cancellationToken)
    {
        try
        {
            return await loaded.Command.Handler(new ModCommandCall(player, argument.Trim()), cancellationToken);
        }
        catch (ModRefusedException refusal)
        {
            return refusal.Message;
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            loaded.Log.Error($"the command '{loaded.Command.Name}' failed", error);
            return FailedCommand;
        }
    }

    internal bool TryChat(long characterId, string text, Action<string> reply) =>
        _services.Players.Sessions.Of(characterId) is { } session && TryChat(session, characterId, text, reply);

    /// <summary>
    /// Takes a text of a chat channel that is a command: <c>!name argument</c>. It runs beside the chat; <paramref name="reply"/> gets the answer. False: it is no command of a mod.
    /// </summary>
    internal bool TryChat(ClientSession session, long characterId, string text, Action<string> reply)
    {
        if (text.Length < 2 || text[0] != '!')
            return false;
        var end = text.AsSpan().IndexOfAny(' ', '\t', '\n');
        var name = (end < 0 ? text[1..] : text[1..end]).ToLowerInvariant();
        if (!ReferenceEquals(_services.Players.Sessions.Of(characterId), session))
            return name == "modui";
        var player = new ModPlayer(characterId, session);
        if (name == "help")
        {
            reply(string.Join('\n', _commands.Values.Where(loaded => loaded.Command.Access == ModCommandAccess.Player || player.IsGameMaster)
                .Select(loaded => $"!{loaded.Command.Name}: {loaded.Command.Description}")));
            return true;
        }
        if (!_commands.TryGetValue(name, out var command))
            return false;
        if (command.Command.Access == ModCommandAccess.GameMaster && !player.IsGameMaster)
        {
            reply(GameMasterOnly);
            return true;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (await RunAsync(command, player, end < 0 ? "" : text[end..], _stop.Token) is { Length: > 0 } answer)
                    reply(answer);
            }
            catch (OperationCanceledException) { } // the server stops
            catch (Exception error) { command.Log.Error($"the answer of the command '{name}' could not be sent", error); }
        });
        return true;
    }

    // --- calls of the client

    internal void AddService(IService service, IModLog log) => _addedServices.Add((service, log));

    internal void AddFilter(string service, string method, ModRpcFilter filter, IModLog log) => _addedFilters.Add((service, method, filter, log));

    /// <summary>Adds the services and filters of the mods. Called once, when the host has registered all of its own services.</summary>
    internal void Connect(ServiceRegistry registry)
    {
        registry.Register(_services.Players.Windows);
        foreach (var (service, log) in _addedServices)
        {
            if (registry.Lookup(service.Name) is not null)
                log.Error($"the service '{service.Name}' exists already and is not replaced");
            else
                registry.Register(service);
        }
        foreach (var (service, method, filter, log) in _addedFilters)
        {
            if (registry.Lookup(service) is not { } target || !target.HasMethod(method))
            {
                log.Error($"there is no {service}.{method} to filter");
                continue;
            }
            // the calls of an alias and of a bound object arrive under the service's own name
            var key = (target.Name, method);
            _filters[key] = [.. _filters.GetValueOrDefault(key) ?? [], filter];
        }
    }

    /// <summary>Makes a call through the filters; null when there are none.</summary>
    internal Func<IService, ServiceCall, ValueTask<PyValue>>? Invoker => _filters.Count == 0 ? null : InvokeAsync;

    private ValueTask<PyValue> InvokeAsync(IService service, ServiceCall call) =>
        _filters.TryGetValue((service.Name, call.Method), out var filters) ? FilterAsync(service, filters, 0, call) : service.CallAsync(call);

    private static async ValueTask<PyValue> FilterAsync(IService service, ModRpcFilter[] filters, int index, ServiceCall call)
    {
        if (index == filters.Length)
            return await service.CallAsync(call);
        try
        {
            return await filters[index](call, next => FilterAsync(service, filters, index + 1, next));
        }
        catch (ModRefusedException refusal)
        {
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(refusal.Message)));
        }
    }

    // --- lifecycle

    internal async Task StartedAsync(CancellationToken cancellationToken = default)
    {
        foreach (var mod in _mods)
        {
            try { await mod.Instance.StartedAsync(cancellationToken); }
            catch (Exception error) { mod.Context.Log.Error("StartedAsync failed", error); }
        }
    }

    internal async Task StopAsync()
    {
        await _stop.CancelAsync();
        _services.Players.Stop();
        foreach (var mod in Enumerable.Reverse(_mods))
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await mod.Instance.StoppingAsync(limit.Token).WaitAsync(limit.Token); }
            catch (Exception error) { mod.Context.Log.Error("StoppingAsync failed", error); }
        }
    }
}
