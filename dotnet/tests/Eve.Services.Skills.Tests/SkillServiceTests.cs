using System.Text.Json.Nodes;
using Eve.Data;
using Eve.Macho;
using Eve.Marshal;
using Eve.Skills;
using Eve.Services;
using Npgsql;

namespace Eve.Services.Skills.Tests;

/// <summary>Skips a test, loudly, when there is no PostgreSQL to test against (see tools/dev/pg18.sh).</summary>
public sealed class PgFactAttribute : FactAttribute
{
    public PgFactAttribute()
    {
        if (Rig.Url is null)
        {
            Skip = "EVE_PG_URL is not set (see tools/dev/pg18.sh)";
        }
    }
}

internal sealed class Capture : IPacketSink
{
    public List<PyValue> Sent { get; } = [];

    public void Send(PyValue packet) => Sent.Add(packet);
}

/// <summary>The skill services over a scratch schema and a small catalog.</summary>
internal sealed class Rig : IAsyncDisposable
{
    public static readonly string? Url = Environment.GetEnvironmentVariable("EVE_PG_URL");

    public const long ClockMs = 1_700_000_000_123;

    public static readonly SkillCatalog Catalog = new(
        [new SkillType(3300, "Gunnery", 255, "Gunnery", true, 1), new SkillType(3301, "Small Hybrid Turret", 255, "Gunnery", true, 1), new SkillType(3315, "Repair Systems", 1210, "Armor", false, 4)],
        new Dictionary<int, IReadOnlyList<StartingSkill>>(),
        alphaMaxLevelsByRace: new Dictionary<int, IReadOnlyDictionary<int, int>>
        {
            [1] = new Dictionary<int, int> { [3300] = 5, [3301] = 1, [3315] = 5 },
        });

    private readonly string _schema = $"sks_{Guid.NewGuid():N}"[..20];

    private Rig(NpgsqlDataSource source, SkillCatalog catalog, TrainingSettings? settings = null,
            Eve.Scheduler.LocalTimers? localTimers = null, bool scheduleAnnouncer = false, Func<long, bool>? isAlphaClone = null, Eve.Dogma.DogmaStatic? loadedDogma = null)
    {
        Source = source;
        CatalogForTest = catalog;
        Store = new PgSkillStore(source, _schema);
        ItemStore = new Eve.Inventory.PgItemStore(source, _schema + "i");
        WalletStore = new Eve.Wallet.PgWalletStore(source, _schema + "w");
        Wallet = new Eve.Wallet.WalletTransactions(source, _schema + "w");
        Dogma = loadedDogma ?? TestDogma();
        Training = new CharacterTraining(source, CatalogForTest, Store, new PgTrainingStore(source, _schema),
            settings ?? new TrainingSettings { Attribute = Store.LearningAttribute }, () => Now);
        Sessions = new CharacterSessions();
        Announcer = new TrainingAnnouncer(Training, CatalogForTest, Sessions, null, () => Now,
            schedule: scheduleAnnouncer, localTimers: localTimers);
        Announcer.Attach();
        Handler = new SkillHandlerService(
            Store, CatalogForTest, Training, new Eve.Characters.PgCharacterStore(source, _schema + "c"), ItemStore, Dogma, Announcer, () => Now,
            SkillHandlerService.CreateAugmentationReader(ItemStore, Dogma, Store, () => Now, () => 0d),
            () => 0d, Wallet, isAlphaClone);
        Door = new SkillMgr2Service();
        Hook = new SkillsLoginHook(Training, CatalogForTest, Characters, Sessions, Announcer, () => Now);
    }

    public long CharacterId { get; private set; }

    public SkillCatalog CatalogForTest { get; }

    private static Eve.Dogma.DogmaStatic TestDogma() => new([new Eve.Dogma.AttributeDef(38, "capacity", 0, true, true, 0)], [
        new Eve.Dogma.EffectDef(7000, "implantMemory", Eve.Dogma.EffectDef.Passive,
            [new Eve.Dogma.Modifier(Eve.Dogma.ModifierFunc.Item, "charID", Eve.Dogma.Operation.ModAdd, 166, 177)]),
        // an implant that adds its bonus (attribute 9950) to the smuggling chance (445) of its pilot
        new Eve.Dogma.EffectDef(7003, "implantSmuggling", Eve.Dogma.EffectDef.Passive,
            [new Eve.Dogma.Modifier(Eve.Dogma.ModifierFunc.Item, "charID", Eve.Dogma.Operation.ModAdd, 445, 9950)]),
        new Eve.Dogma.EffectDef(7001, "boosterPrimary", Eve.Dogma.EffectDef.Activation,
            [new Eve.Dogma.Modifier(Eve.Dogma.ModifierFunc.Item, "charID", Eve.Dogma.Operation.ModAdd, 164, 1126)]),
        new Eve.Dogma.EffectDef(7004, "boosterSelfModifier", Eve.Dogma.EffectDef.Activation,
            [new Eve.Dogma.Modifier(Eve.Dogma.ModifierFunc.Item, "itemID", Eve.Dogma.Operation.ModAdd, 9999, 1127)])
            { ChanceAttributeId = 9999 },
        new Eve.Dogma.EffectDef(7002, "boosterSideEffect", Eve.Dogma.EffectDef.Activation,
            [new Eve.Dogma.Modifier(Eve.Dogma.ModifierFunc.Item, "charID", Eve.Dogma.Operation.ModAdd, 165, 1127)])
            { ChanceAttributeId = 9999 },
    ], [
        // SDE 3396210: Memory Augmentation - Basic (9941), categoryImplant, implantness=2, memoryBonus=3.
        new Eve.Dogma.TypeDef(9941, 745, 20, new Dictionary<int, double> { [331] = 2, [177] = 3 }, [7000]),
        new Eve.Dogma.TypeDef(9942, 745, 20, new Dictionary<int, double> { [331] = 2, [9950] = 0.25 }, [7003]),
        // Pinned client dogma constants: boosterness=1087 and boosterDuration=330.
        new Eve.Dogma.TypeDef(2838, 988, 20, new Dictionary<int, double>
        {
            [1087] = 1, [330] = 60_000, [1126] = 4, [1127] = -2, [9999] = 0.5,
        }, [7001, 7002]),
        new Eve.Dogma.TypeDef(91_009, 988, 20, new Dictionary<int, double>
        {
            [1087] = 2, [330] = 60_000, [1126] = 2, [1127] = -1, [9999] = 0.5,
        }, [7001, 7004]),
        new Eve.Dogma.TypeDef(23, 12, 0, new Dictionary<int, double> { [38] = 100 }, []),
        new Eve.Dogma.TypeDef(91_010, 25, 6, new Dictionary<int, double>(), []),
    ], groupNames: new Dictionary<int, string> { [12] = "Cargo Container" },
        categoryNames: new Dictionary<int, string> { [6] = "Ship" });

    /// <summary>The clock of the rig: it stands still until a test moves it.</summary>
    public long Now = ClockMs;

    public void Wait(TimeSpan time) => Now += (long)time.TotalMilliseconds;

    public CharacterTraining Training { get; }

    public CharacterSessions Sessions { get; }

    public TrainingAnnouncer Announcer { get; }

    public Eve.Characters.PgCharacterStore Characters => new(Source, _schema + "c");
    public NpgsqlDataSource Source { get; }

    public string SchemaForTest => _schema;

    public PgSkillStore Store { get; }

    public Eve.Inventory.PgItemStore ItemStore { get; }
public Eve.Wallet.PgWalletStore WalletStore { get; }
    public Eve.Wallet.WalletTransactions Wallet { get; }

    public Eve.Dogma.DogmaStatic Dogma { get; }

    public SkillHandlerService Handler { get; }

    public SkillMgr2Service Door { get; }

    public SkillsLoginHook Hook { get; }

    public static async Task<Rig> CreateAsync(TrainingSettings? settings = null,
            Eve.Scheduler.LocalTimers? localTimers = null, bool scheduleAnnouncer = false,
            Func<long, bool>? isAlphaClone = null, bool useCurrentSdeCatalog = false, int accountId = 34,
            bool cloneStateAvailable = true, int characterRaceId = 1, SkillCatalog? fixtureCatalog = null,
            Eve.Dogma.DogmaStatic? fixtureDogma = null)
        {
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url!));
            var catalog = fixtureCatalog ?? Catalog;
            var loadedDogma = fixtureDogma;
            if (useCurrentSdeCatalog)
            {
                var sde = new Eve.Sde.SdeReader(source);
                if (await sde.BuildAsync() is null)
                    throw new InvalidOperationException("The seeded SDE is required for this skills test.");
                catalog = await SkillCatalog.LoadAsync(sde);
                loadedDogma = await Eve.Dogma.DogmaStatic.LoadAsync(sde);
            }
            var cloneState = cloneStateAvailable ? isAlphaClone ?? (_ => false) : null;
            var rig = new Rig(source, catalog, settings, localTimers, scheduleAnnouncer, cloneState, loadedDogma);
            await PgSkillStore.MigrateAsync(source, rig._schema);
            await Eve.Characters.PgCharacterStore.MigrateAsync(source, rig._schema + "c");
            await Eve.Inventory.PgItemStore.MigrateAsync(source, rig._schema + "i");
            await Eve.Wallet.PgWalletStore.MigrateAsync(source, rig._schema + "w");
            rig.CharacterId = await rig.CreateCharacterAsync("Skills Test Character", accountId, characterRaceId);
            return rig;
        }

    public async Task GrantAsync(long characterId, params (int Type, int Level, long Points)[] skills)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Store.GrantAsync(connection, transaction, characterId, skills.Select(s => new CharacterSkill(s.Type, s.Level, s.Points)).ToList());
        await transaction.CommitAsync();
    }

    public async Task GrantTrackedAsync(long characterId, params (int Type, int Level, long Points)[] skills)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Store.GrantAsync(connection, transaction, characterId,
            skills.Select(s => new CharacterSkill(s.Type, s.Level, s.Points)).ToList(),
            trackRecentChanges: true);
        await transaction.CommitAsync();
    }

    public async Task<long> GrantFreeSkillPointsAsync(long characterId, long points)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var balance = await Store.GrantFreeSkillPointsAsync(connection, transaction, characterId, points);
        await transaction.CommitAsync();
        return balance;
    }

    public async Task<long> CreateItemAsync(Eve.Inventory.NewItem item)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var itemId = await ItemStore.CreateAsync(connection, transaction, item);
        await transaction.CommitAsync();
        return itemId;
    }

    public async Task<long> CreateCharacterAsync(string name, int accountId = 34, int raceId = 1)
        {
            await using var connection = await Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var characterId = await Characters.InsertAsync(connection, transaction,
                new Eve.Characters.NewCharacter(accountId, name, 0, raceId, 1, 1, 11, 1376,
                    1000044, null, 60_000_001, 30_000_001, 20_000_001, 10_000_001, null, null));
            await transaction.CommitAsync();
            return characterId;
        }

public async Task FundWalletAsync(long ownerId, decimal isk)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await WalletStore.OpenAsync(connection, transaction, ownerId, isk, 0);
        await transaction.CommitAsync();
    }

    public static (ClientSession Session, Capture Sink) Session(long? characterId, long userId = 34)
    {
        var sink = new Capture();
        var session = new ClientSession(sink) { SessionId = 26_859_804_000_001, ClientId = 34_065_450, UserId = userId };
        session.Set("stationid", new PyInt(60_000_001));
        if (characterId is { } id)
        {
            session.CharacterId = id;
        }
        return (session, sink);
    }

    public static async Task<PyValue> CallAsync(IService service, ClientSession session, string method, params PyValue[] args) =>
        await service.CallAsync(new ServiceCall { Method = method, Args = args, Session = session });

    public async ValueTask DisposeAsync()
    {
        await using var command = Source.CreateCommand($"DROP SCHEMA IF EXISTS {_schema} CASCADE; DROP SCHEMA IF EXISTS {_schema}c CASCADE; DROP SCHEMA IF EXISTS {_schema}i CASCADE; DROP SCHEMA IF EXISTS {_schema}w CASCADE");
        await command.ExecuteNonQueryAsync();
        await Source.DisposeAsync();
    }
}

public class SkillWireTests
{
    [Fact]
    public void A_skill_item_id_is_made_from_the_character_and_the_type_as_the_reference_makes_it()
    {
        Assert.Equal(14_000_003_803_300, SkillWire.ItemId(140_000_038, 3300)); // recorded
        Assert.Equal(14_000_007_403_315, SkillWire.ItemId(140_000_074, 3315)); // recorded
        Assert.NotEqual(SkillWire.ItemId(140_000_038, 3301), SkillWire.ItemId(140_000_039, 3301));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(100_000)]
    public void A_type_that_would_run_into_the_next_characters_ids_is_refused(int typeId) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => SkillWire.ItemId(1, typeId));

    [Fact]
    public void The_notification_carries_the_bytes_the_reference_sent_for_the_same_skill()
    {
        // OnServerSkillsChanged as recorded from the reference for character 140000022: Gunnery at level 4, 45255 points
        var recorded = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "scenarios", "login_to_character.json")))!;
        var packet = recorded["afterSelect"]!.AsArray()
            .Select(entry => entry!["$tuple"]!.AsArray())
            .Single(packet =>
                packet[0]!.GetValue<int>() == 12 &&
                packet[2]!["args"]!["$tuple"]![1]!.GetValue<string>() == "OnServerSkillsChanged");
        var buffer = Convert.FromHexString((string)packet[4]!["$tuple"]![0]!["$tuple"]![1]!["$buffer"]!);

        var decoded = (PyTuple)MarshalCodec.Decode(buffer);
        var time = ((PyLong)((PyTuple)((PyTuple)decoded.Items[1]).Items[1]).Items[2]).Value;

        var entry = SkillWire.EntryDictionary(140_000_022, Rig.Catalog, [new CharacterSkill(3300, 4, 45_255)]);
        var built = ClientNotification.Build(34, MachoMessage.ProxyNodeId, "OnServerSkillsChanged", "charid", [entry, PyNone.Instance, new PyLong(time)], 0);

        var sent = (PyTuple)((PyObject)built).Args;
        var inner = (PyBuffer)((PyTuple)((PyTuple)sent.Items[4]).Items[0]).Items[1];
        Assert.Equal(buffer, inner.Value.ToArray());
    }
}

public class ClientNotificationTests
{
    [Fact]
    public void A_notification_has_the_shape_the_reference_sends_and_counts_from_zero()
    {
        var (session, sink) = Rig.Session(140_000_038);
        session.SendNotification("OnServerSkillsChanged", "charid", new PyInt(1), PyNone.Instance);
        session.SendNotification("OnServerSkillsChanged", "charid", new PyInt(2));

        var first = (PyTuple)((PyObject)sink.Sent[0]).Args;
        Assert.Equal(14, first.Items.Count);
        Assert.Equal(new PyInt(12), first.Items[0]);
        Assert.Equal(new PyTuple([new PyInt(1), new PyInt(65_450), PyNone.Instance, PyNone.Instance]), ((PyObject)first.Items[1]).Args);
        Assert.Equal(new PyTuple([new PyInt(4), new PyStr("OnServerSkillsChanged"), new PyList([]), new PyStr("charid")]), ((PyObject)first.Items[2]).Args);
        Assert.Equal(new PyInt(34), first.Items[3]);
        Assert.Equal(new PyDict([new(new PyStr("sn"), new PyInt(0))]), first.Items[5]);
        Assert.All(first.Items.Skip(6), item => Assert.Equal(PyNone.Instance, item));
        Assert.Equal(new PyDict([new(new PyStr("sn"), new PyInt(1))]), ((PyTuple)((PyObject)sink.Sent[1]).Args).Items[5]);

        // the arguments are a marshalled stream of their own: (0, (1, args))
        var inner = (PyBuffer)((PyTuple)((PyTuple)first.Items[4]).Items[0]).Items[1];
        var decoded = (PyTuple)MarshalCodec.Decode(inner.Value.ToArray());
        Assert.Equal(new PyInt(0), decoded.Items[0]);
        var args = (PyTuple)((PyTuple)decoded.Items[1]).Items[1];
        Assert.Equal(2, args.Items.Count);
        Assert.Equal(new PyInt(1), args.Items[0]);
    }

    [Fact]
    public async Task Concurrent_notifications_are_each_numbered_once()
    {
        var (session, sink) = Rig.Session(1);
        await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => session.SendNotification("OnX", "charid"))));
        var numbers = sink.Sent.Select(p => ((PyInt)((PyDict)((PyTuple)((PyObject)p).Args).Items[5]).Entries[0].Value).Value).ToArray();
        Assert.Equal(Enumerable.Range(0, 200).Select(i => (long)i), numbers);
    }
}

public class SkillHandlerTests
{

    private static string CustomNotifyOf(MachoWrappedException error)
        {
            var payload = Assert.IsType<PyObjectEx>(error.Error.Payload);
            var header = Assert.IsType<PyTuple>(payload.Header);
            var details = Assert.IsType<PyTuple>(header.Items[1]);
            var values = Assert.IsType<PyDict>(details.Items[1]);
            var notify = Assert.Single(values.Entries, entry => JsSemantics.StringValue(entry.Key) == "notify").Value;
            return Assert.IsType<PyStr>(notify).Value;
        }

[PgFact]
    public async Task Direct_skill_purchase_charges_the_published_list_price_and_injects_the_skill()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var characterId = rig.CharacterId;
        var skill = rig.CatalogForTest.Skills.Single(type => type.TypeId == 3300);
        Assert.True(skill.AvailableForPurchase);
        Assert.True(skill.BasePrice > 0);
        await rig.FundWalletAsync(characterId, 10_000_000m);
        var session = Rig.Session(characterId).Session;
        var price = decimal.Round(skill.BasePrice * 1.3m, 2, MidpointRounding.AwayFromZero);
        Assert.Equal(PyBool.True, await Rig.CallAsync(rig.Handler, session, "IsSkillAvailableForPurchase", new PyInt(skill.TypeId)));
        Assert.Equal(Py.Number((double)(skill.BasePrice * 1.3m)), await Rig.CallAsync(rig.Handler, session, "GetDirectPurchasePrice", new PyInt(skill.TypeId)));

