using System.Globalization;
using Eve.Content;
using Eve.Modding;
using Eve.Scheduler;

namespace Eve.SampleMod;

/// <summary>The settings of the mod (<c>config.json</c>); the values here are used for what the file leaves out.</summary>
public sealed record HuntingConfig
{
    public decimal BountyFactor { get; init; } = 1m;
    public decimal LootFactor { get; init; } = 1m;
    public bool ReportHunts { get; init; }
    public bool ReceiveNews { get; init; }
    public decimal BonusPerKill { get; init; } = 10_000;
    public int HuntKills { get; init; } = 10;
    public decimal HuntReward { get; init; } = 1_000_000;
    public string HuntGift { get; init; } = "";
    public int HuntMinutes { get; init; } = 60;
    public string Welcome { get; init; } = "";
}

/// <summary>
/// An example that uses most of the mod API: events, the wallet, storage, content, commands, a periodic job and player signals. <c>docs/design/MODDING.md</c> explains it.
/// </summary>
public sealed class HuntingMod : IMod
{
    private const string Hunt = "hunting.hunt";
    private const string HuntKind = "hunting";
    private const string KillsPrefix = "kills:";

    private IModContext _mod = null!;
    private HuntingConfig _config = null!;

    public Task InitializeAsync(IModContext mod, CancellationToken cancellationToken)
    {
        _mod = mod;
        _config = mod.Config.Get<HuntingConfig>();
        mod.Rules.Multiply(ModRule.Bounty, _config.BountyFactor);
        mod.Rules.Multiply(ModRule.NpcLootQuantity, _config.LootFactor);

        mod.Chat.OnLine((line, _) =>
        {
            if (line.Text == "Hunt help")
                mod.Chat.Tell(line.Channel, line.CharacterId, "Hunting desk", "Write !hunt to start.");
            return Task.CompletedTask;
        });

        if (_config.ReportHunts)
            mod.Webhooks.Target("results");
        if (_config.ReceiveNews)
            mod.Webhooks.Receive("news", (hook, work, _) =>
            {
                var text = hook.Body.GetProperty("text").GetString()!;
                work.AfterCommit(() => mod.Players.Broadcast(text));
                return Task.CompletedTask;
            });

        mod.Events.On<ModSiteEvent>("site-events", mod.Events.TopicOf("site"), (message, _) =>
        {
            var site = message.Payload;
            mod.Log.Info($"Site {site.InstanceId} ({site.Code}) {site.State}");
            return Task.CompletedTask;
        });
        mod.Commands.Add(new ModCommand("huntplace", "Open a two-room hunt or remove it by instance ID.", async (call, token) =>
        {
            if (long.TryParse(call.Argument, out var id))
                return await mod.Space.RemoveSiteAsync(id, token) ? "Site removed." : "No active site owned by this mod.";
            if (call.Player.SolarSystemId is not { } system || !string.IsNullOrWhiteSpace(call.Argument))
                return "Use !huntplace in space or !huntplace <instance-id>.";
            var definition = new ModSiteDefinition("Hunting grounds", new(
                [new(1, "Approach"), new(2, "Hideout")],
                [new(1, 1231, 1, new(5000, 0, 0))],
                [new(2, 17831, 1, 2, new(22000, 0, 0))],
                [new(1, "npc_deadspace_hostiles", 2), new(2, "npc_deadspace_hostiles", 3)],
                [new(34, 10)]));
            var placed = await mod.Space.PlaceSiteAsync(checked((int)system), definition,
                mod.NowMs + (long)TimeSpan.FromMinutes(_config.HuntMinutes).TotalMilliseconds, token);
            return $"{placed.Name} is open at {placed.Code}. Instance {placed.InstanceId}.";
        }) { Access = ModCommandAccess.GameMaster });

        mod.Commands.Add(new ModCommand("huntsite", "Publish a hunt site by dungeon id.", async (call, token) =>
        {
            if (call.Player.SolarSystemId is not { } system || !int.TryParse(call.Argument, out var dungeon))
                return "Specify a site dungeon id.";
            var site = await mod.Space.PublishSiteAsync(checked((int)system), dungeon, "Hunting grounds",
                mod.NowMs + (long)TimeSpan.FromMinutes(_config.HuntMinutes).TotalMilliseconds, token);
            return $"{site.Name} is open at {site.Code}.";
        }) { Access = ModCommandAccess.GameMaster });

        mod.Players.OnEntered((player, _) =>
        {
            if (_config.Welcome.Length > 0)
                player.Notify(_config.Welcome);
            return Task.CompletedTask;
        });

        mod.Events.On<NpcKilledEvent>("kill-bonus", GameTopics.NpcKilled, PayKillAsync);

        // The server counts the kills, ends the hunt when its time is up and remembers it over a restart.
        mod.Content.Define(new ContentDefinition(HuntKind, Hunt,
            [new ObjectiveDef("kills", "counter", new { topic = GameTopics.NpcKilled, where = new { characterId = "$owner" } }, _config.HuntKills)])
        {
            DurationMs = (long)TimeSpan.FromMinutes(_config.HuntMinutes).TotalMilliseconds,
        });
        mod.Events.On<ContentEvent>("hunt-completed", GameTopics.Content(HuntKind, "completed"), RewardHuntAsync);
        mod.Events.On<ContentEvent>("hunt-expired", GameTopics.Content(HuntKind, "expired"), (hunt, _) =>
        {
            hunt.Context.AfterCommit(_ => { _mod.Players.Find(hunt.Payload.Owner)?.Notify("The hunt is over: the time is up."); return Task.CompletedTask; });
            return Task.CompletedTask;
        });

        mod.Commands.Add(new ModCommand("hunt", "Starts a hunt with a reward.", StartHuntAsync));
        mod.Commands.Add(new ModCommand("huntwindow", "Shows your kill count and the hunt reward.", async (call, token) =>
        {
            var kills = await _mod.Storage.GetAsync<long>(KillsPrefix + call.Player.CharacterId, token);
            mod.Windows.Show(call.Player, new ModWindow("hunt", "Hunting season", [
                new("total", ModElementKind.Header, $"NPCs destroyed: {kills}"),
                new("reward", ModElementKind.Text, $"Destroy {_config.HuntKills} NPCs in {_config.HuntMinutes} minutes for {Isk(_config.HuntReward)}."),
                new("start", ModElementKind.Button, "Start hunt"),
                new("close", ModElementKind.Button, "Close")
            ]), async (answer, ct) =>
            {
                if (answer.ElementId == "close")
                    mod.Windows.Close(answer.Player, answer.WindowId);
                else if (await StartHuntAsync(new(answer.Player, ""), ct) is { } message)
                    mod.Windows.Update(answer.Player, answer.WindowId, new("reward", ModElementKind.Text, message));
            });
            return null;
        }));
        mod.Commands.Add(new ModCommand("kills", "Shows how many NPCs you have destroyed.", async (call, token) =>
            $"You have destroyed {await _mod.Storage.GetAsync<long>(KillsPrefix + call.Player.CharacterId, token)} NPCs."));
        mod.Commands.Add(new ModCommand("top", "Shows the best hunters.", (_, token) => RankingAsync(token)));
        mod.Commands.Add(new ModCommand("resethunters", "Clears the ranking.", ResetAsync) { Access = ModCommandAccess.GameMaster });

        mod.Jobs.Every("ranking", TimeSpan.FromHours(1), AnnounceRankingAsync);
        return Task.CompletedTask;
    }

