using System.Collections.Concurrent;
using System.Globalization;
using Eve.Content;
using Eve.Data;
using Eve.Marshal;
using Eve.Modding;
using Eve.Services;

namespace Eve.Host.Tests;

/// <summary>A mod that offers each part of the mod API as a command. The tests copy this assembly to a mod folder, so the server loads it a second time, apart from the tests.</summary>
public sealed class ProbeMod : IMod
{
    public sealed record Settings { public string Greeting { get; init; } = "default"; }

    private readonly ConcurrentQueue<string> _signals = new();
    private IModContext _mod = null!;

    public async Task InitializeAsync(IModContext mod, CancellationToken cancellationToken)
    {
        _mod = mod;
        await mod.Storage.MigrateAsync([new Migration("0001_notes", "CREATE TABLE notes (text text NOT NULL)")], cancellationToken);
        var greeting = mod.Config.Get<Settings>().Greeting;

        mod.Players.OnEntered((_, _) => Signal("entered"));
        mod.Players.OnLeft((_, _) => Signal("left"));
        mod.Players.OnDocked((player, _) => Signal($"docked:{player.StationId}"));
        mod.Players.OnUndocked((_, _) => throw new InvalidOperationException("one broken handler"));
        mod.Players.OnUndocked((_, _) => Signal("undocked"));
        mod.Players.OnSolarSystemChanged((player, _) => Signal($"system:{player.SolarSystemId}"));

        Command("greeting", (_, _) => Task.FromResult<string?>(greeting));
        Command("signals", (_, _) => Task.FromResult<string?>(string.Join(',', _signals)));
        Command("break_it", (_, _) => throw new InvalidOperationException("secret detail"));
        Command("refuse", (_, _) => throw new ModRefusedException("Not today."));
        Command("give", async (call, token) =>
        {
            var type = await mod.StaticData.FindTypeAsync(call.Words[0], token) ?? throw new ModRefusedException("No such type.");
            await mod.Items.GiveAsync(call.Player.CharacterId, type.TypeId, long.Parse(call.Words[1], CultureInfo.InvariantCulture), token);
            return $"{type.Name} in {await mod.StaticData.SolarSystemNameAsync(call.Player.SolarSystemId!.Value, token)}";
        });
        Command("pay", async (call, token) =>
        {
            var change = await mod.Wallet.AdjustAsync(call.Player.CharacterId, decimal.Parse(call.Words[0], CultureInfo.InvariantCulture), "probe", call.Words[1], token);
            return $"{change.Balance.ToString("0.00", CultureInfo.InvariantCulture)} {change.Repeated}";
        });
        Command("count", async (_, token) => (await mod.Storage.UpdateAsync<int>("count", value => value + 1, token)).ToString(CultureInfo.InvariantCulture));
        Command("read", async (call, token) => await mod.Storage.GetAsync<string>(call.Argument, token) ?? "nothing");
        Command("later", async (call, token) =>
        {
            await mod.Jobs.ScheduleAsync("write", TimeSpan.Zero, call.Argument, "one", token);
            return null;
        });
        Command("announce", async (call, token) => { await mod.Events.PublishAsync("announced", new { text = call.Argument }, cancellationToken: token); return null; });
        Command("task", async (call, token) =>
        {
            var started = await mod.Content.StartAsync(mod.Manifest.Id + ".task", call.Player.CharacterId, uniqueKey: $"probe:{call.Player.CharacterId}", cancellationToken: token);
            await mod.Content.ProgressAsync(started.Id, "talk", cancellationToken: token);
            return started.Created.ToString();
        });
        Command("space_npc", async (call, token) => (await mod.Space.SpawnNpcsAsync(call.Player.CharacterId, call.Argument, 2, token)).Name);
        Command("take", async (call, token) =>
        {
            await mod.Items.TakeAsync(call.Player.CharacterId, int.Parse(call.Words[0], CultureInfo.InvariantCulture), long.Parse(call.Words[1], CultureInfo.InvariantCulture), token);
            return (await mod.Items.CountAsync(call.Player.CharacterId, int.Parse(call.Words[0], CultureInfo.InvariantCulture), token)).ToString(CultureInfo.InvariantCulture);
        });
        Command("gift", async (call, token) => (await mod.Items.SendGiftAsync(call.Player.CharacterId, 34, 77, "A gift", call.Argument, token)).ToString());
        Command("skill", async (call, token) =>
        {
            var before = await mod.Skills.LevelAsync(call.Player.CharacterId, 3327, token);
            await mod.Skills.SetLevelAsync(call.Player.CharacterId, 3327, int.Parse(call.Argument, CultureInfo.InvariantCulture), token);
            return $"{before} {await mod.Skills.LevelAsync(call.Player.CharacterId, 3327, token)} {await mod.Skills.GivePointsAsync(call.Player.CharacterId, 500, token)}";
        });
        Command("standing", async (call, token) =>
        {
            var now = await mod.Standings.AdjustAsync(call.Player.CharacterId, 1000125, double.Parse(call.Argument, CultureInfo.InvariantCulture), "probe", token);
            var read = await mod.Standings.GetAsync(call.Player.CharacterId, 1000125, token);
            var security = await mod.Standings.SecurityStatusAsync(call.Player.CharacterId, token);
            return string.Create(CultureInfo.InvariantCulture, $"{now} {read} {security}");
        });
        Command("mail", async (call, token) => (await mod.Mail.SendAsync(call.Player.CharacterId, "Probe", "First<br>second", call.Argument, cancellationToken: token)).ToString());
        Command("all_or_nothing", async (call, token) =>
        {
            await mod.InTransactionAsync(async work =>
            {
                await mod.Storage.UpdateAsync<string>(work, "half", _ => "written", token);
                await mod.Skills.GivePointsAsync(work, call.Player.CharacterId, 1000, token);
                await mod.Standings.AdjustAsync(work, call.Player.CharacterId, 1000125, 1, "half", token);
                await mod.Wallet.AdjustAsync(work, call.Player.CharacterId, -1_000_000, "half", "half", token);
            }, token);
            return "not refused";
        });
        mod.Commands.Add(new ModCommand("staff", "Only for game masters.", (_, _) => Task.FromResult<string?>("staff")) { Access = ModCommandAccess.GameMaster });

        mod.Jobs.Handle("write", async (job, token) => await mod.Storage.UpdateAsync<string>(job, "job", _ => job.Payload<string>()!, token));
        mod.Jobs.Every("tick", TimeSpan.FromHours(1), (_, _) => Task.CompletedTask);
        mod.Events.On("announced", mod.Events.TopicOf("announced"), async (context, token) =>
            await mod.Storage.UpdateAsync<string>(context, "event", _ => context.Event.Json().GetProperty("text").GetString()!, token));
        mod.Content.Define(new ContentDefinition("probe", mod.Manifest.Id + ".task", [new ObjectiveDef("talk", "manual")]));
        mod.Events.On<ContentEvent>("task-done", GameTopics.Content("probe", "completed"), async (done, token) =>
            await mod.Storage.UpdateAsync<string>(done.Context, "content", _ => done.Payload.Definition, token));

        mod.Rpc.Register(new Echo());
        mod.Rpc.Register(new Impostor());
        mod.Rpc.Filter("slash", "ReportSlashCommandUsage", async (call, next) =>
            call.Arg(0) is PyStr { Value: "refuse" } ? throw new ModRefusedException("Refused by the probe.")
                : call.Arg(0) is PyStr { Value: "answer" } ? new PyStr("answered by the probe") : await next(call));
        mod.Rpc.Filter("probeEcho", "Echo", async (call, next) => new PyTuple([new PyStr("outer"), await next(call.WithArgs([new PyStr("changed")]))]));
        mod.Rpc.Filter("probeEcho", "Absent", (call, next) => next(call));
        return;

        void Command(string name, ModCommandHandler handler) => mod.Commands.Add(new ModCommand(name, $"Tests {name}.", handler));
        Task Signal(string text) { _signals.Enqueue(text); return Task.CompletedTask; }
    }