        var result = Assert.IsType<PyTuple>(await Rig.CallAsync(rig.Handler, session, "PurchaseSkills", new PyList([new PyInt(skill.TypeId)])));
        Assert.Equal([new PyInt(skill.TypeId)], result.Items);
        Assert.Contains(await rig.Store.ForCharacterAsync(characterId), trained => trained.TypeId == skill.TypeId && trained.Level == 0);
        var journal = await rig.Wallet.JournalAsync(characterId);
        var debit = Assert.Single(journal, entry => entry.OperationKey.Contains("skill-purchase", StringComparison.Ordinal));
        Assert.Equal(141, debit.RefTypeId);
        Assert.Equal(0, debit.CounterpartyId);
        Assert.Equal((long?)skill.TypeId, debit.ReferenceId);
        Assert.Equal(-price, debit.Amount);
    }

    [PgFact]
    public async Task Skill_catalog_maps_the_current_sde_skill_injector_item_names()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var catalog = rig.CatalogForTest;

        Assert.Equal<int?>(670, catalog.ItemTypeId("Capsule"));
        Assert.Equal<int?>(40519, catalog.ItemTypeId("Skill Extractor"));
        Assert.Equal<int?>(40520, catalog.ItemTypeId("Large Skill Injector"));
        Assert.Equal<int?>(45635, catalog.ItemTypeId("Small Skill Injector"));
        Assert.Equal<int?>(46375, catalog.ItemTypeId("Daily Alpha Injector"));
        Assert.Null(catalog.ItemTypeId("Daily Alpha Skill Injector"));
        Assert.Null(catalog.ItemTypeId("Skill Injector"));
    }

    [PgFact]
    public async Task Skill_bulk_item_operations_refuse_more_than_500_raw_entries_before_mutation()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var characterId = rig.CharacterId;
        const long station = 60_000_001;
        var session = Rig.Session(characterId).Session;
        session.Set("stationid", new PyInt(station));

        var itemIds = new PyList([.. Enumerable.Range(1, 501).Select(id => (PyValue)new PyLong(id))]);
        var injectionError = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", itemIds));
        Assert.Equal("SkillBulkLimitExceeded", injectionError.Error.UserErrorMessage);
        Assert.Empty(await rig.Store.ForCharacterAsync(characterId));

        var capsuleType = rig.CatalogForTest.ItemTypeId("Capsule");
        var extractorType = rig.CatalogForTest.ItemTypeId("Skill Extractor");
        var injectorType = rig.CatalogForTest.ItemTypeId("Large Skill Injector");
        Assert.NotNull(capsuleType);
        Assert.NotNull(extractorType);
        Assert.NotNull(injectorType);
        var capsule = await rig.CreateItemAsync(new Eve.Inventory.NewItem(capsuleType.Value, characterId, station, 4, 1, true));
        var extractor = await rig.CreateItemAsync(new Eve.Inventory.NewItem(extractorType.Value, characterId, station, 4, 1, true));
        session.Set("shipid", new PyLong(capsule));
        var targets = new PyDict([.. Enumerable.Range(1, 501).Select(typeId =>
            new KeyValuePair<PyValue, PyValue>(new PyInt(typeId), new PyLong(long.MaxValue))) ]);

        var extractionError = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Rig.CallAsync(rig.Handler, session, "ExtractSkills", new PyLong(extractor), targets));
        Assert.Equal("SkillBulkLimitExceeded", extractionError.Error.UserErrorMessage);
        Assert.NotNull(await rig.ItemStore.GetAsync(extractor));
        Assert.DoesNotContain(await rig.ItemStore.InLocationAsync(station, characterId), item => item.TypeId == injectorType.Value);
    }