    /// <summary>The bonus and the count are written in the transaction of the event: each kill is paid and counted once, whatever fails.</summary>
    private async Task PayKillAsync(ModEvent<NpcKilledEvent> kill, CancellationToken cancellationToken)
    {
        var hunter = kill.Payload.CharacterId;
        if (hunter <= 0)
            return;
        if (_config.BonusPerKill > 0)
            await _mod.Wallet.AdjustAsync(kill.Context, hunter, _config.BonusPerKill, "Hunting season bonus", $"kill:{kill.Context.Event.Id}", cancellationToken);
        await _mod.Storage.UpdateAsync<long>(kill.Context, KillsPrefix + hunter, kills => kills + 1, cancellationToken);
    }

    private async Task<string?> StartHuntAsync(ModCommandCall call, CancellationToken cancellationToken)
    {
        var hunter = call.Player.CharacterId;
        var hunt = await _mod.Content.StartAsync(Hunt, hunter, uniqueKey: $"hunting:{hunter}", cancellationToken: cancellationToken);
        return hunt.Created
            ? $"The hunt is on. Destroy {_config.HuntKills} NPCs in {_config.HuntMinutes} minutes for {Isk(_config.HuntReward)}."
            : "You are on a hunt already.";
    }

    private async Task RewardHuntAsync(ModEvent<ContentEvent> hunt, CancellationToken cancellationToken)
    {
        var hunter = hunt.Payload.Owner;
        await _mod.Wallet.AdjustAsync(hunt.Context, hunter, _config.HuntReward, "Hunt completed", $"hunt:{hunt.Payload.InstanceId}", cancellationToken);
        if (_config.ReportHunts)
            await _mod.Webhooks.EnqueueAsync(hunt.Context, "results", new { characterId = hunter, hunt.Payload.InstanceId }, cancellationToken);
        // the other mods can react to it: they subscribe to mod.hunting.completed
        await _mod.Events.PublishAsync(hunt.Context, "completed", new { characterId = hunter }, cancellationToken: cancellationToken);
        if (_config.HuntGift.Length > 0 && await _mod.StaticData.FindTypeAsync(_config.HuntGift, cancellationToken) is { } gift)
            await _mod.Items.SendGiftAsync(hunter, gift.TypeId, 1, "Hunting season", $"hunt:{hunt.Payload.InstanceId}", cancellationToken);
        hunt.Context.AfterCommit(_ =>
        {
            _mod.Players.Find(hunter)?.Notify($"Hunt completed. You received {Isk(_config.HuntReward)}.");
            return Task.CompletedTask;
        });
    }