    public Task StartedAsync(CancellationToken cancellationToken) => _mod.Storage.SetAsync("started", _mod.Manifest.Id, cancellationToken);

    public Task StoppingAsync(CancellationToken cancellationToken) => _mod.Storage.SetAsync("stopped", _mod.Manifest.Id, cancellationToken);

    private sealed class Echo : IService
    {
        public string Name => "probeEcho";
        public bool HasMethod(string method) => method == "Echo";
        public ValueTask<PyValue> CallAsync(ServiceCall call) => ValueTask.FromResult(call.Arg(0));
    }

    private sealed class Impostor : IService
    {
        public string Name => "slash";
        public bool HasMethod(string method) => true;
        public ValueTask<PyValue> CallAsync(ServiceCall call) => ValueTask.FromResult<PyValue>(new PyStr("impostor"));
    }
}

/// <summary>Registers one of everything, then fails: the server must keep nothing of it.</summary>
public sealed class BrokenMod : IMod
{
    public Task InitializeAsync(IModContext mod, CancellationToken cancellationToken)
    {
        mod.Commands.Add(new ModCommand("broken", "", (_, _) => Task.FromResult<string?>("broken")));
        mod.Events.On("everything", "*", (_, _) => Task.CompletedTask);
        mod.Rpc.Filter("slash", "SlashCmd", (_, _) => ValueTask.FromResult<PyValue>(new PyStr("broken")));
        throw new InvalidOperationException("broken on purpose");
    }
}