[PgFact]
    public async Task Injecting_a_skill_book_consumes_it_in_a_station_structure_or_active_ship()
    {
        foreach (var (location, sessionField, flag) in new (long, string, int)[]
            { (60_000_001, "stationid", 4), (1_000_000_000_001, "structureid", 4), (90_000_001, "shipid", 5) })
        {
            await using var rig = await Rig.CreateAsync();
            var characterId = rig.CharacterId;
            var skill = Rig.Catalog.Skills.First(type => type.Published);
            var book = await rig.CreateItemAsync(new Eve.Inventory.NewItem(skill.TypeId, characterId, location, flag, 1, true));
            var session = Rig.Session(characterId).Session;
            session.Set("stationid", PyNone.Instance);
            session.Set(sessionField, new PyLong(location));

            var result = Assert.IsType<PyList>(await Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
            Assert.Equal([new PyInt(skill.TypeId)], result.Items);
            Assert.Null(await rig.ItemStore.GetAsync(book));
            Assert.Contains(await rig.Store.ForCharacterAsync(characterId), trained => trained.TypeId == skill.TypeId && trained.Level == 0);
        }
    }

[PgFact]
    public async Task Skill_wire_reads_keep_the_queue_start_points_and_the_total_includes_elapsed_training()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        var (session, sink) = Rig.Session(character);
        await rig.GrantAsync(character, (3301, 1, 250));
        var saved = Assert.IsType<QueueSaved>(await rig.Training.StartAsync(character, 34, 3301, 2, [character]));
        rig.Wait(TimeSpan.FromMinutes(1));

        foreach (var method in new[] { "GetSkills", "GetAllSkills" })
        {
            var skills = Assert.IsType<PyDict>(await Rig.CallAsync(rig.Handler, session, method));
            var entry = Assert.IsType<PyObjectEx>(Assert.Single(skills.Entries).Value);
            var args = (PyTuple)((PyTuple)entry.Header).Items[1];
            Assert.Equal(new PyInt(saved.Update.View.Current!.StartPoints), args.Items[2]);
        }
        Assert.Equal(new PyInt(280), await Rig.CallAsync(rig.Handler, session, "GetSkillPoints"));
        await rig.Hook.OnCharacterEnteredAsync(session, character, CancellationToken.None);
        var login = Assert.Single(Notes.Of(sink), note => note.Name == "OnServerSkillsChanged");
        var loginEntry = Assert.IsType<PyObjectEx>(Assert.Single(Assert.IsType<PyDict>(login.Args[0]).Entries).Value);
        var loginArgs = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(loginEntry.Header).Items[1]);
        Assert.Equal(new PyInt(250), loginArgs.Items[2]);
    }

    [PgFact]
    public async Task Queue_edit_counts_only_remaining_time_and_keeps_the_running_head()
    {
        const int typeId = 3300;
        var catalog = new SkillCatalog([new(typeId, "Training skill", 1, "Test", true, 616)],
            new Dictionary<int, IReadOnlyList<StartingSkill>>());
        await using var rig = await Rig.CreateAsync(fixtureCatalog: catalog);
        var character = rig.CharacterId;
        await rig.GrantAsync(character, (typeId, 0, 0));
        var entries = Enumerable.Range(1, 5).Select(level => new QueueEntry(typeId, level)).ToArray();
        var initial = Assert.IsType<QueueSaved>(await rig.Training.SaveQueueAsync(character, 34, entries[..4], true, [character]));
        var extended = Assert.IsType<QueueSaved>(await rig.Training.SaveQueueAsync(character, 34, entries, true, [character]));
        Assert.Equal(initial.Update.View.State.ActiveStart, extended.Update.View.State.ActiveStart);
        rig.Wait(TimeSpan.FromHours(10));

        var saved = Assert.IsType<QueueSaved>(await rig.Training.SaveQueueAsync(character, 34, entries, true, [character]));
        Assert.Equal(initial.Update.View.State.ActiveStart, saved.Update.View.State.ActiveStart);
        Assert.Equal(18_000, Assert.Single(saved.Update.View.Skills).SkillPoints);
        Assert.Equal(0, Assert.Single(await rig.Store.ForCharacterAsync(character)).SkillPoints);
    }

    [PgFact]
    public async Task Late_booster_rebase_cannot_rewind_a_line_that_started_after_expiry()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        await rig.GrantAsync(character, (3300, 0, 0), (3301, 0, 0));
        Assert.IsType<QueueSaved>(await rig.Training.SaveQueueAsync(character, 34, [new(3300, 1), new(3301, 1)], true, [character]));
        var expiry = Py.FileTimeFromUnixMs(rig.Now + 60_000);
        rig.Wait(TimeSpan.FromMinutes(10));
        var before = await rig.Training.ViewAsync(character, 34);
        Assert.Equal(new QueueEntry(3301, 1), Assert.Single(before.State.Entries));
        for (var attempt = 0; attempt < 2; attempt++)
            Assert.Null(await rig.Training.RebaseRunningAtAsync(character, 34, expiry, expiry - 1));
        var after = await rig.Training.ViewAsync(character, 34);
        Assert.Equal(before.State.ActiveStart, after.State.ActiveStart);
        Assert.Equal(before.TotalPoints, after.TotalPoints);
    }

    [PgFact]
    public async Task Batch_settlement_preserves_each_completion_time_and_aggregates_the_points_by_skill()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        await rig.GrantAsync(character, (3300, 0, 100), (3301, 0, 0));
        var saved = Assert.IsType<QueueSaved>(await rig.Training.SaveQueueAsync(character, 34,
            [new(3300, 1), new(3300, 2), new(3301, 1)], true, [character]));
        rig.Wait(TimeSpan.FromHours(2));

        Assert.NotNull(await rig.Training.SettleAsync(character, 34));
        Assert.Null(await rig.Training.SettleAsync(character, 34));
        var trained = (await rig.Store.ForCharacterAsync(character)).OrderBy(skill => skill.TypeId);
        Assert.Equal([new(3300, 2, 1_415), new(3301, 1, 250)], trained);
        var history = (await rig.Training.HistoryAsync(character))
            .Where(row => row.EventType is SkillEvents.TrainingComplete or SkillEvents.QueueTrainingCompleted).Reverse();
        Assert.Equal(saved.Update.View.Queue.Select(row => (row.TypeId, row.ToLevel, row.End!.Value)),
            history.Select(row => (row.TypeId, row.Level, row.LogDate)));
        Assert.Equal([(3300, 1_315L), (3301, 250L)], await rig.Store.ConsumeRecentSkillPointChangesAsync(character));
    }

    [PgFact]
    public async Task Saving_the_client_edit_keeps_new_rows_when_the_timer_already_finished_an_old_row()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        await rig.GrantAsync(character, (3300, 0, 0), (3301, 1, 250));
        Assert.IsType<QueueSaved>(await rig.Training.StartAsync(character, 34, 3300, 1, [character]));
        await Rig.CallAsync(rig.Handler, session, "GetSkillQueueAndFreePoints");
        rig.Wait(TimeSpan.FromMinutes(10));
        Assert.NotNull(await rig.Training.SettleAsync(character, 34));

        var queued = new PyDict([
            new(new PyInt(0), Py.Tuple(new PyInt(3300), new PyInt(1))),
            new(new PyInt(1), Py.Tuple(new PyInt(3301), new PyInt(2)))]);
        Assert.IsType<PyNone>(await Rig.CallAsync(rig.Handler, session, "SaveNewQueue", queued));
        var view = await rig.Training.ViewAsync(character, 34);
        Assert.Equal(new QueueEntry(3301, 2), Assert.Single(view.State.Entries));
        Assert.True(view.State.Running);
    }

    [PgFact]
    public async Task Injector_preview_and_award_use_the_training_points_earned_since_the_queue_started()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        await rig.GrantAsync(character, (3300, 1, 250));
        await rig.GrantFreeSkillPointsAsync(character, 4_999_730);
        Assert.IsType<QueueSaved>(await rig.Training.StartAsync(character, 34, 3300, 2, [character]));
        rig.Wait(TimeSpan.FromMinutes(1));

        var type = rig.CatalogForTest.ItemTypeId("Large Skill Injector")!.Value;
        var item = await rig.CreateItemAsync(new Eve.Inventory.NewItem(type, character, 60_000_001, 4, 1, false));
        var reconciled = 0;
        rig.Training.ReconcileTrainingSlotsAsync = (connection, transaction, accountId, _, _) =>
        {
            Assert.Equal(34, accountId);
            Assert.Same(connection, transaction.Connection);
            reconciled++;
            return Task.FromResult<Func<Task>?>(null);
        };
        Assert.Equal(new PyInt(400_000), await Rig.CallAsync(rig.Handler, session, "GetDiminishedSpFromInjectors", new PyInt(type), new PyInt(1), new PyInt(0)));
        Assert.Equal(1, reconciled);
        Assert.Equal(new PyInt(400_000), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(item), new PyInt(1)));
        Assert.Equal(2, reconciled);
        Assert.Equal(5_399_730, await rig.Store.FreeSkillPointsAsync(character));
    }

    [PgFact]
    public async Task Structure_hangar_injectors_can_be_split_combined_and_used()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        const long structure = 1_000_000_000_001;
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        session.Set("stationid", PyNone.Instance);
        session.Set("structureid", new PyLong(structure));
        var type = rig.CatalogForTest.ItemTypeId("Large Skill Injector")!.Value;
        var item = await rig.CreateItemAsync(new Eve.Inventory.NewItem(type, character, structure, 4, 1, false));

        await Rig.CallAsync(rig.Handler, session, "SplitSkillInjector", new PyLong(item), new PyInt(1));
        var small = Assert.Single(await rig.ItemStore.InLocationAsync(structure, character));
        Assert.Equal((rig.CatalogForTest.ItemTypeId("Small Skill Injector"), 5L), ((int?)small.TypeId, small.Quantity));
        await Rig.CallAsync(rig.Handler, session, "CombineSkillInjector", new PyLong(small.Id), new PyInt(5));
        var large = Assert.Single(await rig.ItemStore.InLocationAsync(structure, character));
        Assert.Equal(type, large.TypeId);
        Assert.IsType<PyNone>(await Rig.CallAsync(rig.Handler, session, "CheckInjectionConstraints", new PyLong(large.Id), new PyInt(1)));
        Assert.Equal(new PyInt(500_000), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(large.Id), new PyInt(1)));
        Assert.Empty(await rig.ItemStore.InLocationAsync(structure, character));
    }

    [PgFact]
    public async Task Extraction_counts_points_earned_in_the_unfinished_training_line()
    {
        const int selectedType = 91_001, fillerType = 91_002, trainingType = 91_003;
        const int capsuleType = 91_004, extractorType = 91_005, injectorType = 91_006;
        const long station = 60_000_001;
        var catalog = new SkillCatalog(
            [new(selectedType, "Extraction skill", 1, "Test", true, 3),
             new(fillerType, "Trained skill", 1, "Test", true, 20),
             new(trainingType, "Training skill", 1, "Test", true, 1)],
            new Dictionary<int, IReadOnlyList<StartingSkill>>(),
            new Dictionary<string, int> { ["Skill Extractor"] = extractorType, ["Large Skill Injector"] = injectorType });
        var dogma = new Eve.Dogma.DogmaStatic([], [],
            [new(capsuleType, 29, 6, new Dictionary<int, double>(), []),
             new(extractorType, 1, 1, new Dictionary<int, double>(), []),
             new(injectorType, 1, 1, new Dictionary<int, double>(), [])]);
        await using var rig = await Rig.CreateAsync(fixtureCatalog: catalog, fixtureDogma: dogma);
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        session.Set("shipid", new PyLong(await rig.CreateItemAsync(new(capsuleType, character, station, 4, 1, true))));
        var extractor = await rig.CreateItemAsync(new(extractorType, character, station, 4, 1, true));
        var selectedPoints = SkillPoints.ForTraining(3, 5);
        await rig.GrantAsync(character, (selectedType, 5, selectedPoints),
            (fillerType, 4, 5_499_990 - selectedPoints), (trainingType, 0, 0));
        Assert.IsType<QueueSaved>(await rig.Training.StartAsync(character, 34, trainingType, 1, [character]));

        Task<PyValue> Extract() => Rig.CallAsync(rig.Handler, session, "ExtractSkills", new PyLong(extractor),
            new PyDict([new(new PyInt(selectedType), new PyInt(500_000))]));
        var lowPoints = await Assert.ThrowsAsync<MachoWrappedException>(Extract);
        Assert.Equal("SkillExtractionNotEnoughSP", lowPoints.Error.UserErrorMessage);
        var args = ((PyTuple)((PyTuple)((PyObjectEx)lowPoints.Error.Payload).Header).Items[1]).Items;
        Assert.Equal(new PyInt(5_500_000), Assert.IsType<PyDict>(args[1]).Entries.Single(entry => entry.Key == new PyStr("limit")).Value);
        Assert.Equal(new PyInt(extractorType), Assert.IsType<PyDict>(args[1]).Entries.Single(entry => entry.Key == new PyStr("extractor")).Value);
        Assert.NotNull(await rig.ItemStore.GetAsync(extractor));
        rig.Wait(TimeSpan.FromMinutes(1));
        Assert.IsType<PyNone>(await Extract());
        var saved = await rig.Store.ForCharacterAsync(character);
        Assert.Equal(selectedPoints - 500_000, Assert.Single(saved, skill => skill.TypeId == selectedType).SkillPoints);
        Assert.Equal(0, Assert.Single(saved, skill => skill.TypeId == trainingType).SkillPoints);
    }

    [PgFact]
    public async Task Extraction_retains_the_required_and_alpha_levels_in_a_structure_hangar()
    {
        const int prerequisite = 91001, dependent = 91002, alpha = 91003, filler = 91004;
        const int capsuleType = 91005, extractorType = 91006, injectorType = 91007;
        const long structure = 1_000_000_000_001;
        var catalog = new SkillCatalog(
            [new(prerequisite, "Prerequisite", 1, "Test", true, 2),
             new(dependent, "Dependent", 1, "Test", true, 1, Requirements: [new(prerequisite, 4)]),
             new(alpha, "Alpha skill", 1, "Test", true, 1),
             new(filler, "Filler", 1, "Test", true, 20)],
            new Dictionary<int, IReadOnlyList<StartingSkill>>(),
            new Dictionary<string, int> { ["Capsule"] = capsuleType, ["Skill Extractor"] = extractorType, ["Large Skill Injector"] = injectorType },
            new Dictionary<int, IReadOnlyDictionary<int, int>> { [1] = new Dictionary<int, int> { [alpha] = 4 } });
        var dogma = new Eve.Dogma.DogmaStatic([], [],
            [new(capsuleType, 29, 6, new Dictionary<int, double>(), []),
             new(extractorType, 1, 1, new Dictionary<int, double>(), []),
             new(injectorType, 1, 1, new Dictionary<int, double>(), [])]);
        await using var rig = await Rig.CreateAsync(isAlphaClone: _ => true, fixtureCatalog: catalog, fixtureDogma: dogma);
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        session.Set("stationid", PyNone.Instance);
        session.Set("structureid", new PyLong(structure));
        session.Set("shipid", new PyLong(await rig.CreateItemAsync(new(capsuleType, character, structure, 4, 1, true))));
        var extractor = await rig.CreateItemAsync(new(extractorType, character, structure, 4, 1, true));
        var prerequisiteFloor = SkillPoints.ForTraining(2, 4);
        var alphaFloor = SkillPoints.ForTraining(1, 4);
        var prerequisitePoints = SkillPoints.ForTraining(2, 5);
        var fromPrerequisite = prerequisitePoints - prerequisiteFloor;
        var fromAlpha = 500_000 - fromPrerequisite;
        await rig.GrantAsync(character, (prerequisite, 5, prerequisitePoints),
            (alpha, 4, alphaFloor + fromAlpha), (dependent, 1, 250), (filler, 5, 5_120_000));

        Task<PyValue> Extract(long prerequisiteDeduction, long alphaDeduction) =>
            Rig.CallAsync(rig.Handler, session, "ExtractSkills", new PyLong(extractor), new PyDict([
                new(new PyInt(prerequisite), new PyLong(prerequisiteDeduction)),
                new(new PyInt(alpha), new PyLong(alphaDeduction))]));

        await Assert.ThrowsAsync<MachoWrappedException>(() => Extract(fromPrerequisite + 1, fromAlpha - 1));
        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() => Extract(fromPrerequisite - 1, fromAlpha + 1));
        Assert.Equal("Alpha clones may only extract skills that require Omega clone state.", CustomNotifyOf(denied));
        Assert.NotNull(await rig.ItemStore.GetAsync(extractor));
        Assert.IsType<PyNone>(await Extract(fromPrerequisite, fromAlpha));
        var skills = (await rig.Store.ForCharacterAsync(character)).ToDictionary(skill => skill.TypeId);
        Assert.Equal(new CharacterSkill(prerequisite, 4, prerequisiteFloor), skills[prerequisite]);
        Assert.Equal(new CharacterSkill(alpha, 4, alphaFloor), skills[alpha]);
        Assert.Contains(await rig.ItemStore.InLocationAsync(structure, character), item => item.TypeId == injectorType);
    }

    [PgFact]
    public async Task Skill_injectors_grant_diminishing_free_points_and_consume_the_stack()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var characterId = rig.CharacterId;
        var skill = rig.CatalogForTest.Skills.Single(type => type.TypeId == 3300).TypeId;
        await rig.GrantAsync(characterId, (skill, 5, 4_950_000));
        var injectorType = rig.CatalogForTest.ItemTypeId("Small Skill Injector");
        Assert.NotNull(injectorType);
        var injector = await rig.CreateItemAsync(new Eve.Inventory.NewItem(injectorType.Value, characterId, 60_000_001, 4, 2, false));
        var session = Rig.Session(characterId).Session;

        Assert.Equal(new PyInt(180_000), await Rig.CallAsync(rig.Handler, session, "GetDiminishedSpFromInjectors", new PyInt(injectorType.Value), new PyInt(2), new PyInt(0)));
        Assert.Equal(new PyInt(180_000), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(injector), new PyInt(2)));
        Assert.Null(await rig.ItemStore.GetAsync(injector));
    }


    [PgFact]
    public async Task Injector_diminishing_total_saturates_without_overflowing_authoritative_point_balances()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var characterId = rig.CharacterId;
        var skill = rig.CatalogForTest.Skills.Single(type => type.TypeId == 3300).TypeId;
        await rig.GrantAsync(characterId, (skill, 5, 4_950_000));
        await rig.GrantFreeSkillPointsAsync(characterId, long.MaxValue - 50_000);
        var injectorType = rig.CatalogForTest.ItemTypeId("Small Skill Injector");
        Assert.NotNull(injectorType);
        var injector = await rig.CreateItemAsync(new Eve.Inventory.NewItem(injectorType.Value, characterId, 60_000_001, 4, 2, false));
        var session = Rig.Session(characterId).Session;

        Assert.Equal(new PyInt(30_000), await Rig.CallAsync(rig.Handler, session, "GetDiminishedSpFromInjectors", new PyInt(injectorType.Value), new PyInt(1), new PyInt(0)));
        Assert.Equal(new PyInt(30_000), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(injector), new PyInt(1)));
        Assert.Equal(long.MaxValue - 20_000, await rig.Store.FreeSkillPointsAsync(characterId));
        Assert.Equal(1, (await rig.ItemStore.GetAsync(injector))?.Quantity);
    }

    [PgFact]
    public async Task Injector_preview_uses_per_item_large_and_small_bands_and_non_diminishing_uses()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        var large = rig.CatalogForTest.ItemTypeId("Large Skill Injector")!.Value;
        var small = rig.CatalogForTest.ItemTypeId("Small Skill Injector")!.Value;
        Assert.Equal(40520, large);
        Assert.Equal(45635, small);
        var session = Rig.Session(character).Session;
        async Task<PyValue> Preview(int typeId, int quantity = 1, int nonDiminishing = 0) =>
            await Rig.CallAsync(rig.Handler, session, "GetDiminishedSpFromInjectors",
                new PyInt(typeId), new PyInt(quantity), new PyInt(nonDiminishing));

        Assert.Equal(new PyInt(500_000), await Preview(large));
        Assert.Equal(new PyInt(100_000), await Preview(small));
        await rig.GrantFreeSkillPointsAsync(character, 4_501_000);
        Assert.Equal(new PyInt(900_000), await Preview(large, 2));
        await rig.GrantFreeSkillPointsAsync(character, 449_000);
        Assert.Equal(new PyInt(180_000), await Preview(small, 2));
        await rig.GrantFreeSkillPointsAsync(character, 50_000);
        Assert.Equal(new PyInt(400_000), await Preview(large));
        Assert.Equal(new PyInt(80_000), await Preview(small));
        Assert.Equal(new PyInt(800_000), await Preview(large, 2));
        Assert.Equal(new PyInt(160_000), await Preview(small, 2));
        Assert.Equal(new PyInt(800_000), await Preview(large, 2, 1));
        Assert.Equal(new PyInt(160_000), await Preview(small, 2, 1));
        await rig.GrantFreeSkillPointsAsync(character, 44_999_999);
        Assert.Equal(new PyInt(400_000), await Preview(large));
        Assert.Equal(new PyInt(80_000), await Preview(small));
        await rig.GrantFreeSkillPointsAsync(character, 1);
        Assert.Equal(new PyInt(300_000), await Preview(large));
        Assert.Equal(new PyInt(60_000), await Preview(small));
        await rig.GrantFreeSkillPointsAsync(character, 29_999_999);
        Assert.Equal(new PyInt(300_000), await Preview(large));
        Assert.Equal(new PyInt(60_000), await Preview(small));

        await rig.GrantFreeSkillPointsAsync(character, 1);
        Assert.Equal(new PyInt(150_000), await Preview(large));
        Assert.Equal(new PyInt(30_000), await Preview(small));
    }

    [PgFact]
    public async Task Large_injector_stack_preview_and_commit_match_across_all_award_bands()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        var type = rig.CatalogForTest.ItemTypeId("Large Skill Injector")!.Value;
        var item = await rig.CreateItemAsync(new(type, character, 60_000_001, 4, 10_000, false));
        var count = new PyInt(10_000);
        const long award = 10 * 500_000L + 113 * 400_000L + 100 * 300_000L + 9_777 * 150_000L;

        Assert.IsType<PyNone>(await Rig.CallAsync(rig.Handler, session, "CheckInjectionConstraints", new PyLong(item), count));
        Assert.Equal(new PyInt(award), await Rig.CallAsync(rig.Handler, session, "GetDiminishedSpFromInjectors", new PyInt(type), count));
        Assert.Equal(new PyInt(award), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(item), count));
        Assert.Null(await rig.ItemStore.GetAsync(item));
        Assert.Equal(award, await rig.Store.FreeSkillPointsAsync(character));
    }

    [Theory]
    [InlineData(0, 10_000, 0, 1)]
    [InlineData(4_999_999, 2_000, 3, 5)]
    [InlineData(49_999_000, 1_001, 0, 1)]
    [InlineData(79_999_999, 1_001, 0, 5)]
    [InlineData(80_000_000, 10_000, 10_500, 5)]
    public void Batched_injector_awards_match_per_item_calculation(long initialPoints, int count, int exemptions, int scale)
    {
        var points = initialPoints;
        for (var index = 0; index < count; index++)
        {
            var award = index < exemptions ? 500_000 : points switch
            {
                < 5_000_000 => 500_000,
                < 50_000_000 => 400_000,
                < 80_000_000 => 300_000,
                _ => 150_000,
            };
            points += award / scale;
        }
        Assert.Equal(points - initialPoints, SkillHandlerService.DiminishingInjectorAward(initialPoints, count, exemptions, scale));
    }

    [PgFact]
    public async Task Mini_injector_uses_fixed_sde_points_and_checks_the_limit_for_each_injector()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        var type = rig.CatalogForTest.ItemTypeId("Mini Skill Injector")!.Value;
        var item = await rig.CreateItemAsync(new(type, character, 60_000_001, 4, 2, false));
        await rig.GrantFreeSkillPointsAsync(character, 1_490_000);
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Rig.CallAsync(rig.Handler, session, "CheckInjectionConstraints", new PyLong(item), new PyInt(2)));
        Assert.Equal("InjectorSkillPointLimitReached", refused.Error.UserErrorMessage);
        Assert.Equal(new PyInt(25_000), await Rig.CallAsync(rig.Handler, session, "GetDiminishedSpFromInjectors", new PyInt(type), new PyInt(2)));
        Assert.Equal(new PyInt(25_000), await Rig.CallAsync(rig.Handler, session, "GetDiminishedSpFromInjectors", new PyInt(type), new PyInt(1)));
        Assert.Equal(new PyInt(25_000), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(item), new PyInt(1)));
        var retry = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(item), new PyInt(1)));
        Assert.Equal("InjectorSkillPointLimitReached", retry.Error.UserErrorMessage);
        Assert.Equal(1, (await rig.ItemStore.GetAsync(item))?.Quantity);
        Assert.Equal(1_515_000, await rig.Store.FreeSkillPointsAsync(character));
    }

    [PgFact]
    public async Task Injection_at_the_Alpha_cap_banks_elapsed_points_and_pauses_the_saved_queue()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true,
            settings: new TrainingSettings { HasOmega = _ => false }, isAlphaClone: _ => true);
        var character = rig.CharacterId;
        var (session, sink) = Rig.Session(character);
        await rig.GrantAsync(character, (3300, 0, 0), (99_999, 5, 4_990_000));
        Assert.IsType<QueueSaved>(await rig.Training.StartAsync(character, 34, 3300, 1, [character]));
        rig.Wait(TimeSpan.FromMinutes(1));
        var type = rig.CatalogForTest.ItemTypeId("Daily Alpha Injector")!.Value;
        var item = await rig.CreateItemAsync(new(type, character, 60_000_001, 4, 1, true));

        Assert.Equal(new PyInt(50_000), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(item), new PyInt(1)));
        Assert.Contains(Notes.Of(sink), note => note.Name == "OnSkillQueuePausedServer");
        rig.Wait(TimeSpan.FromHours(1));
        var view = await rig.Training.ViewAsync(character, 34);
        Assert.False(view.State.Running);
        Assert.Equal(new QueueEntry(3300, 1), Assert.Single(view.State.Entries));
        Assert.Equal(15, Assert.Single(view.Skills, skill => skill.TypeId == 3300).SkillPoints);
        Assert.Equal(50_000, await rig.Store.FreeSkillPointsAsync(character));
    }

    [PgFact]
    public async Task Daily_alpha_injector_is_limited_to_alpha_characters_and_once_per_day()
    {
        long? seenAlphaAccount = null;
        await using (var alphaRig = await Rig.CreateAsync(
            isAlphaClone: accountId => { seenAlphaAccount = accountId; return true; },
            useCurrentSdeCatalog: true,
            accountId: 77_001))
        {
            var characterId = alphaRig.CharacterId;
            var dailyAlphaType = alphaRig.CatalogForTest.ItemTypeId("Daily Alpha Injector");
            Assert.NotNull(dailyAlphaType);
            var session = Rig.Session(characterId, userId: 77_001).Session;
            var first = await alphaRig.CreateItemAsync(new Eve.Inventory.NewItem(dailyAlphaType.Value, characterId, 60_000_001, 4, 1, true));
            Assert.Equal(new PyInt(50_000), await Rig.CallAsync(alphaRig.Handler, session, "InjectSkillpoints", new PyLong(first), new PyInt(1)));
            Assert.Equal(77_001, seenAlphaAccount);
            var second = await alphaRig.CreateItemAsync(new Eve.Inventory.NewItem(dailyAlphaType.Value, characterId, 60_000_001, 4, 1, true));
            var preview = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await Rig.CallAsync(alphaRig.Handler, session, "CheckInjectionConstraints", new PyLong(second), new PyInt(1)));
            Assert.Equal("AlreadyInjectedToday", preview.Error.UserErrorMessage);
            var cooldown = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await Rig.CallAsync(alphaRig.Handler, session, "InjectSkillpoints", new PyLong(second), new PyInt(1)));
            Assert.Equal("AlreadyInjectedToday", cooldown.Error.UserErrorMessage);
        }

        await using (var omegaRig = await Rig.CreateAsync(isAlphaClone: _ => false, useCurrentSdeCatalog: true))
        {
            var characterId = omegaRig.CharacterId;
            var dailyAlphaType = omegaRig.CatalogForTest.ItemTypeId("Daily Alpha Injector");
            Assert.NotNull(dailyAlphaType);
            var session = Rig.Session(characterId).Session;
            var item = await omegaRig.CreateItemAsync(new Eve.Inventory.NewItem(dailyAlphaType.Value, characterId, 60_000_001, 4, 1, true));
            var previewDenied = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await Rig.CallAsync(omegaRig.Handler, session, "CheckInjectionConstraints", new PyLong(item), new PyInt(1)));
            Assert.Equal("InjectorSkillPointLimitReached", previewDenied.Error.UserErrorMessage);
            var denied = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await Rig.CallAsync(omegaRig.Handler, session, "InjectSkillpoints", new PyLong(item), new PyInt(1)));
            Assert.Equal("InjectorSkillPointLimitReached", denied.Error.UserErrorMessage);
        }
    }

    [PgFact]
    public async Task In_space_extraction_does_not_remove_trained_skills()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        const int system = 30_000_001;
        var character = rig.CharacterId;
        var capsuleType = rig.CatalogForTest.ItemTypeId("Capsule")!.Value;
        var extractorType = rig.CatalogForTest.ItemTypeId("Skill Extractor")!.Value;
        var capsule = await rig.CreateItemAsync(new Eve.Inventory.NewItem(capsuleType, character, system, Eve.Ships.CharacterShips.InSpaceFlag, 1, true));
        var extractor = await rig.CreateItemAsync(new Eve.Inventory.NewItem(extractorType, character, capsule, Eve.Ships.CharacterShips.CargoFlag, 1, true));
        var session = Rig.Session(character).Session;
        session.Set("stationid", PyNone.Instance);
        session.Set("solarsystemid", new PyInt(system));
        session.Set("shipid", new PyLong(capsule));
        var before = (await rig.Store.ForCharacterAsync(character)).ToArray();

        var denied = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await Rig.CallAsync(rig.Handler, session, "ExtractSkills", new PyLong(extractor), new PyDict([])));

        var error = Assert.IsType<PyObjectEx>(denied.Error.Payload);
        var arguments = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(error.Header).Items[1]);
        Assert.Equal("SkillExtractorNotDockedInStation", Assert.IsType<PyStr>(arguments.Items[0]).Value);
        Assert.NotNull(await rig.ItemStore.GetAsync(extractor));
        Assert.Equal(before, (await rig.Store.ForCharacterAsync(character)).ToArray());
    }

    [PgFact]
    public async Task Alpha_clones_can_extract_only_omega_restricted_skills()
    {
        long? seenAlphaAccount = null;
        await using var rig = await Rig.CreateAsync(
            isAlphaClone: accountId => { seenAlphaAccount = accountId; return true; },
            useCurrentSdeCatalog: true,
            accountId: 77_003);
        var characterId = rig.CharacterId;
        const long station = 60_000_001;
        var catalog = rig.CatalogForTest;
        var character = await rig.Characters.GetAsync(characterId)
            ?? throw new InvalidOperationException("The test character is missing.");
        var drones = catalog.Skills.Single(skill => skill.Name == "Drones");
        var gunnery = catalog.Skills.Single(skill => skill.Name == "Gunnery");
        Assert.Equal(5, catalog.AlphaMaxLevel(character.RaceId, drones.TypeId));
        Assert.Equal(5, catalog.AlphaMaxLevel(character.RaceId, gunnery.TypeId));

        var alphaSkillIds = new HashSet<int> { drones.TypeId, gunnery.TypeId };
        var omegaOnly = catalog.Skills.First(skill =>
            skill.Published
            && skill.Rank >= 2
            && catalog.AlphaMaxLevel(character.RaceId, skill.TypeId) == 0
            && !catalog.Skills.Any(dependent => dependent.Needs.Any(requirement => requirement.TypeId == skill.TypeId))
            && !skill.Needs.Any(requirement => alphaSkillIds.Contains(requirement.TypeId)));
        Assert.Equal(0, catalog.AlphaMaxLevel(character.RaceId, omegaOnly.TypeId));

        var dronesPoints = Eve.Skills.SkillPoints.ForTraining(drones.Rank, 5);
        var gunneryPoints = 500_000L - dronesPoints;
        Assert.InRange(gunneryPoints, 1, Eve.Skills.SkillPoints.ForTraining(gunnery.Rank, 5));
        var selected = new HashSet<int> { drones.TypeId, gunnery.TypeId, omegaOnly.TypeId };
        var dependents = catalog.Skills
            .Where(skill => skill.Needs.Any(requirement => selected.Contains(requirement.TypeId)))
            .Select(skill => skill.TypeId)
            .ToHashSet();
        var allocations = new List<(int Type, int Level, long Points)>
        {
            (drones.TypeId, Eve.Skills.SkillPoints.LevelAt(drones.Rank, dronesPoints), dronesPoints),
            (gunnery.TypeId, Eve.Skills.SkillPoints.LevelAt(gunnery.Rank, gunneryPoints), gunneryPoints),
            (omegaOnly.TypeId, Eve.Skills.SkillPoints.LevelAt(omegaOnly.Rank, 500_000), 500_000),
        };
        var total = allocations.Sum(skill => skill.Points);
        foreach (var skill in catalog.Skills.Where(skill =>
                     !selected.Contains(skill.TypeId) && !dependents.Contains(skill.TypeId)))
        {
            if (total >= 5_500_000) break;
            var points = Math.Min(Eve.Skills.SkillPoints.ForTraining(skill.Rank, 5), 5_500_000 - total);
            if (points <= 0) continue;
            allocations.Add((skill.TypeId, Eve.Skills.SkillPoints.LevelAt(skill.Rank, points), points));
            total += points;
        }
        Assert.True(total >= 5_500_000, $"SDE build did not provide enough eligible test skills: {total} SP.");
        await rig.GrantAsync(characterId, [.. allocations]);

        var capsuleType = catalog.ItemTypeId("Capsule");
        var extractorType = catalog.ItemTypeId("Skill Extractor");
        Assert.NotNull(capsuleType);
        Assert.NotNull(extractorType);
        var capsule = await rig.CreateItemAsync(new Eve.Inventory.NewItem(capsuleType.Value, characterId, station, 4, 1, true));
        var alphaExtractor = await rig.CreateItemAsync(new Eve.Inventory.NewItem(extractorType.Value, characterId, station, 4, 1, true));
        var omegaExtractor = await rig.CreateItemAsync(new Eve.Inventory.NewItem(extractorType.Value, characterId, station, 4, 1, true));
        var session = Rig.Session(characterId, userId: 77_003).Session;
        session.Set("stationid", new PyInt(station));
        session.Set("shipid", new PyLong(capsule));

        var denied = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await Rig.CallAsync(rig.Handler, session, "ExtractSkills",
                new PyLong(alphaExtractor),
                new PyDict([
                    new(new PyInt(drones.TypeId), new PyLong(dronesPoints)),
                    new(new PyInt(gunnery.TypeId), new PyLong(gunneryPoints))
                ])));
        Assert.Equal("Alpha clones may only extract skills that require Omega clone state.", CustomNotifyOf(denied));
        Assert.NotNull(await rig.ItemStore.GetAsync(alphaExtractor));

        Assert.IsType<PyNone>(await Rig.CallAsync(rig.Handler, session, "ExtractSkills",
            new PyLong(omegaExtractor),
            new PyDict([new(new PyInt(omegaOnly.TypeId), new PyLong(500_000))])));
        Assert.Equal(77_003, seenAlphaAccount);
        Assert.Null(await rig.ItemStore.GetAsync(omegaExtractor));
        Assert.Equal(0, (await rig.Store.ForCharacterAsync(characterId)).Single(skill => skill.TypeId == omegaOnly.TypeId).SkillPoints);
    }

    [PgFact]
    public async Task Extraction_from_a_variant_capsule_counts_free_points_but_removes_only_selected_trained_points()
    {
        long? seenAlphaAccount = null;
        await using var rig = await Rig.CreateAsync(isAlphaClone: accountId =>
        {
            seenAlphaAccount = accountId;
            return false;
        }, useCurrentSdeCatalog: true, accountId: 77_002);
        var characterId = rig.CharacterId;
        var catalog = rig.CatalogForTest;
        var catalogSkills = catalog.Skills;
        var target = catalogSkills.First(skill => skill.Rank >= 2
            && !catalogSkills.Any(dependent => dependent.Needs.Any(requirement => requirement.TypeId == skill.TypeId)));
        var allocations = new List<(int Type, int Level, long Points)>();
        var targetPoints = Eve.Skills.SkillPoints.ForTraining(target.Rank, 5);
        allocations.Add((target.TypeId, 5, targetPoints));
        const long minimumTrainedPoints = 5_499_900;
        var total = targetPoints;
        foreach (var skill in catalogSkills.Where(skill => skill.TypeId != target.TypeId))
        {
            if (total >= minimumTrainedPoints) break;
            var points = Math.Min(Eve.Skills.SkillPoints.ForTraining(skill.Rank, 5), minimumTrainedPoints - total);
            if (points <= 0) continue;
            allocations.Add((skill.TypeId, Eve.Skills.SkillPoints.LevelAt(skill.Rank, points), points));
            total += points;
        }
        Assert.Equal(minimumTrainedPoints, total);
        await rig.GrantAsync(characterId, [.. allocations]);

        const long station = 60_000_001;
        const int capsuleType = 33328;
        var extractorType = catalog.ItemTypeId("Skill Extractor");
        var injectorType = catalog.ItemTypeId("Large Skill Injector");
        Assert.NotNull(extractorType);
        Assert.NotNull(injectorType);
        var capsule = await rig.CreateItemAsync(new Eve.Inventory.NewItem(capsuleType, characterId, station, 4, 1, true));
        var extractor = await rig.CreateItemAsync(new Eve.Inventory.NewItem(extractorType.Value, characterId, station, 4, 1, true));
        var (session, sink) = Rig.Session(characterId, userId: 77_002);
        session.Set("stationid", new PyInt(station));
        session.Set("shipid", new PyLong(capsule));

        Task<PyValue> Extract() => Rig.CallAsync(rig.Handler, session, "ExtractSkills",
            new PyLong(extractor),
            new PyList([Py.Tuple(new PyInt(target.TypeId), new PyLong(long.MaxValue - 5)), Py.Tuple(new PyInt(target.TypeId), new PyLong(10))]));
        await Assert.ThrowsAsync<MachoWrappedException>(Extract);
        Assert.NotNull(await rig.ItemStore.GetAsync(extractor));
        await rig.GrantFreeSkillPointsAsync(characterId, 100);
        Assert.IsType<PyNone>(await Extract());
        Assert.Equal(100, await rig.Store.FreeSkillPointsAsync(characterId));
        var notifications = Notes.Of(sink);
        Assert.Equal(["OnServerSkillsChanged", "OnItemChange", "OnItemChange"],
            notifications.Select(note => note.Name));
        Assert.Contains(Assert.IsType<PyDict>(notifications[0].Args[0]).Entries,
            entry => Notes.Number(entry.Key) == target.TypeId);
        Assert.Equal(77_002, seenAlphaAccount);

        Assert.Null(await rig.ItemStore.GetAsync(extractor));
        var remaining = (await rig.Store.ForCharacterAsync(characterId)).Single(skill => skill.TypeId == target.TypeId);
        Assert.Equal(targetPoints - 500_000, remaining.SkillPoints);
        Assert.Equal(Eve.Skills.SkillPoints.LevelAt(target.Rank, targetPoints - 500_000), remaining.Level);
        var history = Assert.IsType<PyList>(await Rig.CallAsync(rig.Handler, session, "GetSkillHistory"));
        var extraction = Notes.Fields(Assert.Single(history.Items));
        Assert.Equal(431L, Notes.Number(extraction["eventTypeID"]));
        Assert.Equal(target.TypeId, Notes.Number(extraction["skillTypeID"]));
        Assert.Equal(500_000L, Notes.Number(extraction["relativePoints"]));
        Assert.Equal(remaining.SkillPoints, Notes.Number(extraction["absolutePoints"]));
        var stationItems = await rig.ItemStore.InLocationAsync(station, characterId);
        Assert.Contains(stationItems, item => item.TypeId == injectorType.Value);
    }

    [PgFact]
    public async Task Daily_alpha_injector_is_spent_until_the_next_11_utc_downtime()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var typeId = rig.CatalogForTest.ItemTypeId("Daily Alpha Injector");
        Assert.NotNull(typeId);
        const long day = 86_400_000;
        const long midnight = 19_675 * day;
        const long downtime = midnight + 11 * 3_600_000;
        Task<bool> Use(long at) => rig.Store.InTransactionAsync(
            (connection, transaction, token) => rig.Store.TryUseDailyAlphaSkillInjectorAsync(connection, transaction, rig.CharacterId, typeId.Value, at, token),
            CancellationToken.None);

        Assert.True(await Use(downtime - 1));           // the first use, just before the downtime: that use is spent at the downtime
        Assert.True(await Use(downtime));                // the downtime resets it
        Assert.False(await Use(downtime + 3_600_000));   // spent until the next downtime
        Assert.False(await Use(downtime + day - 1));
        Assert.True(await Use(downtime + day));
    }

    [Fact]
    public void The_daily_downtime_is_the_first_11_utc_after_the_moment()
    {
        const long day = 86_400_000;
        const long downtime = 19_675 * day + 11 * 3_600_000;
        Assert.Equal(downtime, SkillInjectorDowntime.NextAfterMs(downtime - 1));
        Assert.Equal(downtime + day, SkillInjectorDowntime.NextAfterMs(downtime));
        Assert.Equal(downtime - day, SkillInjectorDowntime.PreviousAtOrBeforeMs(downtime - 1));
        Assert.Equal(downtime, SkillInjectorDowntime.PreviousAtOrBeforeMs(downtime + 1));
    }

    [PgFact]
    public async Task Daily_alpha_clock_answers_zero_then_the_next_downtime_after_a_use_and_keeps_it_across_a_restart()
    {
        await using var rig = await Rig.CreateAsync(isAlphaClone: _ => true, useCurrentSdeCatalog: true, accountId: 77_004);
        var characterId = rig.CharacterId;
        var session = Rig.Session(characterId, userId: 77_004).Session;
        var clock = new AlphaInjectorMgrService(rig.Store, rig.CatalogForTest);
        Assert.Equal(new PyLong(0), await Rig.CallAsync(clock, session, "GetNextAvailableInjection"));

        var dailyAlphaType = rig.CatalogForTest.ItemTypeId("Daily Alpha Injector");
        Assert.NotNull(dailyAlphaType);
        var item = await rig.CreateItemAsync(new Eve.Inventory.NewItem(dailyAlphaType.Value, characterId, 60_000_001, 4, 1, true));
        Assert.Equal(new PyInt(50_000), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(item), new PyInt(1)));
        var next = new PyLong(Py.FileTimeFromUnixMs(SkillInjectorDowntime.NextAfterMs(rig.Now)));
        Assert.Equal(next, await Rig.CallAsync(clock, session, "GetNextAvailableInjection"));

        var restarted = new AlphaInjectorMgrService(new PgSkillStore(rig.Source, rig.SchemaForTest), rig.CatalogForTest);
        Assert.Equal(next, await Rig.CallAsync(restarted, session, "GetNextAvailableInjection"));
    }

    [Fact]
    public async Task Daily_alpha_clock_refuses_client_arguments_before_store_or_catalog_access()
    {
        var service = (IService)new AlphaInjectorMgrService(null!, null!);
        var session = new ClientSession { CharacterId = 42 };
        foreach (var call in new[]
        {
            new ServiceCall { Method = "GetNextAvailableInjection", Args = [new PyInt(42)], Session = session },
            new ServiceCall { Method = "GetNextAvailableInjection", Args = [],
                Kwargs = Py.Dict(("characterID", new PyInt(42))), Session = session },
        })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal("ALPHA_INJECTOR_ARGUMENTS_INVALID", error.Error.UserErrorMessage);
        }
    }

    [PgFact]
    public async Task GetSkillChangesForISIS_answers_an_empty_change_list_when_no_ISIS_skill_changes_are_pending()
    {
        await using var rig = await Rig.CreateAsync();
        var result = Assert.IsType<PyList>(await Rig.CallAsync(rig.Handler, Rig.Session(rig.CharacterId).Session, "GetSkillChangesForISIS"));
        Assert.Empty(result.Items);
    }

    [PgFact]
    public async Task GetSkillChangesForISIS_returns_sorted_cumulative_positive_deltas_for_four_reads_then_clears()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        await rig.GrantAsync(characterId, (3436, 1, 100), (3300, 1, 50));
        await rig.GrantTrackedAsync(characterId, (3436, 1, 130), (3300, 1, 75));
        await rig.GrantTrackedAsync(characterId, (3436, 1, 150), (3300, 1, 100));

        for (var read = 0; read < 4; read++)
        {
            var changes = Assert.IsType<PyList>(await Rig.CallAsync(
                rig.Handler, Rig.Session(characterId).Session, "GetSkillChangesForISIS"));
            Assert.Collection(changes.Items,
                entry => Assert.Equal(Py.Tuple(new PyInt(3300), new PyInt(50)), entry),
                entry => Assert.Equal(Py.Tuple(new PyInt(3436), new PyInt(50)), entry));
        }

        var consumed = Assert.IsType<PyList>(await Rig.CallAsync(
            rig.Handler, Rig.Session(characterId).Session, "GetSkillChangesForISIS"));
        Assert.Empty(consumed.Items);
    }

