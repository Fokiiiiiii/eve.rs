using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Eve.Content;
using Eve.Events;
using Eve.Modding;
using Eve.Scheduler;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Slash;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.Modding;

/// <summary>What the host gives the mods to work on.</summary>
internal sealed record ModServices(
    NpgsqlDataSource Source, Foundations Foundations, SdeReader Sde, WalletTransactions Wallets, PgWalletStore Balances, ModPlayers Players,
    SlashService? Slash, Func<long> Clock, Action<string> Log, string StorageSchema, ModGame Game, Eve.Services.Space.SpaceSessions? Space)
{
    public ItemTypeNames ItemTypes { get; } = new(Sde);
}

/// <summary>The server as one mod sees it.</summary>
internal sealed partial class ModContext : IModContext, IModConfig, IModEvents, IModJobs, IModCommands, IModWallet, IModItems, IModContent, IModStaticData, IModRpc,
    IModSkills, IModStandings, IModMail, IModSpace, IModChat, IModRules, IModWebhooks
{
    private const string BuiltInAction = "emit";
    private const string RecurringKey = "every";
    private static readonly HashSet<string> BuiltInObjectives = new(StringComparer.Ordinal) { "counter", "forbid", "manual", "timer" };
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web) { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    [GeneratedRegex("^[a-z0-9][a-z0-9_.-]{0,99}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[a-z0-9_]{2,32}$")]
    private static partial Regex CommandPattern();

    private readonly ModHost _host;
    private readonly ModServices _services;

    internal ModContext(ModHost host, ModServices services, ModFolder folder)
    {
        _host = host;
        _services = services;
        Manifest = folder.Manifest;
        Directory = folder.Path;
        Log = new ModLog(folder.Manifest.Id, services.Log);
        Players = services.Players.For(Registrations, Log);
        Windows = services.Players.Windows.For(Manifest.Id, Log);
        Storage = new ModStorage(services.Source, services.StorageSchema, folder.Manifest.Id);
    }

    internal ModRegistrations Registrations { get; } = new();

    public ModManifest Manifest { get; }
    public string Directory { get; }
    public long NowMs => _services.Clock();
    public IModLog Log { get; }
    public IModPlayers Players { get; }
    public IModWindows Windows { get; }
    public IModStorage Storage { get; }
    public IModConfig Config => this;
    public IModEvents Events => this;
    public IModJobs Jobs => this;
    public IModCommands Commands => this;
    public IModWallet Wallet => this;
    public IModItems Items => this;
    public IModSkills Skills => this;
    public IModStandings Standings => this;
    public IModMail Mail => this;
    public IModSpace Space => this;
    public IModChat Chat => this;
    public IModRules Rules => this;
    public IModWebhooks Webhooks => this;
    public IModContent Content => this;
    public IModStaticData StaticData => this;
    public IModRpc Rpc => this;

    /// <summary>A name of the mod on the bus or in the scheduler: it never collides with one of the server or of another mod.</summary>
    private string Own(string name)
    {
        if (name is null || !NamePattern().IsMatch(name))
            throw new ArgumentException($"'{name}' must be lower-case letters, digits, dots, hyphens or underscores, at most 100", nameof(name));
        return ModHost.Prefix(Manifest.Id) + name;
    }

    public async Task<T> InTransactionAsync<T>(Func<ModWork, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        var callbacks = new List<Func<CancellationToken, Task>>();
        T result;
        await using (var connection = await _services.Source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            result = await work(new ModWork(connection, transaction, callbacks.Add));
            await transaction.CommitAsync(cancellationToken);
        }
        // it may have announced an event or scheduled a job
        _services.Foundations.Events.Wake();
        _services.Foundations.Scheduler.Wake();
        foreach (var callback in callbacks)
        {
            try { await callback(cancellationToken); }
            catch (Exception error) { Log.Error("a callback after a commit failed", error); }
        }
        return result;
    }

    public Task InTransactionAsync(Func<ModWork, Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InTransactionAsync(async unit => { await work(unit); return true; }, cancellationToken);
    }

    T IModConfig.Get<T>()
    {
        var path = Path.Combine(Directory, "config.json");
        if (!File.Exists(path))
            return new T();
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), ConfigJson) ?? new T();
        }
        catch (JsonException error)
        {
            throw new ModLoadException($"config.json cannot be read: {error.Message}", error);
        }
    }

    // --- events

    public string TopicOf(string name) => Own(name);

    public void On(string name, string topic, DomainEventHandler handler, StartAt startAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(handler);
        var subscriber = Own(name);
        Registrations.Claim("subscriber", name);
        Registrations.Add(() => _services.Foundations.Events.Subscribe(subscriber, [topic], (context, token) => LimitedAsync(limited => handler(context, limited), token), startAt, "mod:" + Manifest.Id));
    }

    /// <summary>
    /// Runs a handler of the mod in the background with a time limit. It holds a transaction with its locks (and as a job one of the scheduler's few places), so one that hangs would
    /// hold up the game; after the limit it is cancelled and tried again like one that failed.
    /// </summary>
    private static async Task LimitedAsync(Func<CancellationToken, Task> run, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(HandlerLimit);
        try
        {
            await run(limit.Token);
        }
        catch (OperationCanceledException error) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The handler took longer than {HandlerLimit.TotalSeconds:0} seconds.", error);
        }
    }

    private static readonly TimeSpan HandlerLimit = TimeSpan.FromSeconds(30);

    public void On<T>(string name, string topic, Func<ModEvent<T>, CancellationToken, Task> handler, StartAt startAt) where T : class
    {
        ArgumentNullException.ThrowIfNull(handler);
        On(name, topic, (context, token) =>
            handler(new ModEvent<T>(context.Event.Payload<T>() ?? throw new InvalidDataException($"the event {context.Event.Topic} has no payload"), context), token), startAt);
    }

    public Task<long> PublishAsync(string name, object? payload, string? key, CancellationToken cancellationToken) =>
        _services.Foundations.Events.PublishAsync(Own(name), payload, key, cancellationToken);

    public Task<long> PublishAsync(ModWork work, string name, object? payload, string? key, CancellationToken cancellationToken) =>
        _services.Foundations.Events.PublishAsync(work.Connection, work.Transaction, Own(name), payload, key, cancellationToken);

    // --- jobs

    public void Handle(string name, JobHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var kind = Own(name);
        Registrations.Claim("job", name);
        Registrations.Add(() => _services.Foundations.Scheduler.Register(kind, (job, token) => LimitedAsync(limited => handler(job, limited), token)));
    }

    public void Every(string name, TimeSpan interval, JobHandler handler)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.FromSeconds(1));
        Handle(name, handler);
        var kind = Own(name);
        Registrations.Add(async token =>
        {
            var scheduler = _services.Foundations.Scheduler;
            if (await scheduler.FindAsync(kind, RecurringKey, token) is { } waiting && waiting.EveryMs != (long)interval.TotalMilliseconds)
                await scheduler.CancelAsync(kind, RecurringKey, token);
            await scheduler.EnsureRecurringAsync(kind, RecurringKey, interval, cancellationToken: token);
        });
    }

    private JobSpec Spec(string name, TimeSpan delay, object? payload, string? key)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        return new JobSpec(Own(name), NowMs + (long)delay.TotalMilliseconds) { Key = key, Payload = payload };
    }

    public Task<long> ScheduleAsync(string name, TimeSpan delay, object? payload, string? key, CancellationToken cancellationToken) =>
        _services.Foundations.Scheduler.ScheduleAsync(Spec(name, delay, payload, key), cancellationToken);

    public Task<long> ScheduleAsync(ModWork work, string name, TimeSpan delay, object? payload, string? key, CancellationToken cancellationToken) =>
        _services.Foundations.Scheduler.ScheduleAsync(work.Connection, work.Transaction, Spec(name, delay, payload, key), cancellationToken);

    public Task<bool> CancelAsync(string name, string key, CancellationToken cancellationToken) =>
        _services.Foundations.Scheduler.CancelAsync(Own(name), key, cancellationToken);

    // --- commands

    void IModCommands.Add(ModCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(command.Handler);
        if (!CommandPattern().IsMatch(command.Name))
            throw new ArgumentException($"the command name '{command.Name}' must be 2 to 32 lower-case letters, digits or underscores", nameof(command));
        Registrations.Claim("command", command.Name);
        if (_host.CommandTaken(command.Name))
            throw new InvalidOperationException($"the command '{command.Name}' belongs to the server or to another mod");
        Registrations.Add(() => _host.AddCommand(command, Log));
    }

    // --- wallet

    /// <summary>The journal shows the entry as a game master's transfer, with the reason the mod gives.</summary>
    public async Task<ModWalletChange> AdjustAsync(ModWork work, long characterId, decimal amount, string reason, string operationKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        try
        {
            var (balance, repeated) = await _services.Wallets.AdjustWithReceiptAsync(work.Connection, work.Transaction, characterId, amount, 0, IskCommands.GmCashTransferRefType, reason,
                NowMs, $"mod:{Manifest.Id}:{operationKey}", cancellationToken);
            if (!repeated)
                work.AfterCommit(() => _services.Wallets.AnnounceCommitted(new WalletBalanceChange(characterId, 1000, balance)));
            return new ModWalletChange(characterId, balance, repeated);
        }
        catch (WalletNotFoundException error) { throw new ModRefusedException("The character has no wallet.", error); }
        catch (InsufficientFundsException error) { throw new ModRefusedException("There is not enough ISK in the wallet.", error); }
        catch (MoneyLimitException error) { throw new ModRefusedException("The wallet cannot hold that much ISK.", error); }
    }

    public async Task<decimal?> BalanceAsync(long characterId, CancellationToken cancellationToken) =>
        (await _services.Balances.GetAsync(characterId, cancellationToken))?.Isk;

    public Task<ModWalletChange> AdjustAsync(long characterId, decimal amount, string reason, string operationKey, CancellationToken cancellationToken) =>
        InTransactionAsync(work => AdjustAsync(work, characterId, amount, reason, operationKey, cancellationToken), cancellationToken);

    // --- content

    public void Define(ContentDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!definition.Id.StartsWith(Manifest.Id + ".", StringComparison.Ordinal))
            throw Invalid("the id must begin with the id of the mod and a dot");
        foreach (var objective in definition.Objectives)
        {
            if (!BuiltInObjectives.Contains(objective.Type))
                throw Invalid($"'{objective.Type}' is not a built-in objective type");
            if (!double.IsFinite(objective.Target) || objective.Target <= 0)
                throw Invalid($"the target of '{objective.Id}' must be a finite, positive number");
        }
        if (definition.OnComplete.Concat(definition.OnFail).FirstOrDefault(action => action.Name != BuiltInAction) is { } other)
            throw Invalid($"'{other.Name}' is not a built-in action");
        Registrations.Claim("content", definition.Id);
        Registrations.Add(() => _services.Foundations.Content.Define(definition));

        ArgumentException Invalid(string why) => new($"content '{definition.Id}': {why}", nameof(definition));
    }

    public Task<StartResult> StartAsync(string definitionId, long owner, object? data, string? uniqueKey, CancellationToken cancellationToken) =>
        InTransactionAsync(work => StartAsync(work, definitionId, owner, data, uniqueKey, cancellationToken), cancellationToken);

    public Task<StartResult> StartAsync(ModWork work, string definitionId, long owner, object? data, string? uniqueKey, CancellationToken cancellationToken) =>
        _services.Foundations.Content.StartAsync(work.Connection, work.Transaction, definitionId, owner, data, uniqueKey, cancellationToken: cancellationToken);

    public Task<bool> ProgressAsync(long instanceId, string objectiveId, double delta, CancellationToken cancellationToken) =>
        InTransactionAsync(work => ProgressAsync(work, instanceId, objectiveId, delta, cancellationToken), cancellationToken);

    public Task<bool> ProgressAsync(ModWork work, long instanceId, string objectiveId, double delta, CancellationToken cancellationToken) =>
        _services.Foundations.Content.ProgressAsync(work.Connection, work.Transaction, instanceId, objectiveId, delta, cancellationToken);

    public Task<bool> AbandonAsync(long instanceId, string? reason, CancellationToken cancellationToken) =>
        InTransactionAsync(work => _services.Foundations.Content.AbandonAsync(work.Connection, work.Transaction, instanceId, reason, cancellationToken), cancellationToken);

    // --- static data

    public SdeReader Reader => _services.Sde;

    private async Task<ItemTypeEntry?> EntryAsync(int typeId, CancellationToken cancellationToken) =>
        (await _services.ItemTypes.FindAsync(typeId.ToString(CultureInfo.InvariantCulture), cancellationToken)).Type is { } type && type.TypeId == typeId ? type : null;

    private static ModItemType? Of(ItemTypeEntry? type) => type is null ? null : new ModItemType(type.TypeId, type.Name, type.GroupId, type.CategoryId, type.Published);

    public async Task<ModItemType?> TypeAsync(int typeId, CancellationToken cancellationToken) => Of(await EntryAsync(typeId, cancellationToken));

    public async Task<ModItemType?> FindTypeAsync(string nameOrId, CancellationToken cancellationToken) => Of((await _services.ItemTypes.FindAsync(nameOrId, cancellationToken)).Type);

    public async Task<string?> SolarSystemNameAsync(long solarSystemId, CancellationToken cancellationToken) =>
        (await _services.Sde.ReadAsync("mapSolarSystems", [solarSystemId], cancellationToken)).FirstOrDefault() is { } row && row.Doc.TryGetProperty("name", out var name)
            ? SdeReader.English(name) : null;

    // --- calls of the client

    public void Register(IService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentException.ThrowIfNullOrWhiteSpace(service.Name);
        Registrations.Claim("service", service.Name);
        Registrations.Add(() => _host.AddService(service, Log));
    }

    public void Filter(string service, string method, ModRpcFilter filter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(filter);
        Registrations.Add(() => _host.AddFilter(service, method, filter, Log));
    }
}
