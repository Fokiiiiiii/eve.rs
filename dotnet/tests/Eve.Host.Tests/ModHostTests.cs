using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Eve.Host.Modding;
using Eve.Macho;
using Eve.Marshal;
using Eve.Modding;
using Eve.Services;
using Npgsql;
using static Eve.Host.Tests.CharacterDisconnectHostTests;

namespace Eve.Host.Tests;

/// <summary>The mods in the real host: the client's calls go through its server, the events through its bus.</summary>
[Collection("host-composition")]
public sealed class ModHostTests : IDisposable
{
    private const long Now = 1_800_000_000_000;
    private const int JitaSystem = 30_000_142;
    private readonly string _mods = Directory.CreateTempSubdirectory("eve-mods-").FullName;

    // the server keeps the assemblies of a mod open until it exits
    public void Dispose()
    {
        try { Directory.Delete(_mods, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string SampleOutput
    {
        get
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            var tail = Path.Combine("bin", output.Parent!.Name, output.Name);
            for (var directory = output; directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "EveRs.slnx")))
                    return Path.Combine(directory.FullName, "samples", "Eve.SampleMod", tail);
            throw new InvalidOperationException("EveRs.slnx was not found");
        }
    }

    private void AddSample(string config)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_mods, "hunting")).FullName;
        foreach (var file in new[] { "mod.json", "Eve.SampleMod.dll", "Eve.SampleMod.deps.json" })
            File.Copy(Path.Combine(SampleOutput, file), Path.Combine(folder, file));
        File.WriteAllText(Path.Combine(folder, "config.json"), config);
    }

    private void AddFromTests<T>(string id, string extra = "") where T : IMod
    {
        var assembly = typeof(T).Assembly.Location;
        var folder = Directory.CreateDirectory(Path.Combine(_mods, id)).FullName;
        File.Copy(assembly, Path.Combine(folder, Path.GetFileName(assembly)));
        File.WriteAllText(Path.Combine(folder, "mod.json"),
            $$"""{ "id": "{{id}}", "name": "{{typeof(T).Name}}", "version": "1", "apiVersion": 1, "assembly": "{{Path.GetFileName(assembly)}}", "entry": "{{typeof(T).FullName}}"{{extra}} }""");
    }

    private static async Task DropAsync(NpgsqlDataSource source, string modId)
    {
        await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS mod_{modId} CASCADE");
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The answer of a command written in a chat channel.</summary>
    private static async Task<string> ChatAsync(ModHost mods, long character, string text)
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(mods.TryChat(character, text, reply => answer.TrySetResult(reply)), $"'{text}' was not taken as a command");
        return await answer.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task EventuallyAsync(string expected, Func<Task<string>> read)
    {
        var last = "";
        for (var until = DateTime.UtcNow.AddSeconds(20); DateTime.UtcNow < until; await Task.Delay(50))
            if ((last = await read()) == expected)
                return;
        Assert.Equal(expected, last);
    }

    private static int CountOf(PyValue value, string text) => value switch
    {
        PyStr or PyBytes => Text(value) == text ? 1 : 0,
        PyWString wide => wide.Value == text ? 1 : 0,
        PyTuple tuple => tuple.Items.Sum(item => CountOf(item, text)),
        PyList list => list.Items.Sum(item => CountOf(item, text)),
        PyDict dict => dict.Entries.Sum(entry => CountOf(entry.Value, text)),
        PyObject other => CountOf(other.Args, text),
        PyPackedRow row => row.Values.Sum(item => CountOf(item, text)),
        PyObjectEx extended => extended.List.Sum(item => CountOf(item, text)),
        _ => 0,
    };

    private static string? Text(PyValue value) => value switch { PyStr text => text.Value, PyBytes bytes => System.Text.Encoding.UTF8.GetString(bytes.Value.Span), _ => null };

    public sealed class WebhookMod : IMod
    {
        public Task InitializeAsync(IModContext mod, CancellationToken cancellationToken)
        {
            mod.Webhooks.Target("report");
            mod.Webhooks.Receive("notify", async (hook, work, token) =>
            {
                await mod.Storage.UpdateAsync<int>(work, "received", count => count + 1, token);
                await mod.Webhooks.EnqueueAsync(work, "report", hook.Body, token);
                if (hook.Body.GetProperty("fail").GetBoolean())
                    throw new InvalidOperationException();
            });
            return Task.CompletedTask;
        }
    }

    [PgFact]
    public async Task Webhook_receipts_and_jobs_commit_together_and_a_retry_keeps_its_id_after_restart()
    {
        AddFromTests<WebhookMod>("delivery");
        var secret = Guid.NewGuid().ToString();
        var url = new Uri("https://example.invalid/mods/delivery/notify");
        File.WriteAllText(Path.Combine(_mods, "delivery", "config.json"), JsonSerializer.Serialize(new
        {
            webhooks = new { report = new { url, secret }, notify = new { secret } },
        }));
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync(nowUnixMs: Now, modsDirectory: _mods);
        var hooks = rig.Gateway.Webhooks!;
        var unavailable = new ModExtensionTests.Receiver(HttpStatusCode.ServiceUnavailable);
        using var first = new HttpClient(unavailable);
        hooks.Transport = first;
        const string kind = "mod.delivery.webhook.report";
        using var rejected = ModWebhooks.Request(url, secret, ModWebhooks.Encode(new { fail = true }), Now / 1000);
        Assert.Equal(500, await ModExtensionTests.PostAsync(hooks, rejected));
        Assert.Empty(await rig.Scheduler.ListAsync(kind));
        using var request = ModWebhooks.Request(url, secret, ModWebhooks.Encode(new { fail = false }), Now / 1000);
        Assert.Equal(204, await ModExtensionTests.PostAsync(hooks, request));
        Assert.Equal(204, await ModExtensionTests.PostAsync(hooks, request));
        var identity = await unavailable.Seen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await EventuallyAsync("pending", async () => (await rig.Scheduler.ListAsync(kind)).Single().State);
        var job = Assert.Single(await rig.Scheduler.ListAsync(kind));
        Assert.Equal(Now + 1000, job.RunAtMs);
        Assert.DoesNotContain(secret, job.PayloadJson);
        Assert.DoesNotContain(url.Host, job.LastError);
        await rig.RestartAsync();
        var ok = new ModExtensionTests.Receiver(HttpStatusCode.NoContent);
        using var second = new HttpClient(ok);
        rig.Gateway.Webhooks!.Transport = second;
        Assert.Equal(204, await ModExtensionTests.PostAsync(rig.Gateway.Webhooks, request));
        rig.AdvanceTo(job.RunAtMs);
        rig.Scheduler.Wake();
        Assert.Equal(identity, await ok.Seen.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await EventuallyAsync("0", async () => (await rig.Scheduler.ListAsync(kind)).Count.ToString());
        await using var read = rig.Source.CreateCommand($"SELECT value::text FROM {rig.ModsSchema}.mod_values WHERE mod_id = 'delivery' AND key = 'received'");
        Assert.Equal("1", await read.ExecuteScalarAsync());
    }

    [PgFact]
    public async Task The_hunt_window_uses_the_registered_command_and_service()
    {
        AddSample("{}");
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync(nowUnixMs: Now, modsDirectory: _mods);
        var account = await rig.CreateAccountAsync();
        var pilot = await rig.CreateCharacterAsync(accountId: account);
        var session = new ClientSession { SessionId = 84_001, ClientId = 84_002, UserId = account };
        await rig.Registry.Lookup("charUnboundMgr")!.CallAsync(new ServiceCall { Method = "SelectCharacterID", Args = [new PyLong(pilot)], Session = session });
        Assert.Equal(ModHost.GameMasterOnly, await ChatAsync(rig.Mods!, pilot, "!huntplace"));
        Assert.Equal(ModHost.GameMasterOnly, await ChatAsync(rig.Mods!, pilot, "!huntsite 1"));
        var sink = new ModWindowTests.Sink(rendererOnly: true);
        session.Sink = sink;
        var service = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("modWindows"));
        await service.CallAsync(new ServiceCall { Session = session, Method = "Ready", Args = [new PyInt(1)] });
        Assert.True(rig.Mods!.TryChat(session, pilot, "!huntwindow", _ => { }));
        var token = await sink.Shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("hunt", sink.Payload.GetProperty("window").GetProperty("id").GetString());
        await service.CallAsync(new ServiceCall { Session = session, Method = "Answer", Args = [new PyStr(token), new PyStr("start"), new PyStr("{}")] });
        Assert.Equal("reward", sink.Payload.GetProperty("changed").GetString());
        Assert.Equal("You are on a hunt already.", await ChatAsync(rig.Mods!, pilot, "!hunt"));
    }

    [PgFact]
    public async Task The_sample_mod_pays_kills_once_runs_a_hunt_and_remembers_both_over_a_restart()
    {
        AddSample("""{ "bonusPerKill": 250.50, "huntKills": 2, "huntReward": 5000, "welcome": "Welcome, hunter" }""");
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync(nowUnixMs: Now, modsDirectory: _mods);
        Assert.Equal(["hunting"], rig.Mods!.Loaded.Select(mod => mod.Id));
        var account = await rig.CreateAccountAsync();
        var hunter = await rig.CreateCharacterAsync(accountId: account);
        await rig.FundAsync(hunter, 1000m);
        Task KillAsync(long character) => rig.Events.PublishAsync(GameTopics.NpcKilled, new { characterId = character, typeId = 23_707, profile = "probe", solarSystemId = JitaSystem, shipId = 5L, site = (long?)null });

        using var stop = new CancellationTokenSource();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var serving = rig.Server.ServeAsync(listener, stop.Token);
        try
        {
            using var front = await OpenFrontAsync(listener);
            var open = new SessionOpen(81_001, 81_002, (uint)account, 0, "127.0.0.1", "EN", "GB");
            await OpenSessionAsync(front, open);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.Call(open, 1, "charUnboundMgr", "SelectCharacterID", new PyLong(hunter)))));
            var welcome = await ReadNotificationAsync(front, "OnRemoteMessage");
            Assert.Equal("clientID", welcome.IdType);
            Assert.Equal("CustomNotify", Text(welcome.Args[0]));
            Assert.Equal("Welcome, hunter", Text(Assert.IsType<PyDict>(welcome.Args[1]).Entries.Single(entry => Text(entry.Key) == "notify").Value));

            await WaitUntilAsync(() => rig.Sessions.Of(hunter)?.SessionId == unchecked((long)open.SessionId));
            Assert.StartsWith("The hunt is on.", await ChatAsync(rig.Mods!, hunter, "!hunt"));
            Assert.Equal("You are on a hunt already.", await ChatAsync(rig.Mods!, hunter, "!HUNT  "));

            await KillAsync(hunter);
            var paid = await ReadNotificationAsync(front, "OnAccountChange");
            Assert.Equal(1250.50, Assert.IsType<PyReal>(paid.Args[2]).Value);
            await KillAsync(0); // nobody's kill counts for nobody
            await EventuallyAsync("You have destroyed 1 NPCs.", () => ChatAsync(rig.Mods!, hunter, "!kills"));
        }
        finally
        {
            await stop.CancelAsync();
            listener.Dispose();
            await serving;
        }

        await rig.RestartAsync();
        var session = new ClientSession { SessionId = 82_001, ClientId = 82_002, UserId = account };
        await rig.Registry.Lookup("charUnboundMgr")!.CallAsync(new ServiceCall { Method = "SelectCharacterID", Args = [new PyLong(hunter)], Session = session });
        Assert.Equal("You are on a hunt already.", await ChatAsync(rig.Mods!, hunter, "!hunt"));
        await KillAsync(hunter);
        await EventuallyAsync("You have destroyed 2 NPCs.", () => ChatAsync(rig.Mods!, hunter, "!kills"));

        var wallets = new Eve.Wallet.PgWalletStore(rig.Source, rig.WalletSchema);
        await EventuallyAsync("6501.00", async () => (await wallets.GetAsync(hunter))!.Isk.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
        var journal = await new Eve.Wallet.WalletTransactions(rig.Source, rig.WalletSchema).JournalAsync(hunter);
        Assert.Equal([250.50m, 250.50m, 5000m], journal.Select(entry => entry.Amount).Order());
        Assert.Contains(journal, entry => entry.Reason == "Hunt completed");

        // the ranking for a game master over the client's own command service, and nothing for others
        var name = (await rig.Characters.GetAsync(hunter))!.Name;
        Assert.Equal(Eve.Services.Slash.SlashService.NotGameMaster, Text(await SlashAsync(rig.Registry, session, "/top")));
        session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
        Assert.Equal($"1. {name}: 2", Text(await SlashAsync(rig.Registry, session, "/top")));
        Assert.Equal("Mods: Hunting season 1.0.0", Text(await SlashAsync(rig.Registry, session, "/mods")));
    }

    private static async Task<PyValue> SlashAsync(ServiceRegistry registry, ClientSession session, string text) =>
        await registry.Lookup("slash")!.CallAsync(new ServiceCall { Method = "SlashCmd", Args = [new PyStr(text)], Session = session });

    [PgFact]
    public async Task Each_part_of_the_api_works_in_the_host()
    {
        AddFromTests<ProbeMod>("probe_one");
        File.WriteAllText(Path.Combine(_mods, "probe_one", "config.json"), """{ "greeting": "configured", /* a comment */ }""");
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync(nowUnixMs: Now, modsDirectory: _mods);
        try
        {
            var mods = rig.Mods!;
            Assert.Single(mods.Loaded);
            var account = await rig.CreateAccountAsync();
            var pilot = await rig.CreateCharacterAsync(accountId: account);
            await rig.FundAsync(pilot, 100m);
            var session = new ClientSession { SessionId = 83_001, ClientId = 83_002, UserId = account };
            await rig.Registry.Lookup("charUnboundMgr")!.CallAsync(new ServiceCall { Method = "SelectCharacterID", Args = [new PyLong(pilot)], Session = session });
            Task<string> Chat(string text) => ChatAsync(mods, pilot, text);

            Assert.Equal("configured", await Chat("!greeting"));

            // commands: what is not one stays chat, a failure tells the player nothing about the inside
            Assert.False(mods.TryChat(pilot, "!unknown", _ => { }));
            Assert.False(mods.TryChat(pilot, "hello !greeting", _ => { }));
            Assert.False(mods.TryChat(pilot, "!", _ => { }));
            Assert.False(mods.TryChat(pilot + 1, "!greeting", _ => { }));
            Assert.Equal(ModHost.FailedCommand, await Chat("!break_it"));
            Assert.Equal("Not today.", await Chat("!refuse"));
            Assert.Equal(ModHost.GameMasterOnly, await Chat("!staff"));
            var help = await Chat("!help");
            Assert.Contains("!greeting: Tests greeting.", help);
            Assert.DoesNotContain("!staff", help);

            // player signals: a broken handler does not keep the next one from running
            session.ChangeLocally(("stationid", PyNone.Instance), ("solarsystemid", new PyInt(JitaSystem)));
            session.ChangeLocally(("solarsystemid", new PyInt(30_000_144)), ("solarsystemid2", new PyInt(30_000_144)));
            await EventuallyAsync("entered,undocked,system:30000144", () => Chat("!signals")); // a handler reads the state of now, so each step is awaited
            session.ChangeLocally(("solarsystemid", PyNone.Instance), ("solarsystemid2", new PyInt(JitaSystem)), ("stationid", new PyInt((int)rig.Station)));
            await EventuallyAsync($"entered,undocked,system:30000144,system:{JitaSystem},docked:{rig.Station}", () => Chat("!signals"));

            // the wallet: paid once per key, refused without funds
            Assert.Equal("150.25 False", await Chat("!pay 50.25 first"));
            Assert.Equal("150.25 True", await Chat("!pay 50.25 first"));
            Assert.Equal("There is not enough ISK in the wallet.", await Chat("!pay -1000 second"));

            // items: into the hangar of the station
            Assert.Equal("Tritanium in Jita", await Chat("!give Tritanium 500"));
            Assert.Equal("Tritanium in Jita", await Chat("!give 34 7"));
            Assert.Equal("No such type.", await Chat("!give \"No such thing\" 1"));
            Assert.Contains("must be 1 to 64", await Chat("!give Rifter 65"));
            Assert.Equal("Rifter in Jita", await Chat("!give Rifter 2"));
            var hangar = await new Eve.Inventory.PgItemStore(rig.Source, rig.InventorySchema).InLocationAsync(rig.Station, pilot);
            Assert.Equal(507, Assert.Single(hangar, item => item.TypeId == 34).Quantity);
            Assert.Equal(2, hangar.Count(item => item.TypeId == 587 && item.Singleton));

            Assert.Equal("7", await Chat("!take 34 500"));
            Assert.Equal("There are not 8 Tritanium in the hangar.", await Chat("!take 34 8"));
            Assert.Equal("0", await Chat("!take 34 7"));
            Assert.Equal("There are not 1 Rifter in the hangar.", await Chat("!take 587 1")); // assembled ships stay
            Assert.Equal(["Rifter", "Rifter"], (await new Eve.Inventory.PgItemStore(rig.Source, rig.InventorySchema).InLocationAsync(rig.Station, pilot)).Select(item => item.TypeId == 587 ? "Rifter" : "other"));

            // a gift waits in the redeeming queue of the account, once
            Assert.Equal("True", await Chat("!gift first"));
            Assert.Equal("False", await Chat("!gift first"));
            var tokens = Assert.IsType<PyObjectEx>(await rig.Registry.Lookup("userSvc")!.CallAsync(new ServiceCall { Method = "GetRedeemTokens", Args = [], Session = session }));
            var gift = Assert.IsType<PyPackedRow>(Assert.Single(tokens.List));
            PyValue Of(string field) => gift.Values[Array.FindIndex(gift.Descriptor.Columns.ToArray(), column => column.Name == field)];
            Assert.Equal((34d, 77d, "A gift"), (Eve.Macho.JsSemantics.ToNumber(Of("typeID")), Eve.Macho.JsSemantics.ToNumber(Of("quantity")), Assert.IsType<PyWString>(Of("label")).Value));

            // skills and standings
            Assert.Equal("0 4 500", await Chat("!skill 4"));
            Assert.Equal("4 1 1000", await Chat("!skill 1"));
            Assert.Equal("The level of a skill is 0 to 5.", await Chat("!skill 6"));
            Assert.Equal("1.5 1.5 0", await Chat("!standing 1.5"));
            Assert.Equal("10 10 0", await Chat("!standing 20"));
            Assert.Equal("There is not enough ISK in the wallet.", await Chat("!all_or_nothing"));
            Assert.Equal("nothing", await Chat("!read half"));
            Assert.Equal("1 1 1500", await Chat("!skill 1")); // the points of the refused work were not given
            Assert.Equal("5 5 0", await Chat("!standing -5"));

            // a mail of the game, once
            Assert.Equal("True", await Chat("!mail first"));
            Assert.Equal("False", await Chat("!mail first"));
            Assert.Equal("True", await Chat("!mail second"));
            var synced = await rig.Registry.Lookup("mailMgr")!.CallAsync(new ServiceCall { Method = "SyncMail", Args = [PyNone.Instance, PyNone.Instance], Session = session });
            Assert.Equal(2, CountOf(synced, "Probe"));

            // NPCs need a ship in space
            Assert.Equal("The character is not in space.", await Chat("!space_npc Guristas"));

            // storage: two changes at once are both kept
            await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Chat("!count")));
            Assert.Equal("21", await Chat("!count"));

            // jobs, own events and content
            Assert.True(mods.TryChat(pilot, "!later from the job", _ => { }));
            Assert.True(mods.TryChat(pilot, "!shout from the event", _ => { }));
            await EventuallyAsync("from the event", () => Chat("!read event"));
            await EventuallyAsync("from the job", () => Chat("!read job"));
            Assert.Equal("True", await Chat("!task"));
            await EventuallyAsync("probe_one.task", () => Chat("!read content"));
            Assert.Equal(3_600_000, (await rig.Scheduler.FindAsync("mod.probe_one.tick", "every"))!.EveryMs);

            // calls of the client: the mod's own service, a filter around it and around one of the server; no service of the server is replaced
            var invoke = mods.Invoker!;
            ValueTask<PyValue> Call(string service, string method, string argument) =>
                invoke(rig.Registry.Lookup(service)!, new ServiceCall { Method = method, Args = [new PyStr(argument)], Session = session });
            Assert.Equal(new PyTuple([new PyStr("outer"), new PyStr("changed")]), await Call("probeEcho", "Echo", "said"));
            Assert.Equal(new PyStr("answered by the probe"), await Call("slash", "ReportSlashCommandUsage", "answer"));
            Assert.IsType<PyNone>(await Call("slash", "ReportSlashCommandUsage", "pass"));
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(async () => await Call("slash", "ReportSlashCommandUsage", "refuse"));
            Assert.True(refusal.Error.IsUserError);
            Assert.IsType<Eve.Services.Slash.SlashService>(rig.Registry.Lookup("slash"));

            Assert.Equal("probe_one", await Chat("!read started"));
            await rig.RestartAsync();
            await using var stopped = rig.Source.CreateCommand($"SELECT value::text FROM {rig.ModsSchema}.mod_values WHERE mod_id = 'probe_one' AND key = 'stopped'");
            Assert.Equal("\"probe_one\"", await stopped.ExecuteScalarAsync());
        }
        finally
        {
            await DropAsync(rig.Source, "probe_one");
        }
    }

    [PgFact]
    public async Task A_failing_mod_leaves_nothing_behind_and_the_server_starts_without_it()
    {
        AddFromTests<BrokenMod>("broken_mod");
        AddFromTests<ProbeMod>("follower", """, "dependencies": ["broken_mod"]""");
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync(nowUnixMs: Now, modsDirectory: _mods);
        var mods = rig.Mods!;
        Assert.Empty(mods.Loaded);
        Assert.Null(mods.Invoker);
        Assert.False(mods.CommandTaken("broken"));
        Assert.DoesNotContain(await rig.Events.StatusAsync(), subscriber => subscriber.Name.StartsWith("mod.", StringComparison.Ordinal));

        var previous = Environment.GetEnvironmentVariable("EVE_MODS_STRICT");
        Environment.SetEnvironmentVariable("EVE_MODS_STRICT", "1");
        try
        {
            var error = await Assert.ThrowsAsync<ModLoadException>(() => CharacterHostTests.CharacterHostRig.CreateAsync(nowUnixMs: Now, modsDirectory: _mods));
            Assert.Contains("broken on purpose", error.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("EVE_MODS_STRICT", previous);
        }
    }

    [PgFact]
    public async Task Events_are_no_longer_kept_for_a_mod_that_was_taken_away()
    {
        AddSample("{}");
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync(nowUnixMs: Now, modsDirectory: _mods);
        await EventuallyAsync("4", async () =>
            (await rig.Events.StatusAsync()).Count(subscriber => subscriber.Name.StartsWith("mod.hunting.", StringComparison.Ordinal)).ToString());
        var others = (await rig.Events.StatusAsync()).Count - 4;

        File.WriteAllText(Path.Combine(_mods, "hunting", "mod.json"), File.ReadAllText(Path.Combine(SampleOutput, "mod.json")).Replace("\"apiVersion\"", "\"enabled\": false, \"apiVersion\""));
        await rig.RestartAsync();

        Assert.Empty(rig.Mods!.Loaded);
        var left = await rig.Events.StatusAsync();
        Assert.DoesNotContain(left, subscriber => subscriber.Name.StartsWith("mod.", StringComparison.Ordinal));
        Assert.True(left.Count >= others);
    }

    [Fact]
    public void The_payloads_of_the_api_read_what_the_server_publishes()
    {
        static T Read<T>(object published) => new Eve.Events.DomainEvent(1, "t", null, JsonSerializer.Serialize(published, new JsonSerializerOptions(JsonSerializerDefaults.Web)), 0).Payload<T>()!;

        var loss = Read<ShipDestroyedEvent>(new Eve.Services.Space.ShipKillmailEvent(1, 2, 3, 4, 5, 587, JitaSystem, Now, 12.5, 77,
            [new Eve.Services.Space.ShipKillmailAttacker(9, 8, 7, 6, 77, 588, 3, 12.5, 2, 1)], []));
        Assert.Equal((1L, 5L, 587, JitaSystem, 9L), (loss.CharacterId, loss.ShipId, loss.ShipTypeId, loss.SolarSystemId, loss.FinalBlow!.CharacterId));

        var mission = Read<AgentMissionEvent>(new Eve.Agents.AgentMissionChange(1, 2, Eve.Agents.AgentMissionState.Accepted, Eve.Agents.AgentMissionState.Completed, "completed", "r", 3));
        Assert.Equal(new AgentMissionEvent(1, 2, 3), mission);

        var job = Read<IndustryJobEvent>(new Eve.Services.Core.IndustryJobChangedEvent(1, 2, 3, 4, 101, 6, "o"));
        Assert.Equal(new IndustryJobEvent(1, 2, 3, 4, 101, 6), job);

        var structure = Read<StructureStateEvent>(new Eve.Structures.StructureStateChanged(1, 2, 3, 4, new Eve.Structures.StructureTimerInfo(0, 0, 0), false, "destroyed", 5, 6));
        Assert.Equal(new StructureStateEvent(1, 2, 3, 4, 5, 6, "destroyed"), structure);

        Assert.Equal((GameTopics.ShipDestroyed, GameTopics.MissionAccepted, GameTopics.MissionCompleted, GameTopics.IndustryJobChanged, GameTopics.StructureStateChanged, GameTopics.StructureAttacked, GameTopics.NpcKilled),
            (Eve.Services.Space.ShipKillmailEvent.Topic, Eve.Agents.AgentMissionStore.AcceptedTopic, Eve.Agents.AgentMissionStore.CompletedTopic, Eve.Services.Core.IndustryJobEvents.Changed,
                Eve.Structures.StructureTimers.StateChangedTopic, Eve.Structures.StructureTimers.UnderAttackTopic, Eve.Services.Space.Beacons.AnalysisBeaconDirector.NpcKilledTopic));
    }
}