[PgFact]
    public async Task Large_skill_injectors_convert_five_for_one_and_combining_leaves_the_remainder()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var characterId = rig.CharacterId;
        var small = rig.CatalogForTest.ItemTypeId("Small Skill Injector");
        var large = rig.CatalogForTest.ItemTypeId("Large Skill Injector");
        Assert.NotNull(small);
        Assert.NotNull(large);
        var original = await rig.CreateItemAsync(new Eve.Inventory.NewItem(large.Value, characterId, 60_000_001, 4, 1, true));
        var session = Rig.Session(characterId).Session;
        session.Set("stationid", new PyInt(60_000_001));

        Assert.Equal(PyNone.Instance, await Rig.CallAsync(rig.Handler, session, "SplitSkillInjector", new PyLong(original), new PyInt(1)));
        var smallStack = Assert.Single(await rig.ItemStore.InLocationAsync(60_000_001, characterId));
        Assert.Equal((small.Value, 5L), (smallStack.TypeId, smallStack.Quantity));
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Rig.CallAsync(rig.Handler, session, "CombineSkillInjector", new PyLong(smallStack.Id), new PyInt(4)));
        Assert.Equal("CombineSkillInjectorTooFewInjectors", error.Error.UserErrorMessage);
        var extra = await rig.CreateItemAsync(new Eve.Inventory.NewItem(small.Value, characterId, 60_000_001, 4, 7, false));
        Assert.Equal(PyNone.Instance, await Rig.CallAsync(rig.Handler, session, "CombineSkillInjector", new PyLong(extra), new PyInt(7)));
        Assert.Equal(2, (await rig.ItemStore.GetAsync(extra))?.Quantity);
        var combined = Assert.Single(await rig.ItemStore.InLocationAsync(60_000_001, characterId), item => item.TypeId == large.Value);
        Assert.Equal((large.Value, 1L), (combined.TypeId, combined.Quantity));
    }