    private async Task<string?> RankingAsync(CancellationToken cancellationToken)
    {
        var hunters = (await _mod.Storage.ListAsync<long>(KillsPrefix, cancellationToken: cancellationToken)).OrderByDescending(entry => entry.Value).Take(5).ToArray();
        if (hunters.Length == 0)
            return "Nobody has destroyed an NPC yet.";
        var lines = new List<string>();
        foreach (var (key, kills) in hunters)
        {
            var name = await _mod.Players.NameOfAsync(long.Parse(key[KillsPrefix.Length..], CultureInfo.InvariantCulture), cancellationToken);
            lines.Add($"{lines.Count + 1}. {name ?? "Unknown"}: {kills}");
        }
        return string.Join('\n', lines);
    }

    private async Task<string?> ResetAsync(ModCommandCall call, CancellationToken cancellationToken)
    {
        var hunters = await _mod.Storage.ListAsync<long>(KillsPrefix, cancellationToken: cancellationToken);
        foreach (var (key, _) in hunters)
            await _mod.Storage.DeleteAsync(key, cancellationToken);
        return $"Cleared {hunters.Count} hunters.";
    }

    private async Task AnnounceRankingAsync(JobContext job, CancellationToken cancellationToken)
    {
        if (_mod.Players.Online.Count > 0 && await RankingAsync(cancellationToken) is { } ranking)
            job.AfterCommit(_ => { _mod.Players.Broadcast(ranking); return Task.CompletedTask; });
    }

    private static string Isk(decimal amount) => amount.ToString("N0", CultureInfo.InvariantCulture) + " ISK";
}