[PgFact]
    public async Task Injector_transformations_preserve_active_ship_cargo_in_space_and_station()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var characterId = rig.CharacterId;
        var small = rig.CatalogForTest.ItemTypeId("Small Skill Injector");
        var large = rig.CatalogForTest.ItemTypeId("Large Skill Injector");
        Assert.NotNull(small);
        Assert.NotNull(large);
        const long ship = 12345678;
        var original = await rig.CreateItemAsync(new Eve.Inventory.NewItem(large.Value, characterId, ship, 5, 1, false));
        var session = Rig.Session(characterId).Session;
        session.Set("shipid", new PyLong(ship));

        await Rig.CallAsync(rig.Handler, session, "SplitSkillInjector", new PyLong(original), new PyInt(1));
        var split = Assert.Single(await rig.ItemStore.InLocationAsync(ship, characterId));
        Assert.Equal((small.Value, 5L, 5), (split.TypeId, split.Quantity, split.Flag));

        session.Set("stationid", new PyInt(60_000_001));
        await Rig.CallAsync(rig.Handler, session, "CombineSkillInjector", new PyLong(split.Id), new PyInt(5));
        var combined = Assert.Single(await rig.ItemStore.InLocationAsync(ship, characterId));
        Assert.Equal((large.Value, 1L, 5), (combined.TypeId, combined.Quantity, combined.Flag));
    }

    [PgFact]
    public async Task Splitting_an_oversized_skill_injector_stack_refuses_before_mutation()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var characterId = rig.CharacterId;
        var large = rig.CatalogForTest.ItemTypeId("Large Skill Injector");
        var small = rig.CatalogForTest.ItemTypeId("Small Skill Injector");
        Assert.NotNull(large);
        Assert.NotNull(small);
        const long station = 60_000_001;
        var quantity = long.MaxValue / 5 + 1;
        var itemId = await rig.CreateItemAsync(new Eve.Inventory.NewItem(large.Value, characterId, station, 4, quantity, false));
        var session = Rig.Session(characterId).Session;
        session.Set("stationid", new PyInt(station));

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Rig.CallAsync(rig.Handler, session, "SplitSkillInjector", new PyLong(itemId), new PyLong(quantity)));
        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal(quantity, (await rig.ItemStore.GetAsync(itemId))?.Quantity);
        Assert.DoesNotContain(await rig.ItemStore.InLocationAsync(station, characterId), item => item.TypeId == small.Value);
    }

    [PgFact]
    public async Task The_skills_of_a_character_come_as_entries_in_type_order_with_their_item_fields()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        await rig.GrantAsync(characterId, (3315, 0, 0), (3300, 4, 45_255), (3301, 1, 250));
        var (session, _) = Rig.Session(characterId);

        var skills = (PyDict)await Rig.CallAsync(rig.Handler, session, "GetSkills");
        Assert.Equal([3300L, 3301, 3315], skills.Entries.Select(e => ((PyInt)e.Key).Value));

        var gunnery = (PyObjectEx)skills.Entries[0].Value;
        var header = (PyTuple)gunnery.Header;
        Assert.Equal(new PyToken(SkillWire.EntryClass), header.Items[0]);
        Assert.Equal(new PyTuple([new PyInt(3300), new PyInt(4), new PyInt(45_255), new PyInt(1), PyNone.Instance]), header.Items[1]);
        var state = ((PyDict)header.Items[2]).Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value);
        Assert.Equal(["itemID", "ownerID", "locationID", "flagID", "groupID", "categoryID", "groupName", "published", "inTraining"], ((PyDict)header.Items[2]).Entries.Select(e => JsSemantics.StringValue(e.Key)!));
        Assert.Equal(new PyLong(SkillWire.ItemId(characterId, 3300)), state["itemID"]);
        Assert.Equal((new PyInt(characterId), new PyInt(characterId), new PyInt(7), new PyInt(255), new PyInt(16)), ((PyValue)state["ownerID"], state["locationID"], state["flagID"], state["groupID"], state["categoryID"]));
        Assert.Equal((new PyStr("Gunnery"), PyBool.True, PyBool.False), ((PyValue)state["groupName"], state["published"], state["inTraining"]));

        // an unpublished skill says so, and an untrained one is there at level 0
        var repair = (PyTuple)((PyTuple)((PyObjectEx)skills.Entries[2].Value).Header).Items[1];
        Assert.Equal(new PyTuple([new PyInt(3315), new PyInt(0), new PyInt(0), new PyInt(4), PyNone.Instance]), repair);
        Assert.Equal(PyBool.False, ((PyDict)((PyTuple)((PyObjectEx)skills.Entries[2].Value).Header).Items[2]).Entries.Single(e => JsSemantics.StringValue(e.Key) == "published").Value);
    }

    [PgFact]
    public async Task The_whole_list_is_the_same_as_the_trained_list_and_the_skill_info_holds_both_with_the_points()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        await rig.GrantAsync(characterId, (3300, 4, 45_255), (3301, 1, 250));
        var (session, _) = Rig.Session(characterId);
        var skills = await Rig.CallAsync(rig.Handler, session, "GetSkills");
        Assert.Equal(skills, await Rig.CallAsync(rig.Handler, session, "GetAllSkills"));
        Assert.Equal(new PyInt(45_505), await Rig.CallAsync(rig.Handler, session, "GetSkillPoints"));

        var info = ((PyDict)((PyObject)await Rig.CallAsync(rig.Handler, session, "GetMySkillInfo")).Args)
            .Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value);
        Assert.Equal(skills, info["skills"]);
        Assert.Equal((new PyInt(45_505), new PyInt(0), new PyList([])), ((PyValue)info["skillPoints"], info["freeSkillPoints"], info["queue"]));
    }

    [PgFact]
    public async Task A_character_with_no_skills_has_none_and_no_points()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = Rig.Session(9);
        Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetSkills"));
        Assert.Equal(new PyInt(0), await Rig.CallAsync(rig.Handler, session, "GetSkillPoints"));
    }

    [PgFact]
    public async Task Characters_do_not_see_each_others_skills()
    {
        await using var rig = await Rig.CreateAsync();
        var firstCharacterId = rig.CharacterId;
        var otherCharacterId = await rig.CreateCharacterAsync("Skills Other Character");
        await rig.GrantAsync(firstCharacterId, (3300, 4, 45_255));
        await rig.GrantAsync(otherCharacterId, (3301, 1, 250));
        var (otherSession, _) = Rig.Session(otherCharacterId);
        Assert.Equal([3301L], ((PyDict)await Rig.CallAsync(rig.Handler, otherSession, "GetSkills")).Entries.Select(e => ((PyInt)e.Key).Value));
    }

    [PgFact]
    public async Task Without_a_character_the_skill_questions_are_answered_with_none()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = Rig.Session(null);
        foreach (var method in new[] { "GetSkills", "GetAllSkills", "GetSkillPoints", "GetMySkillInfo" })
        {
            Assert.Equal(PyNone.Instance, await Rig.CallAsync(rig.Handler, session, method));
        }
    }

    [PgFact]
    public async Task The_fixed_answers_are_the_recorded_ones()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = Rig.Session(rig.CharacterId);
        async Task<PyValue> Ask(string method) => await Rig.CallAsync(rig.Handler, session, method);

        Assert.Equal(new PyInt(0), await Ask("GetFreeSkillPoints"));
        Assert.Equal(new PyList([]), await Ask("GetSkillQueue"));
        Assert.Equal(new PyList([]), await Ask("GetMySkillQueue"));
        Assert.Equal(new PyTuple([new PyList([]), new PyInt(0)]), await Ask("GetSkillQueueAndFreePoints"));
        Assert.Equal(new PyDict(new[] { (164, 19), (165, 20), (166, 20), (167, 20), (168, 20) }
            .Select(attribute => new KeyValuePair<PyValue, PyValue>(new PyInt(attribute.Item1), new PyInt(attribute.Item2))).ToList()), await Ask("GetAttributes"));
        Assert.Equal(new PyList([]), await Ask("GetCharacterAttributeModifiers"));
        Assert.Equal(new PyDict([]), await Ask("GetBoosters"));
        Assert.Equal(new PyDict([]), await Ask("GetImplants"));
        Assert.Equal(new PyList([]), await Ask("GetSkillHistory"));
        Assert.Equal(new PyDict([]), await Ask("GetFreeSkillPointsAppliedToQueue"));
        Assert.Equal(new PyDict([]), await Ask("GetFreeSkillPointsAppliedToSkills"));
        var respec = ((PyDict)((PyObject)await Ask("GetRespecInfo")).Args).Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value);
        Assert.Equal((new PyInt(2), PyNone.Instance, PyNone.Instance), ((PyValue)respec["freeRespecs"], respec["lastRespecDate"], respec["nextTimedRespec"]));
    }

    [PgFact]
    public async Task RespecCharacter_persists_attributes_uses_the_timed_remap_first_and_notifies_the_client()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, sink) = Rig.Session(rig.CharacterId);
        var attributes = new PyDict(
        [
            new(new PyInt(164), new PyInt(27)),
            new(new PyInt(165), new PyInt(21)),
            new(new PyInt(166), new PyInt(17)),
            new(new PyInt(167), new PyInt(17)),
            new(new PyInt(168), new PyInt(17)),
        ]);

        Assert.Equal(PyNone.Instance, await Rig.CallAsync(rig.Handler, session, "RespecCharacter", attributes));
        Assert.Equal(attributes, await Rig.CallAsync(rig.Handler, session, "GetAttributes"));

        var respec = ((PyDict)((PyObject)await Rig.CallAsync(rig.Handler, session, "GetRespecInfo")).Args)
            .Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value);
        var now = Py.FileTimeFromUnixMs(Rig.ClockMs);
        Assert.Equal(new PyInt(2), respec["freeRespecs"]);
        Assert.Equal(new PyLong(now), respec["lastRespecDate"]);
        Assert.Equal(new PyLong(now + 365L * 24 * 60 * 60 * 10_000_000), respec["nextTimedRespec"]);
        Assert.Contains(sink.Sent, packet =>
            packet is PyObject { Name: PyStr name, Args: PyTuple args } &&
            name.Value.EndsWith("Notification", StringComparison.Ordinal) &&
            Eve.Macho.MachoAddress.Decode(args.Items[2]).BroadcastId == "OnRespecInfoChanged");
    }

    [PgFact]
    public async Task A_second_remap_uses_a_bonus_without_advancing_the_timed_remap()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = Rig.Session(rig.CharacterId);
        PyDict Map(int charisma, int intelligence, int memory, int perception, int willpower) => new(
        [
            new(new PyInt(164), new PyInt(charisma)),
            new(new PyInt(165), new PyInt(intelligence)),
            new(new PyInt(166), new PyInt(memory)),
            new(new PyInt(167), new PyInt(perception)),
            new(new PyInt(168), new PyInt(willpower)),
        ]);

        await Rig.CallAsync(rig.Handler, session, "RespecCharacter", Map(27, 21, 17, 17, 17));
        var first = ((PyDict)((PyObject)await Rig.CallAsync(rig.Handler, session, "GetRespecInfo")).Args)
            .Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value);
        rig.Wait(TimeSpan.FromHours(1));
        await Rig.CallAsync(rig.Handler, session, "RespecCharacter", Map(21, 27, 17, 17, 17));
        var second = ((PyDict)((PyObject)await Rig.CallAsync(rig.Handler, session, "GetRespecInfo")).Args)
            .Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value);

        Assert.Equal(new PyInt(1), second["freeRespecs"]);
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(Rig.ClockMs + 3_600_000L)), second["lastRespecDate"]);
        Assert.Equal(first["nextTimedRespec"], second["nextTimedRespec"]);
    }

    [PgFact]
    public async Task Concurrent_retries_for_the_same_remap_consume_only_one_respec()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = Rig.Session(rig.CharacterId);
        var attributes = new PyDict(
        [
            new(new PyInt(164), new PyInt(27)),
            new(new PyInt(165), new PyInt(21)),
            new(new PyInt(166), new PyInt(17)),
            new(new PyInt(167), new PyInt(17)),
            new(new PyInt(168), new PyInt(17)),
        ]);

        await Task.WhenAll(
            Rig.CallAsync(rig.Handler, session, "RespecCharacter", attributes),
            Rig.CallAsync(rig.Handler, session, "RespecCharacter", attributes));
        var respec = ((PyDict)((PyObject)await Rig.CallAsync(rig.Handler, session, "GetRespecInfo")).Args)
            .Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value);
        Assert.Equal(new PyInt(2), respec["freeRespecs"]);
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(Rig.ClockMs)), respec["lastRespecDate"]);
    }

    [PgFact]
    public async Task An_invalid_remap_is_refused_without_using_a_respec()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = Rig.Session(rig.CharacterId);
        var invalid = new PyDict(
        [
            new(new PyInt(164), new PyInt(27)),
            new(new PyInt(165), new PyInt(20)),
            new(new PyInt(166), new PyInt(17)),
            new(new PyInt(167), new PyInt(17)),
            new(new PyInt(168), new PyInt(17)),
        ]);

        await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(
            () => Rig.CallAsync(rig.Handler, session, "RespecCharacter", invalid));
        var respec = ((PyDict)((PyObject)await Rig.CallAsync(rig.Handler, session, "GetRespecInfo")).Args)
            .Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value);
        Assert.Equal(new PyInt(2), respec["freeRespecs"]);
        Assert.Equal(PyNone.Instance, respec["lastRespecDate"]);
        Assert.Equal(PyNone.Instance, respec["nextTimedRespec"]);
    }

    [PgFact]
    public async Task Smuggling_chance_is_the_attribute_445_of_the_pilot_after_its_implants_and_is_zero_without_one()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        Assert.Equal(0d, await SkillHandlerService.SmugglingChanceAsync(rig.ItemStore, rig.Dogma, rig.Store, characterId, CancellationToken.None));

        await rig.CreateItemAsync(new Eve.Inventory.NewItem(9942, characterId, characterId, 89, Singleton: true));
        Assert.Equal(0.25d, await SkillHandlerService.SmugglingChanceAsync(rig.ItemStore, rig.Dogma, rig.Store, characterId, CancellationToken.None));
    }

    [PgFact]
    public async Task Booster_activation_persists_side_effects_and_expiry_and_the_real_reader_returns_them()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        const long stationId = 600001;
        var implantId = await rig.CreateItemAsync(new Eve.Inventory.NewItem(9941, characterId, characterId, 89, Singleton: true));
        var boosterStackId = await rig.CreateItemAsync(new Eve.Inventory.NewItem(
            2838, characterId, stationId, 4, Quantity: 3, Singleton: false));

        Assert.Equal(true, await rig.Handler.TryActivateBoosterAsync(
            characterId, boosterStackId, "boosterPrimary", stationId, null));

        var remainder = await rig.ItemStore.GetAsync(boosterStackId);
        Assert.Equal(2, remainder!.Quantity);
        var activeItem = Assert.Single(await rig.ItemStore.InLocationAsync(characterId, characterId), item => item.Flag == 88);
        var nowFileTime = Py.FileTimeFromUnixMs(rig.Now);
        var state = await rig.Store.ActiveSkillBoosterAsync(characterId, activeItem.Id, nowFileTime);
        Assert.NotNull(state);
        Assert.Equal(new[] { 7002 }, state.SideEffectIds);

        var (session, _) = Rig.Session(characterId);
        async Task<PyValue> Ask(string method, params PyValue[] args) =>
            await Rig.CallAsync(rig.Handler, session, method, args);

        Assert.Equal(
            new PyDict([new KeyValuePair<PyValue, PyValue>(
                new PyInt(2),
                Py.KeyVal(("typeID", new PyInt(9941)), ("itemID", new PyLong(implantId))))]),
            await Ask("GetImplants"));
        Assert.Equal(
            new PyDict([new KeyValuePair<PyValue, PyValue>(
                new PyInt(2838),
                Py.KeyVal(
                    ("boosterID", InventoryWire.Id(activeItem.Id)),
                    ("boosterTypeID", new PyInt(2838)),
                    ("boosterDuration", Py.Number(60_000d)),
                    ("boosterSlot", new PyInt(1)),
                    ("expiryTime", new PyLong(state.ExpiryFileTime)),
                    ("sideEffectIDs", new PyList([new PyInt(7002)]))))]),
            await Ask("GetBoosters"));
        Assert.Equal(new PyList([Py.Tuple(
                new PyLong(activeItem.Id), new PyInt(2838), new PyInt((int)Eve.Dogma.Operation.ModAdd), Py.Number(4))]),
            await Ask("GetCharacterAttributeModifiers", new PyInt(164)));
        Assert.Equal(new PyList([Py.Tuple(
                new PyLong(activeItem.Id), new PyInt(2838), new PyInt((int)Eve.Dogma.Operation.ModAdd), Py.Number(-2))]),
            await Ask("GetCharacterAttributeModifiers", new PyInt(165)));
        Assert.Equal(new PyList([Py.Tuple(
                new PyLong(implantId), new PyInt(9941), new PyInt((int)Eve.Dogma.Operation.ModAdd), Py.Number(3))]),
            await Ask("GetCharacterAttributeModifiers", new PyInt(166)));
        var allModifiers = Assert.IsType<PyList>(await Ask("GetCharacterAttributeModifiers"));
        Assert.Equal(3, allModifiers.Items.Count);

        rig.Wait(TimeSpan.FromMinutes(2));
        Assert.Equal(new PyDict([]), await Ask("GetBoosters"));
        Assert.Equal(activeItem, await rig.ItemStore.GetAsync(activeItem.Id));
        Assert.Single(await rig.Store.ExpiredSkillBoostersAsync(characterId, Py.FileTimeFromUnixMs(rig.Now)));
        Assert.Null(await rig.Store.ActiveSkillBoosterAsync(
            characterId, activeItem.Id, Py.FileTimeFromUnixMs(rig.Now)));
    }

    [PgFact]
    public async Task Empty_augmentation_ownership_returns_the_empty_wire_shapes()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = Rig.Session(rig.CharacterId);

        Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetImplants"));
        Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetBoosters"));
        Assert.Equal(new PyList([]), await Rig.CallAsync(rig.Handler, session, "GetCharacterAttributeModifiers", new PyInt(164)));

        var (unbound, _) = Rig.Session(null);
        Assert.Equal(new PyList([]), await Rig.CallAsync(rig.Handler, unbound, "GetCharacterAttributeModifiers", new PyInt(164)));
    }

    [PgFact]
    public async Task Skill_book_in_an_owned_local_container_is_injected_once()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        const long station = 60_000_001;
        var session = Rig.Session(character).Session;
        var foreign = await rig.CreateItemAsync(new(23, character + 1, station, 4, 1, true));
        var foreignBook = await rig.CreateItemAsync(new(3300, character, foreign, 0, 1, true));
        await Assert.ThrowsAsync<MachoWrappedException>(() => Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(foreignBook)])));
        Assert.NotNull(await rig.ItemStore.GetAsync(foreignBook));
        var outer = await rig.CreateItemAsync(new(23, character, station, 4, 1, true));
        var inner = await rig.CreateItemAsync(new(23, character, outer, 0, 1, true));
        var book = await rig.CreateItemAsync(new(3300, character, inner, 0, 2, false));
        var result = Assert.IsType<PyList>(await Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
        Assert.Equal([new PyInt(3300)], result.Items);
        Assert.Equal(1, (await rig.ItemStore.GetAsync(book))!.Quantity);
        Assert.Contains(await rig.Store.ForCharacterAsync(character), skill => skill.TypeId == 3300);
        await Assert.ThrowsAsync<MachoWrappedException>(() => Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
        Assert.Equal(1, (await rig.ItemStore.GetAsync(book))!.Quantity);
    }

    [PgFact]
    public async Task Booster_in_an_owned_local_container_is_consumed_but_remote_and_foreign_containers_are_not()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        const long station = 60_000_001;
        var remote = await rig.CreateItemAsync(new(23, character, station + 1, 4, 1, true));
        var foreign = await rig.CreateItemAsync(new(23, character + 1, station, 4, 1, true));
        var remoteBooster = await rig.CreateItemAsync(new(2838, character, remote, 0, 1, true));
        var foreignBooster = await rig.CreateItemAsync(new(2838, character, foreign, 0, 1, true));
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Handler.UseBoosterAsync(character, remoteBooster, remote, station, null));
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Handler.UseBoosterAsync(character, foreignBooster, foreign, station, null));
        Assert.NotNull(await rig.ItemStore.GetAsync(remoteBooster));
        Assert.NotNull(await rig.ItemStore.GetAsync(foreignBooster));
        var local = await rig.CreateItemAsync(new(23, character, station, 4, 1, true));
        var booster = await rig.CreateItemAsync(new(2838, character, local, 0, 2, false));
        var result = await rig.Handler.UseBoosterAsync(character, booster, local, station, null);
        Assert.Equal(2, result.Changes.Count);
        Assert.Equal(1, (await rig.ItemStore.GetAsync(booster))!.Quantity);
        Assert.NotEmpty((await rig.Store.ActiveSkillBoostersAsync(character, Py.FileTimeFromUnixMs(rig.Now))));
    }

    [PgFact]
    public async Task Skill_book_in_container_aboard_an_owned_docked_ship_can_be_injected()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        const long station = 60_000_001;
        var session = Rig.Session(character).Session;
        var foreignShip = await rig.CreateItemAsync(new(91_010, character + 1, station, 4, 1, true));
        var foreignContainer = await rig.CreateItemAsync(new(23, character, foreignShip, 5, 1, true));
        var inaccessibleBook = await rig.CreateItemAsync(new(3300, character, foreignContainer, 0, 1, true));
        await Assert.ThrowsAsync<MachoWrappedException>(() => Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(inaccessibleBook)])));
        Assert.NotNull(await rig.ItemStore.GetAsync(inaccessibleBook));
        var ship = await rig.CreateItemAsync(new(91_010, character, station, 4, 1, true));
        var container = await rig.CreateItemAsync(new(23, character, ship, 5, 1, true));
        var book = await rig.CreateItemAsync(new(3300, character, container, 0, 1, true));
        var result = Assert.IsType<PyList>(await Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
        Assert.Equal([new PyInt(3300)], result.Items);
        Assert.Null(await rig.ItemStore.GetAsync(book));
        var directBook = await rig.CreateItemAsync(new(3301, character, ship, 5, 1, true));
        var directResult = Assert.IsType<PyList>(await Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(directBook)])));
        Assert.Equal([new PyInt(3301)], directResult.Items);
        Assert.Null(await rig.ItemStore.GetAsync(directBook));
    }

    [PgFact]
    public async Task Booster_in_container_aboard_an_owned_docked_ship_can_be_consumed()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        const long station = 60_000_001;
        var distantShip = await rig.CreateItemAsync(new(91_010, character, station + 1, 4, 1, true));
        var distantContainer = await rig.CreateItemAsync(new(23, character, distantShip, 5, 1, true));
        var inaccessibleBooster = await rig.CreateItemAsync(new(2838, character, distantContainer, 0, 1, true));
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Handler.UseBoosterAsync(character, inaccessibleBooster, distantContainer, station, null));
        Assert.NotNull(await rig.ItemStore.GetAsync(inaccessibleBooster));
        var ship = await rig.CreateItemAsync(new(91_010, character, station, 4, 1, true));
        var container = await rig.CreateItemAsync(new(23, character, ship, 5, 1, true));
        var booster = await rig.CreateItemAsync(new(2838, character, container, 0, 1, true));
        await rig.Handler.UseBoosterAsync(character, booster, container, station, null);
        var activated = await rig.ItemStore.GetAsync(booster);
        Assert.Equal(character, activated!.LocationId);
        Assert.Equal(88, activated.Flag);
        var directBooster = await rig.CreateItemAsync(new(91_009, character, ship, 5, 1, true));
        await rig.Handler.UseBoosterAsync(character, directBooster, ship, station, null);
        Assert.Equal(character, (await rig.ItemStore.GetAsync(directBooster))!.LocationId);
    }

    [PgFact]
    public async Task Skill_book_and_booster_in_a_container_in_active_ship_cargo_can_be_used_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        var ship = await rig.CreateItemAsync(new(91_010, character, 30_000_001, 0, 1, true));
        session.Set("stationid", PyNone.Instance);
        session.Set("shipid", new PyLong(ship));
        session.Set("solarsystemid", new PyInt(30_000_001));
        var container = await rig.CreateItemAsync(new(23, character, ship, 5, 1, true));
        var book = await rig.CreateItemAsync(new(3300, character, container, 0, 1, true));
        var booster = await rig.CreateItemAsync(new(2838, character, container, 0, 1, true));
        var result = Assert.IsType<PyList>(await Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
        Assert.Equal([new PyInt(3300)], result.Items);
        Assert.Null(await rig.ItemStore.GetAsync(book));
        await rig.Handler.UseBoosterAsync(character, booster, container, null, ship);
        var activated = await rig.ItemStore.GetAsync(booster);
        Assert.Equal(character, activated!.LocationId);
        Assert.Equal(88, activated.Flag);
    }

    [PgFact]
    public async Task Skill_book_in_space_container_requires_the_pilots_access_check()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        session.Set("stationid", PyNone.Instance);
        session.Set("solarsystemid", new PyInt(30_000_001));
        var container = await rig.CreateItemAsync(new(23, character, 30_000_001, 0, 1, true));
        var book = await rig.CreateItemAsync(new(3300, character, container, 0, 1, true));
        var allowed = false;
        var calls = 0;
        rig.Handler.CanUseSpaceContainerAsync = (actualSession, actualContainer, _) =>
        {
            Assert.Same(session, actualSession);
            Assert.Equal(container, actualContainer.Id);
            calls++;
            return Task.FromResult(allowed);
        };
        await Assert.ThrowsAsync<MachoWrappedException>(() => Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
        Assert.NotNull(await rig.ItemStore.GetAsync(book));
        allowed = true;
        var result = Assert.IsType<PyList>(await Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
        Assert.Equal([new PyInt(3300)], result.Items);
        Assert.Equal(2, calls);
        Assert.Null(await rig.ItemStore.GetAsync(book));
    }

    [PgFact]
    public async Task Booster_in_space_container_requires_the_pilots_access_check()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        session.Set("stationid", PyNone.Instance);
        session.Set("solarsystemid", new PyInt(30_000_001));
        var container = await rig.CreateItemAsync(new(23, character, 30_000_001, 0, 1, true));
        var booster = await rig.CreateItemAsync(new(2838, character, container, 0, 1, true));
        var allowed = false;
        rig.Handler.CanUseSpaceContainerAsync = (actualSession, actualContainer, _) =>
        {
            Assert.Same(session, actualSession);
            Assert.Equal(container, actualContainer.Id);
            return Task.FromResult(allowed);
        };
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Handler.UseBoosterAsync(character, booster, container, null, null, default, session));
        Assert.Equal(container, (await rig.ItemStore.GetAsync(booster))!.LocationId);
        var otherSession = Rig.Session(character + 1).Session;
        otherSession.Set("stationid", PyNone.Instance);
        otherSession.Set("solarsystemid", new PyInt(30_000_001));
        allowed = true;
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Handler.UseBoosterAsync(character, booster, container, null, null, default, otherSession));
        Assert.Equal(container, (await rig.ItemStore.GetAsync(booster))!.LocationId);
        await rig.Handler.UseBoosterAsync(character, booster, container, null, null, default, session);
        var activated = await rig.ItemStore.GetAsync(booster);
        Assert.Equal(character, activated!.LocationId);
        Assert.Equal(88, activated.Flag);
    }

    [PgFact]
    public async Task Space_container_is_locked_before_checking_access_for_skills_and_boosters()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        session.Set("stationid", PyNone.Instance);
        session.Set("solarsystemid", new PyInt(30_000_001));
        var container = await rig.CreateItemAsync(new(23, character, 30_000_001, 0, 1, true));
        var book = await rig.CreateItemAsync(new(3300, character, container, 0, 1, true));
        var booster = await rig.CreateItemAsync(new(2838, character, container, 0, 1, true));
        var checks = 0;
        rig.Handler.CanUseSpaceContainerAsync = async (actualSession, actualContainer, token) =>
        {
            Assert.Same(session, actualSession);
            Assert.Equal(container, actualContainer.Id);
            await using var command = rig.Source.CreateCommand($"SELECT id FROM {rig.SchemaForTest}i.items WHERE id = $1 FOR UPDATE NOWAIT");
            command.Parameters.Add(new NpgsqlParameter { Value = container });
            var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync(token));
            Assert.Equal("55P03", error.SqlState);
            checks++;
            return true;
        };
        var result = Assert.IsType<PyList>(await Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
        Assert.Equal([new PyInt(3300)], result.Items);
        await rig.Handler.UseBoosterAsync(character, booster, container, null, null, default, session);
        Assert.Equal(2, checks);
        Assert.Null(await rig.ItemStore.GetAsync(book));
        Assert.Equal(character, (await rig.ItemStore.GetAsync(booster))!.LocationId);
    }

    [PgFact]
    public async Task Secure_container_skill_book_requires_the_current_password_grant()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        var container = await rig.CreateItemAsync(new(23, character, 60_000_001, 4, 1, true));
        var book = await rig.CreateItemAsync(new(3301, character, container, 64, 1, true));
        var revision = Guid.NewGuid();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await Sql.ExecuteAsync(connection, transaction, $"""
                INSERT INTO {rig.SchemaForTest}i.secure_containers(item_id) VALUES ($1)
                """, default, container);
            await Sql.ExecuteAsync(connection, transaction, $"""
                INSERT INTO {rig.SchemaForTest}i.secure_container_passwords(item_id, password_type, verifier, revision, password_owner_id)
                VALUES ($1, 1, decode(repeat('00', 48), 'hex'), $2, $3)
                """, default, container, revision, character);
            await transaction.CommitAsync();
        }
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
        Assert.Equal(Eve.Inventory.PgItemStore.SecurePasswordRequired, error.SqlState);
        Assert.NotNull(await rig.ItemStore.GetAsync(book));
        Assert.DoesNotContain(await rig.Store.ForCharacterAsync(character), skill => skill.TypeId == 3301);
        session.GrantSecureContainerAccess(container, 1, Guid.NewGuid());
        var stale = await Assert.ThrowsAsync<PostgresException>(() =>
            Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
        Assert.Equal(Eve.Inventory.PgItemStore.SecurePasswordRequired, stale.SqlState);
        Assert.NotNull(await rig.ItemStore.GetAsync(book));
        Assert.DoesNotContain(await rig.Store.ForCharacterAsync(character), skill => skill.TypeId == 3301);

        session.GrantSecureContainerAccess(container, 1, revision);
        var result = Assert.IsType<PyList>(await Rig.CallAsync(rig.Handler, session, "InjectSkillIntoBrain", new PyList([new PyLong(book)])));
        Assert.Equal([new PyInt(3301)], result.Items);
        Assert.Null(await rig.ItemStore.GetAsync(book));
    }

    [PgFact]
    public async Task Booster_unavailable_item_uses_client_inventory_error_without_consuming_items()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        const long station = 60_000_001;
        var foreign = await rig.CreateItemAsync(new(2838, character + 1, station, 4, 1, true));
        var wrongType = await rig.CreateItemAsync(new(23, character, station, 4, 1, true));
        var remote = await rig.CreateItemAsync(new(2838, character, station + 1, 4, 1, true));
        var local = await rig.CreateItemAsync(new(2838, character, station, 4, 1, true));
        var staleLocation = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Handler.UseBoosterAsync(character, local, station + 1, station, null));
        Assert.Equal("FakeItemNotFound", staleLocation.Error.UserErrorMessage);
        Assert.NotNull(await rig.ItemStore.GetAsync(local));
        foreach (var itemId in new[] { foreign, wrongType, remote })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
                rig.Handler.UseBoosterAsync(character, itemId, null, station, null));
            Assert.Equal("FakeItemNotFound", error.Error.UserErrorMessage);
            Assert.NotNull(await rig.ItemStore.GetAsync(itemId));
        }
        Assert.Empty(await rig.Store.ActiveSkillBoostersAsync(character, Py.FileTimeFromUnixMs(rig.Now)));
    }

    [PgFact]
    public async Task Booster_wire_exposes_each_occupied_slot_for_the_consume_menu()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        const long station = 60_000_001;
        var session = Rig.Session(character).Session;
        var first = await rig.CreateItemAsync(new(2838, character, station, 4, 2, false));
        var second = await rig.CreateItemAsync(new(91_009, character, station, 4, 1, true));
        await rig.GrantAsync(character, (3301, 1, 250));
        Assert.IsType<QueueSaved>(await rig.Training.SaveQueueAsync(character, 34, [new(3301, 2)], true, [character]));
        var reconciled = 0;
        rig.Training.ReconcileTrainingSlotsAsync = (connection, transaction, accountId, _, _) =>
        {
            Assert.Equal(34, accountId);
            Assert.Same(connection, transaction.Connection);
            reconciled++;
            return Task.FromResult<Func<Task>?>(null);
        };
        await rig.Handler.UseBoosterAsync(character, first, station, station, null);
        Assert.Equal(1, reconciled);
        var trainingStart = (await rig.Training.ViewAsync(character, 34)).State.ActiveStart;
        rig.Wait(TimeSpan.FromSeconds(1));

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Handler.UseBoosterAsync(character, first, station, station, null));
        Assert.Equal("OnlyOneBoosterActive", refused.Error.UserErrorMessage);
        var arguments = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(refused.Error.Payload).Header);
        var values = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(arguments.Items[1]).Items[1]);
        Assert.Collection(values.Entries,
            value =>
            {
                Assert.Equal("typeName", Assert.IsType<PyStr>(value.Key).Value);
                Assert.NotEmpty(Assert.IsType<PyStr>(value.Value).Value);
            },
            value =>
            {
                Assert.Equal("typeName2", Assert.IsType<PyStr>(value.Key).Value);
                Assert.Equal(values.Entries[0].Value, value.Value);
            });
        Assert.Equal(trainingStart, (await rig.Training.ViewAsync(character, 34)).State.ActiveStart);

        await rig.Handler.UseBoosterAsync(character, second, station, station, null);
        Assert.Equal(rig.Training.Now, (await rig.Training.ViewAsync(character, 34)).State.ActiveStart);

        var active = Assert.IsType<PyDict>(await Rig.CallAsync(rig.Handler, session, "GetBoosters"));
        Assert.Equal([1L, 2L], active.Entries.Select(entry => Notes.Number(Notes.Fields(entry.Value)["boosterSlot"])).Order());
        var readAfterRestart = SkillHandlerService.CreateAugmentationReader(rig.ItemStore, rig.Dogma, rig.Store,
            () => rig.Now, () => throw new InvalidOperationException("An active booster must not be rolled again."));
        var reopened = await readAfterRestart(character, CancellationToken.None);
        Assert.Equal([7004], Assert.Single(reopened.ActiveBoosters, booster => booster.ItemId == second).SideEffectIds);
    }

    [PgFact]
    public async Task A_live_legacy_booster_is_materialized_from_Dogma_instead_of_becoming_an_empty_snapshot()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        var activeItemId = await rig.CreateItemAsync(new Eve.Inventory.NewItem(
            2838, characterId, characterId, 88, Singleton: true));
        var (session, _) = Rig.Session(characterId);

        var boosters = await Rig.CallAsync(rig.Handler, session, "GetBoosters");
        var state = await rig.Store.ActiveSkillBoosterAsync(
            characterId, activeItemId, Py.FileTimeFromUnixMs(rig.Now));

        Assert.NotNull(state);
        Assert.True(state.ExpiryFileTime > Py.FileTimeFromUnixMs(rig.Now));
        Assert.Equal(new[] { 7002 }, state.SideEffectIds);
        Assert.Equal(
            new PyDict([new KeyValuePair<PyValue, PyValue>(
                new PyInt(2838),
                Py.KeyVal(
                    ("boosterID", InventoryWire.Id(activeItemId)),
                    ("boosterTypeID", new PyInt(2838)),
                    ("boosterDuration", Py.Number(60_000d)),
                    ("boosterSlot", new PyInt(1)),
                    ("expiryTime", new PyLong(state.ExpiryFileTime)),
                    ("sideEffectIDs", new PyList([new PyInt(7002)]))))]),
            boosters);
    }

    [PgFact]
    public async Task Activation_rejects_a_same_slot_legacy_booster_before_consuming_the_cargo_stack()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        const long stationId = 600001;
        var legacyActiveId = await rig.CreateItemAsync(new Eve.Inventory.NewItem(
            2838, characterId, characterId, 88, Singleton: true));
        var cargoStackId = await rig.CreateItemAsync(new Eve.Inventory.NewItem(
            2838, characterId, stationId, 4, Quantity: 2, Singleton: false));

        Assert.Null(await rig.Store.ActiveSkillBoosterAsync(
            characterId, legacyActiveId, Py.FileTimeFromUnixMs(rig.Now)));
        await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(async () =>
            await rig.Handler.TryActivateBoosterAsync(
                characterId, cargoStackId, "boosterPrimary", stationId, null));
        Assert.NotNull(await rig.Store.ActiveSkillBoosterAsync(
            characterId, legacyActiveId, Py.FileTimeFromUnixMs(rig.Now)));

        var legacyItem = await rig.ItemStore.GetAsync(legacyActiveId);
        var cargoItem = await rig.ItemStore.GetAsync(cargoStackId);
        Assert.NotNull(legacyItem);
        Assert.Equal(88, legacyItem.Flag);
        Assert.NotNull(cargoItem);
        Assert.Equal(2, cargoItem.Quantity);
        Assert.Equal(stationId, cargoItem.LocationId);
        Assert.Equal(4, cargoItem.Flag);
        Assert.Null(await rig.Store.ActiveSkillBoosterAsync(
            characterId, cargoStackId, Py.FileTimeFromUnixMs(rig.Now)));
    }

    [PgFact]
    public async Task Alpha_selected_free_skill_points_preview_and_commit_match_partial_and_clone_grade_balances()
    {
        await using var rig = await Rig.CreateAsync(
            settings: new TrainingSettings { HasOmega = _ => false },
            isAlphaClone: _ => true,
            useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        const int skillTypeId = 3307;
        var skill = rig.CatalogForTest.Get(skillTypeId)!;
        Assert.Equal(4, rig.CatalogForTest.AlphaMaxLevel(1, skillTypeId));
        var pointsAtLevelThree = Eve.Skills.SkillPoints.ForTraining(skill.Rank, 3);
        var pointsAtAlphaMaximum = Eve.Skills.SkillPoints.ForTraining(skill.Rank, 4);
        await rig.GrantAsync(character, (skillTypeId, 3, pointsAtLevelThree));

        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        var targets = new PyList([Py.Tuple(new PyInt(skillTypeId), new PyInt(5))]);
        await rig.GrantFreeSkillPointsAsync(character, 100);

        var partialPreview = await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToSkills", targets);
        Assert.Equal(
            new PyDict([new KeyValuePair<PyValue, PyValue>(new PyInt(skillTypeId), new PyInt(100))]),
            partialPreview);
        Assert.Equal(new PyInt(0), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", targets));
        var partiallyTrained = Assert.Single(await rig.Store.ForCharacterAsync(character));
        Assert.Equal(pointsAtLevelThree + 100, partiallyTrained.SkillPoints);
        Assert.Equal(3, partiallyTrained.Level);
        Assert.Equal(["OnServerSkillsChanged", "OnNewSkillQueueSaved", "OnFreeSkillPointsChanged"],
            Notes.Of(sink).Select(note => note.Name));
        sink.Sent.Clear();

        var pointsToAlphaMaximum = pointsAtAlphaMaximum - partiallyTrained.SkillPoints;
        await rig.GrantFreeSkillPointsAsync(character, pointsToAlphaMaximum + 50);
        var completePreview = await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToSkills", targets);
        Assert.Equal(
            new PyDict([new KeyValuePair<PyValue, PyValue>(new PyInt(skillTypeId), new PyInt(pointsToAlphaMaximum))]),
            completePreview);
        Assert.Equal(new PyInt(50), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", targets));
        var completed = Assert.Single(await rig.Store.ForCharacterAsync(character));
        Assert.Equal((4, pointsAtAlphaMaximum), (completed.Level, completed.SkillPoints));
        Assert.Equal(50, await rig.Store.FreeSkillPointsAsync(character));
        Assert.Equal(["OnServerSkillsChanged", "OnNewSkillQueueSaved", "OnFreeSkillPointsChanged"],
            Notes.Of(sink).Select(note => note.Name));
    }

    [PgFact]
    public async Task Alpha_queue_free_skill_points_preview_and_commit_match_partial_and_complete_balances()
    {
        await using var rig = await Rig.CreateAsync(
            settings: new TrainingSettings { HasOmega = _ => false },
            isAlphaClone: _ => true,
            useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        const int skillTypeId = 3310;
        var skill = rig.CatalogForTest.Get(skillTypeId)!;
        Assert.Equal(4, rig.CatalogForTest.AlphaMaxLevel(1, skillTypeId));
        var pointsAtLevelThree = Eve.Skills.SkillPoints.ForTraining(skill.Rank, 3);
        var pointsAtAlphaMaximum = Eve.Skills.SkillPoints.ForTraining(skill.Rank, 4);
        var owned = skill.Needs
            .Select(need =>
            {
                var prerequisite = rig.CatalogForTest.Get(need.TypeId)!;
                return (need.TypeId, need.Level, Eve.Skills.SkillPoints.ForTraining(prerequisite.Rank, need.Level));
            })
            .Append((skillTypeId, 3, pointsAtLevelThree))
            .ToArray();
        await rig.GrantAsync(character, owned);
        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        var saved = await rig.Training.SaveQueueAsync(
            character, 34, [new QueueEntry(skillTypeId, 4)], activate: false, [character],
            isAlphaClone: true, raceId: 1);
        Assert.IsType<QueueSaved>(saved);
        sink.Sent.Clear();

        await rig.GrantFreeSkillPointsAsync(character, 100);
        var partialPreview = await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToQueue");
        Assert.Equal(
            new PyDict([new KeyValuePair<PyValue, PyValue>(new PyInt(skillTypeId), new PyInt(100))]),
            partialPreview);
        Assert.Equal(new PyInt(0), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToQueue"));
        var partiallyTrained = Assert.Single(await rig.Store.ForCharacterAsync(character), row => row.TypeId == skillTypeId);
        Assert.Equal(pointsAtLevelThree + 100, partiallyTrained.SkillPoints);
        Assert.Equal(["OnServerSkillsChanged", "OnNewSkillQueueSaved", "OnFreeSkillPointsChanged"],
            Notes.Of(sink).Select(note => note.Name));
        sink.Sent.Clear();

        var pointsToAlphaMaximum = pointsAtAlphaMaximum - partiallyTrained.SkillPoints;
        await rig.GrantFreeSkillPointsAsync(character, pointsToAlphaMaximum);
        var completePreview = await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToQueue");
        Assert.Equal(
            new PyDict([new KeyValuePair<PyValue, PyValue>(new PyInt(skillTypeId), new PyInt(pointsToAlphaMaximum))]),
            completePreview);
        Assert.Equal(new PyInt(0), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToQueue"));
        var completed = Assert.Single(await rig.Store.ForCharacterAsync(character), row => row.TypeId == skillTypeId);
        Assert.Equal((4, pointsAtAlphaMaximum), (completed.Level, completed.SkillPoints));
        Assert.Empty((await rig.Training.ViewAsync(character, 34)).State.Entries);
        Assert.Equal(["OnServerSkillsChanged", "OnNewSkillQueueSaved", "OnFreeSkillPointsChanged"],
            Notes.Of(sink).Select(note => note.Name));
    }

    [PgFact]
    public async Task Alpha_direct_free_skill_points_use_the_clone_grade_cap_and_retries_are_silent()
    {
        await using var rig = await Rig.CreateAsync(
            settings: new TrainingSettings { HasOmega = _ => false },
            isAlphaClone: _ => true,
            useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        const int skillTypeId = 3307;
        var skill = rig.CatalogForTest.Get(skillTypeId)!;
        Assert.Equal(4, rig.CatalogForTest.AlphaMaxLevel(1, skillTypeId));
        var pointsAtLevelThree = Eve.Skills.SkillPoints.ForTraining(skill.Rank, 3);
        var pointsAtAlphaMaximum = Eve.Skills.SkillPoints.ForTraining(skill.Rank, 4);
        await rig.GrantAsync(character, (skillTypeId, 3, pointsAtLevelThree));
        await rig.GrantFreeSkillPointsAsync(character, pointsAtAlphaMaximum - pointsAtLevelThree + 200);
        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);

        var requestedThroughLevelFive = Eve.Skills.SkillPoints.ForTraining(skill.Rank, 5) - pointsAtLevelThree;
        Assert.Equal(new PyInt(200), await Rig.CallAsync(
            rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(skillTypeId), new PyLong(requestedThroughLevelFive)));
        var completed = Assert.Single(await rig.Store.ForCharacterAsync(character));
        Assert.Equal((4, pointsAtAlphaMaximum), (completed.Level, completed.SkillPoints));
        Assert.Equal(200, await rig.Store.FreeSkillPointsAsync(character));
        Assert.Equal(["OnServerSkillsChanged", "OnNewSkillQueueSaved", "OnFreeSkillPointsChanged"],
            Notes.Of(sink).Select(note => note.Name));
        sink.Sent.Clear();

        Assert.Equal(new PyInt(200), await Rig.CallAsync(
            rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(skillTypeId), new PyLong(requestedThroughLevelFive)));
        Assert.Equal(200, await rig.Store.FreeSkillPointsAsync(character));
        Assert.Equal((await rig.Store.ForCharacterAsync(character)).Single(), completed);
        Assert.Empty(sink.Sent);
    }

    [PgFact]
    public async Task Alpha_skills_without_a_clone_grade_allowance_do_not_spend_free_points()
    {
        await using var rig = await Rig.CreateAsync(
            isAlphaClone: _ => true,
            useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        const int skillTypeId = 2403;
        Assert.NotNull(rig.CatalogForTest.Get(skillTypeId));
        Assert.Equal(0, rig.CatalogForTest.AlphaMaxLevel(1, skillTypeId));
        await rig.GrantAsync(character, (skillTypeId, 0, 0));
        await rig.GrantFreeSkillPointsAsync(character, 1_000);
        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        var target = new PyList([Py.Tuple(new PyInt(skillTypeId), new PyInt(1))]);

        Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToSkills", target));
        Assert.Equal(new PyInt(1_000), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", target));
        Assert.Equal(new PyInt(1_000), await Rig.CallAsync(
            rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(skillTypeId), new PyInt(100)));
        Assert.Equal(1_000, await rig.Store.FreeSkillPointsAsync(character));
        Assert.Equal(new CharacterSkill(skillTypeId, 0, 0), Assert.Single(await rig.Store.ForCharacterAsync(character)));
        Assert.Empty(sink.Sent);
    }

    [PgFact]
    public async Task Free_skill_point_previews_return_empty_and_mutations_fail_when_clone_state_is_missing()
    {
        await using var rig = await Rig.CreateAsync(cloneStateAvailable: false);
        var character = rig.CharacterId;
        await rig.GrantAsync(character, (3300, 1, 250));
        await rig.GrantFreeSkillPointsAsync(character, 1_000);
        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        var target = new PyList([Py.Tuple(new PyInt(3300), new PyInt(2))]);
        var skillsBefore = await rig.Store.ForCharacterAsync(character);

        Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToQueue"));
        Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToSkills", target));
        Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToSkills", new PyList([])));
        Assert.Equal(PyNone.Instance, await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", new PyList([])));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToQueue"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", target));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(3300), new PyInt(100)));
        Assert.Equal(skillsBefore, await rig.Store.ForCharacterAsync(character));
        Assert.Equal(1_000, await rig.Store.FreeSkillPointsAsync(character));
        Assert.Empty(sink.Sent);
    }

    [PgFact]
    public async Task Free_skill_point_previews_return_empty_and_mutations_fail_when_race_has_no_pinned_clone_grade_data()
    {
        foreach (var raceId in new[] { 0, 999 })
        {
            await using var rig = await Rig.CreateAsync(
                isAlphaClone: _ => true,
                useCurrentSdeCatalog: true,
                characterRaceId: raceId);
            var character = rig.CharacterId;
            await rig.GrantAsync(character, (3300, 1, 250));
            await rig.GrantFreeSkillPointsAsync(character, 1_000);
            var (session, sink) = Rig.Session(character);
            rig.Sessions.Enter(character, session);
            var skillsBefore = await rig.Store.ForCharacterAsync(character);

            var target = new PyList([Py.Tuple(new PyInt(3300), new PyInt(2))]);
            Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToQueue"));
            Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToSkills", target));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", target));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(3300), new PyInt(100)));
            Assert.Equal(skillsBefore, await rig.Store.ForCharacterAsync(character));
            Assert.Equal(1_000, await rig.Store.FreeSkillPointsAsync(character));
            Assert.Empty(sink.Sent);
        }
    }

    [PgFact]
    public async Task Omega_free_skill_point_paths_do_not_require_alpha_clone_grade_data()
    {
        await using var rig = await Rig.CreateAsync(
            isAlphaClone: _ => false,
            useCurrentSdeCatalog: true,
            characterRaceId: 999);
        var character = rig.CharacterId;
        const int skillTypeId = 3300;
        Assert.False(rig.CatalogForTest.HasAlphaCloneGrade(999));
        await rig.GrantAsync(character, (skillTypeId, 1, 250));
        await rig.GrantFreeSkillPointsAsync(character, 100);
        var (session, _) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        var target = new PyList([Py.Tuple(new PyInt(skillTypeId), new PyInt(5))]);

        Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToQueue"));
        Assert.Equal(
            new PyDict([new KeyValuePair<PyValue, PyValue>(new PyInt(skillTypeId), new PyInt(100))]),
            await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToSkills", target));
        Assert.Equal(new PyInt(0), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", target));

        await rig.GrantFreeSkillPointsAsync(character, 100);
        Assert.Equal(new PyInt(0), await Rig.CallAsync(
            rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(skillTypeId), new PyInt(100)));
        Assert.Equal(450L, Assert.Single(await rig.Store.ForCharacterAsync(character)).SkillPoints);
        Assert.Equal(0L, await rig.Store.FreeSkillPointsAsync(character));
    }

    [PgFact]
    public async Task Free_skill_point_balance_previews_and_selected_application_are_durable_and_atomic()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        await rig.GrantAsync(characterId, (3301, 1, 250));
        await rig.GrantFreeSkillPointsAsync(characterId, 2_000);
        var (session, _) = Rig.Session(characterId);
        var selected = new PyList([Py.Tuple(new PyInt(3301), new PyInt(2))]);

        Assert.Equal(new PyInt(2_000), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPoints"));
        Assert.Equal(
            new PyDict([new KeyValuePair<PyValue, PyValue>(new PyInt(3301), new PyInt(1_165))]),
            await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToSkills", selected));

        Assert.Equal(new PyInt(835), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", selected));
        Assert.Equal(new PyInt(835), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPoints"));
        Assert.Equal(new PyInt(1_415), await Rig.CallAsync(rig.Handler, session, "GetSkillPoints"));
        var history = ((PyList)await Rig.CallAsync(rig.Handler, session, "GetSkillHistory")).Items.Select(Notes.Fields).ToArray();
        var row = Assert.Single(history);
        Assert.Equal((SkillEvents.FreeSkillPointsUsed, 3301L, 1_165L, 1_415L),
            (Notes.Number(row["eventTypeID"]), Notes.Number(row["skillTypeID"]),
                Notes.Number(row["relativePoints"]), Notes.Number(row["absolutePoints"])));
        Assert.DoesNotContain("level", row.Keys);
        Assert.IsType<PyLong>(row["logDate"]);

        var info = ((PyDict)((PyObject)await Rig.CallAsync(rig.Handler, session, "GetMySkillInfo")).Args)
            .Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value);
        Assert.Equal(new PyInt(835), info["freeSkillPoints"]);
        Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToSkills", selected));

        var insufficient = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(3301), new PyInt(836)));
        Assert.True(insufficient.Error.IsUserError);
        Assert.Equal("CannotApplyFreePointsNotEnoughRemaining", insufficient.Error.UserErrorMessage);
        var notOwned = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(3315), new PyInt(1)));
        Assert.True(notOwned.Error.IsUserError);
        Assert.Equal("CannotApplyFreePointsDoNotHaveSkill", notOwned.Error.UserErrorMessage);
        Assert.Equal(new PyInt(835), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPoints"));
        Assert.Equal(new PyInt(1_415), await Rig.CallAsync(rig.Handler, session, "GetSkillPoints"));
    }

    [PgFact]
    public async Task Free_skill_points_are_capped_before_balance_validation()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        var levelFivePoints = Eve.Skills.SkillPoints.ForTraining(Rig.Catalog.Get(3315)!.Rank, 5);
        await rig.GrantAsync(characterId, (3315, 4, levelFivePoints - 200));
        await rig.GrantFreeSkillPointsAsync(characterId, 500);
        var (session, _) = Rig.Session(characterId);

        Assert.Equal(new PyInt(300), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPoints",
            new PyInt(3315), new PyInt(1_000_000)));
        var updated = Assert.Single(await rig.Store.ForCharacterAsync(characterId));
        Assert.Equal(5, updated.Level);
        Assert.Equal(levelFivePoints, updated.SkillPoints);
    }

    [PgFact]
    public async Task Queue_free_points_use_live_head_progress_and_start_the_next_line_at_commit()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        var session = Rig.Session(character).Session;
        await rig.GrantAsync(character, (3300, 0, 0), (3301, 0, 0));
        Assert.IsType<QueueSaved>(await rig.Training.SaveQueueAsync(character, 34, [new(3300, 1), new(3301, 1)], true, [character]));
        await rig.GrantFreeSkillPointsAsync(character, 250);
        rig.Wait(TimeSpan.FromMinutes(1));
        Assert.Equal(new PyDict([new(new PyInt(3300), new PyInt(220)), new(new PyInt(3301), new PyInt(30))]),
            await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToQueue"));

        rig.Wait(TimeSpan.FromMinutes(1));
        Assert.Equal(new PyInt(0), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToQueue"));
        var view = await rig.Training.ViewAsync(character, 34);
        Assert.Equal(new QueueEntry(3301, 1), Assert.Single(view.State.Entries));
        Assert.Equal(Py.FileTimeFromUnixMs(rig.Now), view.State.ActiveStart);
        Assert.Equal(60, view.Current!.StartPoints);
        Assert.Equal(250, Assert.Single(view.Skills, skill => skill.TypeId == 3300).SkillPoints);
        var history = await rig.Training.HistoryAsync(character);
        Assert.Contains(history, row => row.TypeId == 3300 && row.EventType == SkillEvents.FreeSkillPointsUsed && row.RelativePoints == 190);
    }

    [PgFact]
    public async Task Queue_free_skill_points_follow_saved_order_and_apply_with_the_balance()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        await rig.GrantAsync(characterId, (3300, 1, 250), (3301, 1, 250));
        await rig.GrantFreeSkillPointsAsync(characterId, 1_500);
        var saved = await rig.Training.SaveQueueAsync(
            characterId, 34, [new QueueEntry(3300, 2), new QueueEntry(3301, 2)], activate: false, [characterId]);
        Assert.IsType<QueueSaved>(saved);

        var (session, _) = Rig.Session(characterId);
        Assert.Equal(
            new PyDict([
                new KeyValuePair<PyValue, PyValue>(new PyInt(3300), new PyInt(1_165)),
                new KeyValuePair<PyValue, PyValue>(new PyInt(3301), new PyInt(335)),
            ]),
            await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToQueue"));

        Assert.Equal(new PyInt(0), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToQueue"));
        var history = ((PyList)await Rig.CallAsync(rig.Handler, session, "GetSkillHistory")).Items.Select(Notes.Fields).ToArray();
        Assert.Equal([SkillEvents.FreeSkillPointsUsed, SkillEvents.FreeSkillPointsUsed], history.Select(h => (int)Notes.Number(h["eventTypeID"])));
        Assert.Equal([3301L, 3300], history.Select(h => Notes.Number(h["skillTypeID"])));
        Assert.Equal([585L, 1_415], history.Select(h => Notes.Number(h["absolutePoints"])));
        var remainingQueue = (PyList)await Rig.CallAsync(rig.Handler, session, "GetMySkillQueue");
        Assert.Single(remainingQueue.Items);
        var remainingLine = ((PyDict)((PyObject)remainingQueue.Items[0]).Args).Entries
            .ToDictionary(entry => JsSemantics.StringValue(entry.Key)!, entry => entry.Value);
        Assert.Equal((new PyInt(3301), new PyInt(2)),
            ((PyValue)remainingLine["trainingTypeID"], (PyValue)remainingLine["trainingToLevel"]));
        Assert.Equal(new PyInt(0), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPoints"));
        Assert.Equal(new PyInt(2_000), await Rig.CallAsync(rig.Handler, session, "GetSkillPoints"));
        Assert.Equal(new PyDict([]), await Rig.CallAsync(rig.Handler, session, "GetFreeSkillPointsAppliedToQueue"));
    }

    [PgFact]
    public async Task Knowing_a_skill_and_being_a_skill_are_different_questions()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = rig.CharacterId;
        await rig.GrantAsync(characterId, (3300, 1, 250));
        var (session, _) = Rig.Session(characterId);
        Assert.Equal(PyBool.True, await Rig.CallAsync(rig.Handler, session, "IsSkillInjected", new PyInt(3300)));
        Assert.Equal(PyBool.False, await Rig.CallAsync(rig.Handler, session, "IsSkillInjected", new PyInt(3301)));
        Assert.Equal(PyBool.True, await Rig.CallAsync(rig.Handler, session, "IsSkill", new PyInt(3301)));
        Assert.Equal(PyBool.False, await Rig.CallAsync(rig.Handler, session, "IsSkill", new PyInt(587)));
        Assert.Equal(PyBool.False, await Rig.CallAsync(rig.Handler, session, "IsSkill", new PyStr("x")));
    }

    [Fact]
    public async Task The_door_hands_out_a_moniker_for_the_character_and_falls_back_to_the_account()
    {
        var door = new SkillMgr2Service();
        var (withCharacter, _) = Rig.Session(140_000_073);
        var moniker = (PyObject)await Rig.CallAsync(door, withCharacter, "GetMySkillHandler");
        Assert.Equal("carbon.common.script.net.moniker.Moniker", JsSemantics.StringValue(moniker.Name));
        Assert.Equal(new PyTuple([new PyStr("skillHandler"), PyNone.Instance, new PyInt(140_000_073), PyNone.Instance]), moniker.Args);

        var (accountOnly, _) = Rig.Session(null, userId: 34);
        Assert.Equal(new PyInt(34), ((PyTuple)((PyObject)await Rig.CallAsync(door, accountOnly, "GetMySkillHandler")).Args).Items[2]);
    }

    [PgFact]
    public async Task Binding_answers_a_bound_object_and_the_result_of_the_nested_call()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.GrantAsync(7, (3300, 4, 45_255));
        var (session, _) = Rig.Session(7);
        Assert.Equal(new PyInt(MachoMessage.ProxyNodeId), await Rig.CallAsync(rig.Handler, session, "MachoResolveObject", new PyInt(7), new PyInt(0)));

        var bound = (PyTuple)await Rig.CallAsync(rig.Handler, session, "MachoBindObject", new PyInt(7), new PyTuple([new PyStr("GetSkillPoints"), new PyTuple([]), PyNone.Instance]));
        var oid = (PyTuple)((PySubStream)((PySubStruct)bound.Items[0]).Value).Decoded!;
        Assert.StartsWith($"N={MachoMessage.ProxyNodeId}:", JsSemantics.StringValue(oid.Items[0]));
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(Rig.ClockMs)), oid.Items[1]);
        Assert.Equal(new PyInt(45_255), bound.Items[1]);

        var again = (PyTuple)await Rig.CallAsync(rig.Handler, session, "MachoBindObject", new PyInt(7), PyNone.Instance);
        Assert.Equal(PyNone.Instance, again.Items[1]); // no nested call: just the bound object
        Assert.NotEqual(
            JsSemantics.StringValue(oid.Items[0]),
            JsSemantics.StringValue(((PyTuple)((PySubStream)((PySubStruct)again.Items[0]).Value).Decoded!).Items[0]));
    }

    [PgFact]
    public async Task A_nested_call_to_a_method_the_handler_has_not_is_answered_with_none()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = Rig.Session(7);
        var bound = (PyTuple)await Rig.CallAsync(rig.Handler, session, "MachoBindObject", new PyInt(7), new PyTuple([new PyStr("NoSuchMethod"), new PyTuple([]), PyNone.Instance]));
        Assert.Equal(PyNone.Instance, bound.Items[1]);
    }

    [PgFact]
    public async Task Entering_sends_one_unchanged_skill_of_the_character()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.GrantAsync(7, (3301, 1, 250), (3300, 4, 45_255));
        var (session, sink) = Rig.Session(7);
        await rig.Hook.OnCharacterEnteredAsync(session, 7, CancellationToken.None);

        var packet = Assert.Single(sink.Sent);
        var body = (PyTuple)((PyObject)packet).Args;
        Assert.Equal(new PyInt(12), body.Items[0]);
        var inner = (PyTuple)MarshalCodec.Decode(((PyBuffer)((PyTuple)((PyTuple)body.Items[4]).Items[0]).Items[1]).Value.ToArray());
        var args = (PyTuple)((PyTuple)inner.Items[1]).Items[1];
        Assert.Equal([3300L], ((PyDict)args.Items[0]).Entries.Select(e => ((PyInt)e.Key).Value)); // the first by type, one only
        Assert.Equal(PyNone.Instance, args.Items[1]);
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(Rig.ClockMs)), args.Items[2]);
    }

    [PgFact]
    public async Task A_character_with_no_skills_gets_no_notification()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, sink) = Rig.Session(7);
        await rig.Hook.OnCharacterEnteredAsync(session, 7, CancellationToken.None);
        Assert.Empty(sink.Sent);
    }

    [PgFact]
    public async Task Skills_entry_registers_presence_only_when_entry_commits()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = Rig.Session(7);
        using (session.DeferNotifications())
        {
            await rig.Hook.OnCharacterEnteredAsync(session, 7, CancellationToken.None);
            Assert.Null(rig.Sessions.Of(7));
        }
        Assert.Null(rig.Sessions.Of(7));

        using (var batch = session.DeferNotifications())
        {
            await rig.Hook.OnCharacterEnteredAsync(session, 7, CancellationToken.None);
            Assert.Null(rig.Sessions.Of(7));
            batch.Commit();
        }
        Assert.Same(session, rig.Sessions.Of(7));
    }

    [PgFact]
    public async Task Free_points_notify_only_committed_changed_skills_and_balance_and_a_retry_is_silent()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        await rig.GrantAsync(character, (3301, 1, 250), (3300, 4, 45255));
        await rig.GrantFreeSkillPointsAsync(character, 2_000);
        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        var committed = new List<TrainingUpdate>();
        rig.Training.Settled += async update =>
        {
            if (update.FreeSkillPoints is null) return;
            Assert.Equal(update.FreeSkillPoints.Value, await rig.Store.FreeSkillPointsAsync(character));
            Assert.Equal(update.ChangedSkills!.Single(), (await rig.Store.ForCharacterAsync(character)).Single(s => s.TypeId == 3301));
            committed.Add(update);
        };
        var selected = new PyList([Py.Tuple(new PyInt(3301), new PyInt(2)), Py.Tuple(new PyInt(3301), new PyInt(2))]);
        Assert.Equal(new PyInt(835), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", selected));
        var notes = Notes.Of(sink);
        Assert.Equal(["OnServerSkillsChanged", "OnNewSkillQueueSaved", "OnFreeSkillPointsChanged"], notes.Select(n => n.Name));
        Assert.Equal(["charid", "charid", "charid"], notes.Select(n => n.IdType));
        var changes = Assert.IsType<PyDict>(notes[0].Args[0]);
        Assert.Equal(3301, Notes.Number(Assert.Single(changes.Entries).Key));
        var entry = Assert.IsType<PyObjectEx>(changes.Entries[0].Value);
        Assert.Equal(2, Assert.IsType<PyTuple>(entry.Header).Items.Count);
        Assert.Equal(PyNone.Instance, notes[0].Args[1]);
        Assert.IsType<PyLong>(notes[0].Args[2]);
        Assert.Equal(new PyInt(835), Assert.Single(notes[2].Args));
        Assert.Empty(Assert.Single(committed).Finished);
        Assert.Equal(new PyInt(835), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", selected));
        Assert.Empty(Notes.Of(sink));
        Assert.Single(committed);
        await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(
            () => Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(3301), new PyInt(836)));
        Assert.Empty(Notes.Of(sink));
        // A partial application changes points even though no level finishes.
        Assert.Equal(new PyInt(735), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(3301), new PyInt(100)));
        var partial = Notes.Of(sink);
        Assert.Equal(["OnServerSkillsChanged", "OnNewSkillQueueSaved", "OnFreeSkillPointsChanged"], partial.Select(n => n.Name));
        Assert.Equal(1515, (await rig.Store.ForCharacterAsync(character)).Single(s => s.TypeId == 3301).SkillPoints);
        var history = ((PyList)await Rig.CallAsync(rig.Handler, session, "GetSkillHistory")).Items.Select(Notes.Fields).ToArray();
        Assert.Equal([SkillEvents.FreeSkillPointsUsed, SkillEvents.FreeSkillPointsUsed], history.Select(h => (int)Notes.Number(h["eventTypeID"])));
        Assert.Equal([1_515L, 1_415], history.Select(h => Notes.Number(h["absolutePoints"])));
    }

    [PgFact]
    public async Task Queue_free_points_complete_the_head_and_preserve_the_running_or_paused_state()
    {
        foreach (var running in new[] { false, true })
        {
            await using var rig = await Rig.CreateAsync();
            var character = rig.CharacterId;
            await rig.GrantAsync(character, (3301, 1, 250), (3315, 0, 0));
            await rig.GrantFreeSkillPointsAsync(character, 2_000);
            var (session, sink) = Rig.Session(character);
            rig.Sessions.Enter(character, session);
            await ((IService)rig.Handler).CallAsync(new ServiceCall
            {
                Method = "SaveNewQueue", Session = session,
                Args = [new PyList([Py.Tuple(new PyInt(3301), new PyInt(2)), Py.Tuple(new PyInt(3315), new PyInt(1))])],
                Kwargs = new PyDict([new(new PyStr("activate"), PyValue.Of(running))])
            });
            Notes.Of(sink);
            if (running)
            {
                await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(
                    () => Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPoints", new PyInt(3301), new PyInt(1)));
                Assert.Empty(Notes.Of(sink));
            }

            Assert.Equal(new PyInt(0), await Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToQueue"));
            var notes = Notes.Of(sink);
            Assert.Equal(["OnServerSkillsChanged", "OnNewSkillQueueSaved", "OnFreeSkillPointsChanged"], notes.Select(n => n.Name));
            var changes = Assert.IsType<PyDict>(notes[0].Args[0]);
            Assert.Equal([3301L, 3315], changes.Entries.Select(e => Notes.Number(e.Key)));
            var view = await rig.Training.ViewAsync(character, session.UserId!.Value);
            Assert.Equal(running, view.State.Running);
            Assert.Equal(new QueueEntry(3315, 1), Assert.Single(view.State.Entries));
            Assert.Equal(running ? Py.FileTimeFromUnixMs(rig.Now) : (long?)null, view.State.ActiveStart);
            Assert.Equal([new(3301, 2, 1_415), new(3315, 0, 835)], await rig.Store.ForCharacterAsync(character));
        }
    }

    [PgFact]
    public async Task Injector_notifies_committed_inventory_then_free_balance_and_failed_retries_are_silent()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        const long initialFreePoints = 123;
        const long awardPerLargeInjector = 500_000;
        await rig.GrantFreeSkillPointsAsync(character, initialFreePoints);
        var typeId = rig.CatalogForTest.ItemTypeId("Large Skill Injector")!.Value;
        var itemId = await rig.CreateItemAsync(new Eve.Inventory.NewItem(typeId, character, 60_000_001, 4, 2, false));
        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        Assert.Equal(new PyInt(awardPerLargeInjector), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(itemId), new PyInt(1)));
        var first = Notes.Of(sink);
        Assert.Equal(["OnItemChange", "OnFreeSkillPointsChanged"], first.Select(n => n.Name));
        Assert.Equal(["clientID", "charid"], first.Select(n => n.IdType));
        Assert.IsType<PyPackedRow>(first[0].Args[0]);
        var diff = Assert.IsType<PyDict>(first[0].Args[1]);
        Assert.Equal(new PyInt(9), Assert.Single(diff.Entries).Key);
        Assert.Equal(2, Notes.Number(diff.Entries[0].Value));
        Assert.Equal(new PyInt(initialFreePoints + awardPerLargeInjector), Assert.Single(first[1].Args));
        Assert.Equal(1, (await rig.ItemStore.GetAsync(itemId))!.Quantity);
        Assert.Equal(initialFreePoints + awardPerLargeInjector, await rig.Store.FreeSkillPointsAsync(character));
        Assert.Equal(new PyInt(awardPerLargeInjector), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(itemId), new PyInt(1)));
        var removed = Notes.Of(sink);
        Assert.Equal(["OnItemChange", "OnFreeSkillPointsChanged"], removed.Select(n => n.Name));
        var removal = Assert.IsType<PyDict>(removed[0].Args[1]);
        Assert.Equal(new PyInt(3), Assert.Single(removal.Entries).Key);
        Assert.Equal(60_000_001, Notes.Number(removal.Entries[0].Value));
        Assert.Null(await rig.ItemStore.GetAsync(itemId));
        Assert.Equal(new PyInt(initialFreePoints + awardPerLargeInjector * 2), Assert.Single(removed[1].Args));
        Assert.Equal(initialFreePoints + awardPerLargeInjector * 2, await rig.Store.FreeSkillPointsAsync(character));
        await Assert.ThrowsAsync<MachoWrappedException>(() => Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(itemId), new PyInt(1)));
        Assert.Empty(Notes.Of(sink));
        Assert.Equal(initialFreePoints + awardPerLargeInjector * 2, await rig.Store.FreeSkillPointsAsync(character));
    }

    [PgFact]
    public async Task Purchase_returns_a_tuple_notifies_new_skills_and_refusal_or_retry_changes_nothing()
    {
        await using var rig = await Rig.CreateAsync(useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        var requested = new PyList([new PyInt(3300)]);
        Assert.Empty(Assert.IsType<PyTuple>(await Rig.CallAsync(rig.Handler, session, "PurchaseSkills", new PyList([]))).Items);
        Assert.Empty(Notes.Of(sink));
        await rig.FundWalletAsync(character, 1m);
        var insufficient = await Assert.ThrowsAsync<MachoWrappedException>(() => Rig.CallAsync(rig.Handler, session, "PurchaseSkills", requested));
        Assert.Equal("NotEnoughMoney", insufficient.Error.UserErrorMessage);
        var details = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(insufficient.Error.Payload).Header).Items[1]);
        var values = Assert.IsType<PyDict>(details.Items[1]).Entries.ToDictionary(entry => JsSemantics.StringValue(entry.Key)!, entry => entry.Value);
        var skill = rig.CatalogForTest.Get(3300)!;
        Assert.Equal(Py.Number(1d), values["balance"]);
        Assert.Equal(Py.Number((double)decimal.Round(skill.BasePrice * 1.3m, 2, MidpointRounding.AwayFromZero)), values["amount"]);
        Assert.Empty(Notes.Of(sink));
        Assert.Empty(await rig.Store.ForCharacterAsync(character));
        Assert.Empty(await rig.Wallet.JournalAsync(character));
        // Fund a different wallet state without duplicating its opening row.
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Wallet.AdjustAsync(connection, transaction, character, 10_000_000m, 0, 57, "Test funding", rig.Now, "test-funding");
            await transaction.CommitAsync();
        }
        var walletChanges = new List<Eve.Wallet.WalletBalanceChange>();
        rig.Wallet.BalanceCommitted += walletChanges.Add;
        var result = Assert.IsType<PyTuple>(await Rig.CallAsync(rig.Handler, session, "PurchaseSkills", requested));
        Assert.Equal([new PyInt(3300)], result.Items);
        var notes = Notes.Of(sink);
        Assert.Equal(["OnServerSkillsChanged"], notes.Select(n => n.Name));
        Assert.Equal(["charid"], notes.Select(n => n.IdType));
        Assert.Equal(3300, Notes.Number(Assert.Single(Assert.IsType<PyDict>(notes[0].Args[0]).Entries).Key));
        Assert.Equal(3, Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(Assert.IsType<PyDict>(notes[0].Args[0]).Entries[0].Value).Header).Items.Count);
        Assert.Single(walletChanges);
        Assert.Empty((await rig.Training.ViewAsync(character, session.UserId!.Value)).Queue);
        await Assert.ThrowsAsync<MachoWrappedException>(() => Rig.CallAsync(rig.Handler, session, "PurchaseSkills", requested));
        Assert.Empty(Notes.Of(sink));
        Assert.Single(walletChanges);
        Assert.Single(await rig.Wallet.JournalAsync(character), j => j.OperationKey.Contains("skill-purchase", StringComparison.Ordinal));
    }

    [PgFact]
    public async Task Concurrent_free_point_target_retries_commit_and_announce_once()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        await rig.GrantAsync(character, (3301, 1, 250));
        await rig.GrantFreeSkillPointsAsync(character, 2_000);
        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        var targets = new PyList([Py.Tuple(new PyInt(3301), new PyInt(2))]);
        var results = await Task.WhenAll(
            Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", targets),
            Rig.CallAsync(rig.Handler, session, "ApplyFreeSkillPointsToSkills", targets));
        Assert.All(results, result => Assert.Equal(new PyInt(835), result));
        Assert.Equal(["OnServerSkillsChanged", "OnNewSkillQueueSaved", "OnFreeSkillPointsChanged"], Notes.Of(sink).Select(n => n.Name));
        Assert.Equal(835, await rig.Store.FreeSkillPointsAsync(character));
        Assert.Equal(1415, Assert.Single(await rig.Store.ForCharacterAsync(character)).SkillPoints);
    }

    [PgFact]
    public async Task Concurrent_injector_consumption_commits_once_and_keeps_the_running_queue()
    {
        await using var rig = await Rig.CreateAsync(
            settings: new TrainingSettings { HasOmega = _ => false },
            isAlphaClone: _ => true,
            useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        const int queuedSkillType = 3301;
        const long awardPerLargeInjector = 500_000;
        var queuedSkill = rig.CatalogForTest.Get(queuedSkillType)!;
        var gunnery = rig.CatalogForTest.Get(3300)!;
        var requirement = Assert.Single(queuedSkill.Needs);
        Assert.Equal((3300, 1), (requirement.TypeId, requirement.Level));
        Assert.Equal(5, rig.CatalogForTest.AlphaMaxLevel(1, queuedSkillType));
        await rig.GrantAsync(character,
            (gunnery.TypeId, requirement.Level, SkillPoints.ForTraining(gunnery.Rank, requirement.Level)),
            (queuedSkillType, 1, SkillPoints.ForTraining(queuedSkill.Rank, 1)));
        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        Assert.Equal(PyNone.Instance, await Rig.CallAsync(rig.Handler, session, "SaveNewQueue", new PyList([Py.Tuple(new PyInt(queuedSkillType), new PyInt(2))])));
        Notes.Of(sink);
        var queue = await rig.Training.ViewAsync(character, 34);
        Assert.True(queue.State.Running);
        Assert.NotNull(queue.State.ActiveStart);
        Assert.Equal((queuedSkillType, 2), (Assert.Single(queue.State.Entries).TypeId, queue.State.Entries[0].ToLevel));
        Assert.Single(queue.Queue);
        var item = await rig.CreateItemAsync(new Eve.Inventory.NewItem(
            rig.CatalogForTest.ItemTypeId("Large Skill Injector")!.Value, character, 60_000_001, 4, 1, false));
        async Task<bool> TryInject()
        {
            try
            {
                Assert.Equal(new PyInt(awardPerLargeInjector), await Rig.CallAsync(rig.Handler, session, "InjectSkillpoints", new PyLong(item), new PyInt(1)));
                return true;
            }
            catch (MachoWrappedException) { return false; }
        }
        var outcomes = await Task.WhenAll(TryInject(), TryInject());
        Assert.Single(outcomes, success => success);
        Assert.Equal(["OnItemChange", "OnFreeSkillPointsChanged"], Notes.Of(sink).Select(n => n.Name));
        Assert.Equal(awardPerLargeInjector, await rig.Store.FreeSkillPointsAsync(character));
        Assert.Null(await rig.ItemStore.GetAsync(item));
        var after = await rig.Training.ViewAsync(character, 34);
        Assert.Equal(queue.State.Running, after.State.Running);
        Assert.Equal(queue.State.ActiveStart, after.State.ActiveStart);
        Assert.Equal(queue.State.Entries.Select(e => (e.TypeId, e.ToLevel)), after.State.Entries.Select(e => (e.TypeId, e.ToLevel)));
        AssertQueueProjectionEqual(queue.Queue, after.Queue);
    }

    [PgFact]
    public async Task Concurrent_purchase_retries_commit_once_and_keep_existing_training()
    {
        await using var rig = await Rig.CreateAsync(
            settings: new TrainingSettings { HasOmega = _ => false },
            isAlphaClone: _ => true,
            useCurrentSdeCatalog: true);
        var character = rig.CharacterId;
        const int queuedSkillType = 3301;
        var queuedSkill = rig.CatalogForTest.Get(queuedSkillType)!;
        var gunnery = rig.CatalogForTest.Get(3300)!;
        var requirement = Assert.Single(queuedSkill.Needs);
        Assert.Equal((3300, 1), (requirement.TypeId, requirement.Level));
        Assert.Equal(5, rig.CatalogForTest.AlphaMaxLevel(1, queuedSkillType));
        await rig.GrantAsync(character,
            (gunnery.TypeId, requirement.Level, SkillPoints.ForTraining(gunnery.Rank, requirement.Level)),
            (queuedSkillType, 1, SkillPoints.ForTraining(queuedSkill.Rank, 1)));
        const int purchasedType = 3327; // Spaceship Command remains unowned.
        Assert.True(rig.CatalogForTest.Get(purchasedType) is { Published: true, AvailableForPurchase: true });
        await rig.FundWalletAsync(character, 10_000_000m);
        var (session, sink) = Rig.Session(character);
        rig.Sessions.Enter(character, session);
        Assert.Equal(PyNone.Instance, await Rig.CallAsync(rig.Handler, session, "SaveNewQueue", new PyList([Py.Tuple(new PyInt(queuedSkillType), new PyInt(2))])));
        Notes.Of(sink);
        var queue = await rig.Training.ViewAsync(character, 34);
        Assert.True(queue.State.Running);
        Assert.NotNull(queue.State.ActiveStart);
        Assert.Equal((queuedSkillType, 2), (Assert.Single(queue.State.Entries).TypeId, queue.State.Entries[0].ToLevel));
        Assert.Single(queue.Queue);
        var changes = new List<Eve.Wallet.WalletBalanceChange>();
        rig.Wallet.BalanceCommitted += changes.Add;
        async Task<bool> TryPurchase()
        {
            try
            {
                var result = Assert.IsType<PyTuple>(await Rig.CallAsync(rig.Handler, session, "PurchaseSkills", new PyList([new PyInt(purchasedType)])));
                Assert.Equal([new PyInt(purchasedType)], result.Items);
                return true;
            }
            catch (MachoWrappedException) { return false; }
        }
        var outcomes = await Task.WhenAll(TryPurchase(), TryPurchase());
        Assert.Single(outcomes, success => success);
        Assert.Equal(["OnServerSkillsChanged"], Notes.Of(sink).Select(n => n.Name));
        Assert.Single(changes);
        Assert.Single(await rig.Wallet.JournalAsync(character));
        var after = await rig.Training.ViewAsync(character, 34);
        Assert.Equal(queue.State.Running, after.State.Running);
        Assert.Equal(queue.State.ActiveStart, after.State.ActiveStart);
        Assert.Equal(queue.State.Entries.Select(e => (e.TypeId, e.ToLevel)), after.State.Entries.Select(e => (e.TypeId, e.ToLevel)));
        AssertQueueProjectionEqual(queue.Queue, after.Queue);
        Assert.Equal(SkillPoints.ForTraining(queuedSkill.Rank, 1), (await rig.Store.ForCharacterAsync(character)).Single(s => s.TypeId == queuedSkillType).SkillPoints);
    }

    private static void AssertQueueProjectionEqual(IReadOnlyList<ProjectedEntry> expected, IReadOnlyList<ProjectedEntry> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var index = 0; index < expected.Count; index++)
        {
            Assert.Equal(expected[index].Position, actual[index].Position);
            Assert.Equal(expected[index].TypeId, actual[index].TypeId);
            Assert.Equal(expected[index].ToLevel, actual[index].ToLevel);
            Assert.Equal(expected[index].StartPoints, actual[index].StartPoints);
            Assert.Equal(expected[index].DestinationPoints, actual[index].DestinationPoints);
            Assert.Equal(expected[index].Start, actual[index].Start);
            Assert.Equal(expected[index].End, actual[index].End);
            Assert.Equal(expected[index].PointsPerMinute, actual[index].PointsPerMinute);
            Assert.Equal(expected[index].RateChanges ?? [], actual[index].RateChanges ?? []);
        }
    }
}
