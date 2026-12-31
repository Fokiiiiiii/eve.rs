using Eve.Corporations;
using Eve.Host.PublicGateway;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using static Eve.Host.PublicGateway.CorporationProjectWire;
using static Eve.Host.PublicGateway.SkillPlanWire;

namespace Eve.Host.Tests;

public sealed class CorporationProjectGatewayTests
{
    [Fact]
    public void A_payment_without_enough_money_is_told_in_words()
    {
        var error = Assert.IsType<MachoError>(HostRpcErrors.Map(new Eve.Wallet.InsufficientFundsException(98_000_001, 5m)));
        Assert.Equal("CustomNotify", error.UserErrorMessage);
    }

    [Fact]
    public void Inventory_lock_uses_the_clients_localized_item_error()
    {
        var error = Assert.IsType<MachoError>(HostRpcErrors.Map(new ItemLockedException(34)));
        Assert.Equal("ItemLocked", error.UserErrorMessage);
        var payload = Assert.IsType<PyObjectEx>(error.Payload);
        var header = Assert.IsType<PyTuple>(payload.Header);
        var arguments = Assert.IsType<PyTuple>(header.Items[1]);
        var parameters = Assert.IsType<PyDict>(arguments.Items[1]);
        var (key, value) = Assert.Single(parameters.Entries);
        Assert.Equal(new PyStr("item"), key);
        var name = Assert.IsType<PyTuple>(value);
        Assert.Equal<PyValue>([new PyInt(4), new PyInt(34)], name.Items);
    }

    [Fact]
    public void Freelance_notices_keep_the_projects_identity_and_private_audiences()
    {
        var hub = new NoticeHub();
        var manager = hub.Subscribe(1);
        manager.Character = 7;
        var participant = hub.Subscribe(2);
        participant.Character = 8;
        var browser = hub.Subscribe(3);
        browser.Character = 9;
        var unrelated = hub.Subscribe(4);
        unrelated.Character = 10;
        var terms = new FreelanceTerms([], [], 10, null, null, 0, 0, []);
        var draft = new ProjectDraft("NPC contract", "", 10, 1, [], 200000m, 10000, null, Freelance: terms);
        var project = new CorporationProject(Guid.NewGuid(), 4, 7, 1000, draft, 5, ProjectState.Active, null, 1000);

        CorporationProjectGateway.PublishFreelance(hub, new(project with { Progress = 0 }, 7), [7], []);
        Assert.Equal(["Created"], Read(manager));
        Assert.Empty(Read(browser));
        Assert.Empty(Read(participant));

        var otherProject = project with { Id = Guid.NewGuid() };
        var mine = new FreelanceParticipant(9, Participation.None, 0, 0);
        hub.WatchFreelance(10, [new(otherProject, mine, 0, 0, 0)]);
        hub.WatchFreelance(9, [new(project, mine, 0, 0, 0)]);
        Assert.Equal([9L], hub.FreelanceReaders(project.Id));
        var viewers = hub.FreelanceReaders(project.Id).Append(8L).ToArray();

        CorporationProjectGateway.PublishFreelance(hub, new(project, 8, Participation: (int)Participation.Committed,
            Committed: 1, Participants: 1), [7], viewers);
        CorporationProjectGateway.PublishFreelance(hub, new(project, 8, 5, Personal: 5, Contributors: 1), [7], viewers);
        CorporationProjectGateway.PublishFreelance(hub, new(project, 8, Redeemed: 5), [], []);
        CorporationProjectGateway.PublishFreelance(hub, new(project, 8, Participation: (int)Participation.Kicked), [7], viewers);
        CorporationProjectGateway.PublishFreelance(hub, new(project with { State = ProjectState.Closed }, 7), [7], viewers);
        CorporationProjectGateway.PublishFreelance(hub, new(project with { State = ProjectState.Expired }, 0), [7], viewers);
        CorporationProjectGateway.PublishFreelance(hub,
            new(project with { State = ProjectState.Completed, Progress = 10 }, 8, 5, Personal: 10, Contributors: 1), [7], viewers);
        Assert.Empty(Read(unrelated));
        Assert.Empty(hub.FreelanceReaders(project.Id));
        Assert.Equal([10L], hub.FreelanceReaders(otherProject.Id));

        foreach (var observer in new[] { manager, browser })
            Assert.Equal(["ParticipantAdded", "Progressed", "ParticipantRemoved", "Closed", "Expired", "Progressed", "Completed"], Read(observer));
        Assert.Equal(["ParticipantAdded", "ParticipantContributed", "Progressed", "ParticipantRewardRedeemed", "ParticipantRemoved",
            "ParticipantKicked", "Closed", "Expired", "ParticipantContributed", "Progressed", "Completed"], Read(participant));

        var restricted = project with { Draft = draft with { Freelance = terms with { AccessList = 42 } } };
        CorporationProjectGateway.PublishFreelance(hub, new(restricted with { State = ProjectState.Closed }, 7), [7], [8]);
        Assert.Equal(["Closed"], Read(manager));
        Assert.Equal(["Closed"], Read(participant));
        Assert.Empty(Read(browser));

        hub.Unsubscribe(browser);
        Assert.Empty(hub.FreelanceReaders(project.Id));

        string[] Read(NoticeSubscriber subscriber)
        {
            var names = new List<string>();
            while (subscriber.Frames.Reader.TryRead(out var frame))
            {
                var notice = Field(frame.AsMemory(5), 5);
                var identifier = Field(Field(notice, 2), 1);
                Assert.Equal(project.Id, IdentifierOf(identifier));
                Assert.Equal(project.Id.ToByteArray(bigEndian: true), Field(identifier, 1).ToArray());
                var type = StringOf(notice, 1);
                var prefix = GatewayEnvelope.TypeUrlPrefix + FreelanceProjectWire.Api;
                Assert.StartsWith(prefix, type);
                Assert.EndsWith("Notice", type);
                names.Add(type[prefix.Length..^"Notice".Length]);
            }
            return [.. names];
        }
    }

    [PgFact]
    public async Task Npc_projects_require_broadcast_for_discovery_and_close_removes_them_from_active_reads()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var issuer = await rig.CreateCharacterAsync();
        var viewer = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(issuer);
        var corporation = (await rig.Characters.GetAsync(issuer))!.CorporationId;
        await rig.AddCorporationOfficeAsync(corporation);
        await rig.FundAsync(corporation, 10_000_000m);
        var wallet = new Eve.Wallet.WalletTransactions(rig.Source, rig.WalletSchema);
        const int system = 30000142;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await using var roles = new Npgsql.NpgsqlCommand(
                $"UPDATE {rig.CorporationsSchema}.members SET roles=$1 WHERE character_id=$2", connection);
            roles.Parameters.AddWithValue(CorporationRoles.Director);
            roles.Parameters.AddWithValue(issuer);
            await roles.ExecuteNonQueryAsync();
        }

        var config = Write(w =>
        {
            w.Message(1, Write(id => id.String(1, "KillNPC")));
            w.Message(2, FreelanceProjectWire.Version);
        });
        async Task<byte[]> Request(string method, long character, byte[] data)
        {
            var type = $"{FreelanceProjectWire.Api}{method}Request";
            var answer = await rig.Gateway.Handlers[type](new GatewayRequest(
                Guid.NewGuid().ToByteArray(bigEndian: true), type, data, character), default);
            Assert.Equal(200u, answer.StatusCode);
            Assert.Equal($"{FreelanceProjectWire.Api}{method}Response", answer.ResponseTypeName);
            return answer.Payload;
        }
        async Task<Guid> Create(bool broadcast, string name = "NPC contract")
        {
            var fee = broadcast ? FreelanceTerms.DailyBroadcast : 0;
            var response = await Request("Create", issuer, Write(w =>
            {
                w.String(1, name);
                w.Uint(3, 2);
                w.Message(5, Time(rig.NowUnixMs + 3_600_000));
                w.Message(6, config);
                w.Message(8, Write(r => r.Uint(2, 10)));
                if (broadcast) w.Message(9, Write(b => b.Message(1, ProtoWriter.Identifier(system))));
                w.Message(10, Write(r => r.Message(1, Money(1_000_000m))));
                w.Message(11, Write(c =>
                {
                    c.Message(1, Money(FreelanceTerms.DailyFee));
                    c.Message(2, Money(fee));
                    c.Message(3, Money(2_000_000m));
                    c.Message(4, Money(2_000_000m + FreelanceTerms.DailyFee + fee));
                }));
                w.Bool(13, true);
            }));
            return IdentifierOf(Field(Field(response, 1), 1));
        }
        static byte[] Project(Guid id) => Write(w => w.Message(1, EncodeIdentifier(id)));
        async Task<Guid[]> Broadcast(long character)
        {
            const int otherSystem = 30000143;
            var response = await Request("GetAllBroadcasted", character, Write(w =>
            {
                w.Message(1, ProtoWriter.Identifier(system));
                w.Message(1, ProtoWriter.Identifier(otherSystem));
            }));
            var bySystem = Messages(response, 1).ToDictionary(group => VarintOf(Field(group, 1), 1),
                group => Messages(group, 2).Select(IdentifierOf).ToArray());
            Assert.Equal(2, bySystem.Count);
            Assert.Empty(bySystem[otherSystem]);
            return bySystem[system];
        }
        async Task<Guid[]> Managed() => [.. Messages(await Request("GetAllActive", issuer, []), 1).Select(IdentifierOf)];

        var unlisted = await Create(false);
        Assert.Empty(await Broadcast(viewer));
        var listed = await Create(true);
        Assert.Equal(listed, Assert.Single(await Broadcast(viewer)));
        Assert.Equal(listed, Assert.Single(await Broadcast(issuer)));
        Assert.Contains(unlisted, await Managed());
        Assert.Contains(listed, await Managed());

        var notices = rig.Gateway.Notices;
        var reader = notices.Subscribe(3);
        reader.Character = viewer;
        var details = Field(await Request("Get", viewer, Project(listed)), 1);
        Assert.Equal(viewer, Assert.Single(notices.FreelanceReaders(listed)));
        Assert.Equal((long)ProjectState.Active, VarintOf(details, 3));
        Assert.Equal(2, VarintOf(details, 11));
        Assert.Equal(system, VarintOf(Field(Field(details, 18), 1), 1));
        Assert.Equal(Money(1_000_000m), Field(Field(details, 19), 1).ToArray());
        Assert.Equal(config, Field(details, 20).ToArray());

        var balance = await wallet.AccountBalanceAsync(new(corporation));
        await Request("Close", issuer, Project(listed));
        await rig.Events.PumpAsync();
        await CharacterDisconnectHostTests.WaitUntilAsync(() => notices.FreelanceReaders(listed).Length == 0); // the background pump may hold the event
        Assert.Equal(balance + 2_000_000m, await wallet.AccountBalanceAsync(new(corporation)));
        Assert.Equal(unlisted, Assert.Single(await Managed()));
        var corporationList = await Request("GetAllActiveForCorporation", viewer,
            Write(w => w.Message(1, ProtoWriter.Identifier(corporation))));
        Assert.Equal(unlisted, IdentifierOf(Assert.Single(Messages(corporationList, 1))));
        Assert.Empty(await Broadcast(viewer));
        var closed = await Request("GetForManager", issuer, Project(listed));
        Assert.Equal((long)ProjectState.Closed, VarintOf(Field(closed, 1), 3));
        Assert.Equal(1, VarintOf(Field(closed, 2), 1));

        var completing = await Create(false, "Finishing contract");
        var worker = await rig.CreateCharacterAsync();
        await Request("Commit", worker, Project(completing));
        await using (var acl = rig.Source.CreateCommand(
            $"UPDATE {rig.CorporationsSchema}.projects SET freelance=jsonb_set(freelance, '{{AccessList}}', '42') WHERE id=$1"))
        {
            acl.Parameters.AddWithValue(completing);
            Assert.Equal(1, await acl.ExecuteNonQueryAsync());
        }
        var store = new CorporationStore(rig.Source, rig.Characters, new Eve.Wallet.PgWalletStore(rig.Source, rig.WalletSchema),
            wallet, new Eve.Skills.PgSkillStore(rig.Source, rig.SkillsSchema), () => rig.NowUnixMs, rig.CorporationsSchema, events: rig.Events);
        var completed = false;
        store.ProjectAccessAsync = async (_, _, _, _, _, ct) =>
        {
            if (completed) return true;
            completed = true;
            await using var connection = await rig.Source.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await store.ContributeAsync(connection, transaction, worker, rig.NowUnixMs,
                draft => draft.Name == "Finishing contract" ? 2 : 0, null, ct);
            await transaction.CommitAsync(ct);
            await rig.Events.PumpAsync(ct);
            return true;
        };
        await using var readScheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.NowUnixMs);
        var readHandlers = new Dictionary<string, GatewayHandler>();
        new CorporationProjectGateway(store, readScheduler, notices, new PgItemStore(rig.Source, rig.InventorySchema),
            new ItemTypeCatalog(new Eve.Sde.SdeReader(rig.Source)), rig.Sessions)
            .Register(readHandlers, new Eve.Events.EventBus(rig.Source, readScheduler, schema: rig.EventsSchema));
        var detailType = FreelanceProjectWire.Api + "GetRequest";
        var answer = await readHandlers[detailType](new GatewayRequest(Guid.NewGuid().ToByteArray(bigEndian: true),
            detailType, Project(completing), viewer), default);
        Assert.True(completed);
        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal((long)ProjectState.Completed, VarintOf(Field(answer.Payload, 1), 3));
        await CharacterDisconnectHostTests.WaitUntilAsync(() => notices.FreelanceReaders(completing).Length == 0);
    }

    [PgFact]
    public async Task Only_the_projects_division_add_credits_the_corporation_delivery_goal()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var actor = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(actor);
        var corporation = (await rig.Characters.GetAsync(actor))!.CorporationId;
        await rig.AddCorporationOfficeAsync(corporation);
        var offices = new CorporationOfficeStore(rig.Source, rig.CorporationsSchema);
        var office = Assert.Single(await offices.ForCorporationAsync(corporation)).OfficeId;
        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        long ordinary;
        long contribution;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var roles = new Npgsql.NpgsqlCommand(
                $"UPDATE {rig.CorporationsSchema}.members SET roles=$1 WHERE character_id=$2", connection, transaction);
            roles.Parameters.AddWithValue(CorporationRoles.Director);
            roles.Parameters.AddWithValue(actor);
            await roles.ExecuteNonQueryAsync();
            var ship = await inventory.CreateAsync(connection, transaction, new(11019, actor, rig.Station, ItemFlags.Hangar, Singleton: true));
            await rig.Characters.SetShipAsync(connection, transaction, actor, ship);
            ordinary = await inventory.CreateAsync(connection, transaction, new(34, actor, rig.Station, ItemFlags.Hangar, 4));
            contribution = await inventory.CreateAsync(connection, transaction, new(34, actor, rig.Station, ItemFlags.Hangar, 4));
            await transaction.CommitAsync();
        }

        Task<GatewayAnswer> Request(string method, byte[] data)
        {
            var type = $"eve_public.goal.api.{method}Request";
            return rig.Gateway.Handlers[type](new GatewayRequest(Guid.NewGuid().ToByteArray(bigEndian: true), type, data, actor), default);
        }

        var created = await Request("Create", Write(w =>
        {
            w.String(1, "Materials project");
            w.Uint(3, 10);
            w.Message(4, Write(config => config.Message(2, Write(delivery => delivery.Message(1, Write(filter =>
            {
                filter.Message(1, ProtoWriter.Identifier(34));
                filter.Message(3, ProtoWriter.Identifier(office));
            }))))));
            w.Uint(6, 1);
        }));
        Assert.Equal(200u, created.StatusCode);
        async Task<long> Progress()
        {
            var reply = await Request("Get", created.Payload);
            Assert.Equal(200u, reply.StatusCode);
            return VarintOf(Field(Field(reply.Payload, 1), 5), 2);
        }

        var session = new ClientSession { CharacterId = actor };
        session.Set("corpid", new PyLong(corporation));
        session.Set("stationid", new PyLong(rig.Station));
        var broker = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("invbroker"));
        var binding = await broker.CallAsync(new ServiceCall { Method = "GetInventoryFromId", Args = [new PyLong(office)], Session = session });
        var oid = Assert.IsType<string>(Eve.Macho.BoundObjects.ExtractName(binding));
        ValueTask<PyValue> Add(long item, int flag) => broker.CallAsync(new ServiceCall
        {
            Method = "Add", Args = [new PyLong(item), new PyLong(rig.Station)], Session = session, BoundObjectId = oid,
            Kwargs = Py.Dict(("qty", new PyInt(4)), ("flag", new PyInt(flag))),
        });

        Assert.NotSame(PyNone.Instance, await Add(ordinary, ItemFlags.CorpSAG1));
        Assert.Equal(0, await Progress());
        Assert.NotSame(PyNone.Instance, await Add(contribution, ItemFlags.Deliveries));
        Assert.Equal(4, await Progress());
        var deposited = (await inventory.GetAsync(contribution))!;
        Assert.Equal((corporation, rig.Station, ItemFlags.Deliveries, 4L),
            (deposited.OwnerId, deposited.LocationId, deposited.Flag, deposited.Quantity));
        await Assert.ThrowsAsync<MachoWrappedException>(async () => await Add(contribution, ItemFlags.Deliveries));
        Assert.Equal(4, await Progress());
    }

    [Fact]
    public void Project_filters_currency_paging_and_private_progress_follow_the_client_contract()
    {
        var config = Write(w => w.Message(25, Write(m =>
        {
            m.Message(1, Write(s => s.Bool(1, true)));
            m.Message(2, Write(s => s.Message(2, Write(set => set.Message(3, Write(ore => ore.Message(2, ProtoWriter.Identifier(462))))))));
        })));
        var request = Write(w =>
        {
            w.String(1, "Mining quota");
            w.Uint(3, 30);
            w.Message(4, config);
            w.Uint(12, 8);
            w.Message(8, Write(pool =>
            {
                pool.Uint(1, 1);
                pool.Message(2, Write(isk => isk.Message(1, Write(amount =>
                {
                    amount.Uint(1, 20);
                    amount.Uint(2, 500000000);
                }))));
            }));
        });
        var draft = Draft(request);
        Assert.Equal(10.25m, draft.UnitIsk);
        Assert.Equal(8, draft.MemberLimit);
        Assert.Equal(12, new ProjectContribution(25, 12, Group: 462).Count(draft));
        Assert.Equal(0, new ProjectContribution(25, 12, Group: 461).Count(draft));
        Assert.Equal(0, new ProjectContribution(3, 1).Count(draft));
        Assert.Throws<ProjectError>(() => ProjectContribution.Validate(Write(w => w.Message(9, []))));

        var any = Write(w => w.Bool(1, true));
        foreach (var method in new[] { 9, 10, 32, 33 })
        {
            var filters = Write(m =>
            {
                m.Message(1, any);
                m.Message(2, any);
                m.Message(3, any);
            });
            var repair = Write(w => w.Message(method, method < 32 ? Write(m => m.Message(4, filters)) : filters));
            Assert.Equal(method, ProjectContribution.Validate(repair));
            var repairDraft = draft with { Configuration = repair };
            var armor = method is 9 or 32;
            Assert.Equal(5, new ProjectContribution(armor ? 32 : 33, 5).Count(repairDraft));
            Assert.Equal(0, new ProjectContribution(armor ? 33 : 32, 5).Count(repairDraft));
        }
        var delivery = Write(w => w.Message(2, Write(m => m.Message(1, Write(item =>
        {
            item.Message(1, ProtoWriter.Identifier(34));
            item.Message(3, ProtoWriter.Identifier(123));
        })))));
        var order = draft with { Configuration = delivery };
        Assert.Equal(2, ProjectContribution.Validate(delivery));
        Assert.Equal(3, new ProjectContribution(2, 3, Type: 34, Facility: 123).Count(order));
        Assert.Equal(0, new ProjectContribution(2, 3, Type: 34, Facility: 124).Count(order));
        var production = Write(w => w.Message(14, Write(m => m.Message(3, Write(job =>
        {
            job.Message(2, Write(owner => owner.Bool(2, true)));
            job.Message(3, any);
            job.Message(4, Write(item => item.Message(2, ProtoWriter.Identifier(34))));
        })))));
        var jobDraft = draft with { Configuration = production };
        Assert.Equal(14, ProjectContribution.Validate(production));
        Assert.Equal(0, new ProjectContribution(14, 8, Type: 34).Count(jobDraft));
        Assert.Equal(8, new ProjectContribution(14, 8, Type: 34, Corporate: true).Count(jobDraft));
        var insurance = Write(w => w.Message(30, Write(m =>
        {
            m.Message(1, any);
            m.Message(2, any);
            m.Message(3, any);
            m.Message(4, Write(conflict => conflict.Bool(2, true)));
        })));
        var policy = draft with { Configuration = insurance, Multiplier = 0.5, ContributionLimit = 4 };
        var loss = new ProjectContribution(30, 15, Character: 7);
        Assert.Equal(7, loss.Count(policy));
        Assert.Equal(4, policy.Credit(0, 0, loss.Count(policy)));
        Assert.Equal(0, (loss with { Character = 0 }).Count(policy));
        Assert.Equal(0, (loss with { Capsule = true }).Count(policy));

        var id = Guid.NewGuid();
        var project = new CorporationProject(id, 4, 7, 1500, draft, 30, ProjectState.Completed, 2500, 1000);
        var attributes = Attributes(project);
        Assert.Equal(config, Field(attributes, 7).ToArray());
        Assert.Equal(500000000, VarintOf(Field(Field(Field(attributes, 13), 7), 1), 2));
        Assert.Equal(id, IdentifierOf(Field(Field(attributes, 13), 1)));
        var summary = Summary(new(id, 7, 8, 3, true, 2500));
        Assert.Equal(5, VarintOf(Field(Field(summary, 4), 1), 1));
        Assert.Equal(3, VarintOf(Field(Field(summary, 4), 1), 2));
        var nextSummary = Summary(new(id, 8, 2, 0, true, 2501));
        var page = Page([summary, nextSummary], Write(w => w.Uint(1, 1)));
        Assert.Equal(summary, Assert.Single(Messages(page, 1)).ToArray());
        var token = StringOf(Field(page, 2), 1);
        Assert.Equal("1", token);
        var nextPage = Page([summary, nextSummary], Write(w =>
        {
            w.Uint(1, 1);
            w.String(2, token);
        }));
        Assert.Equal(nextSummary, Assert.Single(Messages(nextPage, 1)).ToArray());
        Assert.Null(Message(nextPage, 2));

        var hub = new NoticeHub();
        var pilot = hub.Subscribe(1);
        pilot.Character = 7;
        var peer = hub.Subscribe(2);
        peer.Character = 8;
        var outsider = hub.Subscribe(3);
        outsider.Character = 9;
        CorporationProjectGateway.Publish(hub, new(project, 7, 2), [7, 8], 2500);
        var contribution = Next(pilot, "goal.contribution.api.ContributedNotice");
        Assert.Equal(id, IdentifierOf(Field(contribution, 3)));
        Assert.Equal(28, VarintOf(contribution, 4));
        Assert.Equal(30, VarintOf(contribution, 5));
        foreach (var member in new[] { pilot, peer })
        {
            Assert.Equal(30, VarintOf(Next(member, "goal.api.ProgressedNotice"), 2));
            Next(member, "goal.api.CompletedNotice");
        }
        CorporationProjectGateway.Publish(hub, new(project, 7, Redeemed: 5), [7, 8], 2600);
        Assert.Equal(5, VarintOf(Next(pilot, "corporationgoal.api.RedeemedNotice"), 2));
        Assert.False(peer.Frames.Reader.TryRead(out _));
        Assert.False(outsider.Frames.Reader.TryRead(out _));

        var catalog = Messages(FreelanceProjectWire.Catalog(), 2);
        Assert.Equal(new[] { "CaptureFWComplex", "DamageShip", "DefendFWComplex", "DeliverItem", "KillNPC", "ManufactureItem", "MineOre", "ShipInsurance" },
            catalog.Select(entry => StringOf(Field(entry, 1), 1)).Order(StringComparer.Ordinal));
        ProjectDraft Contract(string name, byte[]? parameter = null)
        {
            var configuration = Write(m =>
            {
                m.Message(1, Write(id => id.String(1, name)));
                m.Message(2, FreelanceProjectWire.Version);
                if (parameter is not null) m.Message(3, parameter);
            });
            return FreelanceProjectWire.Parse(Write(w =>
            {
                w.String(1, "Project test");
                w.Uint(3, 30);
                w.Message(5, Time(10000000));
                w.Message(6, configuration);
                w.Message(8, Write(p => p.Uint(2, 5)));
                w.Message(10, Write(r => r.Message(1, Money(1))));
                w.Message(11, Write(c =>
                {
                    c.Message(1, Money(75000));
                    c.Message(3, Money(30));
                    c.Message(4, Money(75030));
                }));
                w.Bool(13, true);
            }));
        }
        static byte[] Selector(string kind, string value) => Write(m => m.Message(1, Write(v =>
        {
            v.String(1, kind);
            v.String(2, value);
        })));
        Assert.Equal(1, new ProjectContribution(3, 1).Count(Contract("KillNPC")));
        Assert.Equal(1, new ProjectContribution(7, 1).Count(Contract("CaptureFWComplex")));
        Assert.Equal(1, new ProjectContribution(8, 1).Count(Contract("DefendFWComplex")));
        Assert.Equal(5, new ProjectContribution(26, 5).Count(Contract("DamageShip")));
        Assert.Equal(5, new ProjectContribution(30, 5).Count(Contract("ShipInsurance")));
        var build = Contract("ManufactureItem", Write(p =>
        {
            p.String(1, "item_type");
            p.Message(2, Selector("item_type", "34"));
        }));
        Assert.Equal(7, new ProjectContribution(14, 7, Type: 34).Count(build));
        Assert.Equal(0, new ProjectContribution(14, 7, Type: 34, Corporate: true).Count(build));
        var shipment = Contract("DeliverItem", Write(p =>
        {
            p.String(1, "corporation_item_delivery");
            p.Message(5, Write(d =>
            {
                d.Message(1, Selector("item_type", "34"));
                d.Message(2, Selector("station", "60000001"));
            }));
        }));
        Assert.Equal(60000001, Assert.Single(shipment.Freelance!.Offices));
        Assert.Equal(3, new ProjectContribution(2, 3, Type: 34).Count(shipment));
        var byGroup = Contract("DeliverItem", Write(p =>
        {
            p.String(1, "corporation_item_delivery");
            p.Message(5, Write(d =>
            {
                d.Message(1, Selector("item_group", "18"));
                d.Message(2, Selector("station", "60000001"));
            }));
        }));
        Assert.Equal(3, new ProjectContribution(2, 3, Group: 18).Count(byGroup));
        Assert.Equal(0, new ProjectContribution(2, 3, Group: 19).Count(byGroup));
        Assert.Throws<ProjectError>(() => Contract("Unknown"));
        var freelance = Write(w =>
        {
            w.Message(1, Write(m => m.String(1, "MineOre")));
            w.Message(2, FreelanceProjectWire.Version);
            w.Message(3, Write(p =>
            {
                p.String(1, "ore");
                p.Message(2, Write(m => m.Message(1, Write(v =>
                {
                    v.String(1, "ore_group");
                    v.String(2, "462");
                }))));
            }));
        });
        var listing = FreelanceProjectWire.Parse(Write(w =>
        {
            w.String(1, "Mining contract");
            w.Uint(3, 30);
            w.Message(5, Time(10000000));
            w.Message(6, freelance);
            w.Message(8, Write(p => p.Uint(2, 5)));
            w.Message(10, Write(r => r.Message(1, Money(10.25m))));
            w.Message(11, Write(c =>
            {
                c.Message(1, Money(75000));
                c.Message(3, Money(307.5m));
                c.Message(4, Money(75307.5m));
            }));
            w.Bool(13, true);
        }));
        Assert.Equal(10.25m, listing.UnitIsk);
        Assert.Equal(3, new ProjectContribution(25, 3, Group: 462).Count(listing));
        Assert.Equal(0, new ProjectContribution(25, 3, Group: 461).Count(listing));
        var contract = project with { Draft = listing with { Freelance = listing.Freelance! with { AccessList = 42 } } };
        var details = FreelanceProjectWire.Attributes(new(contract, new(7, Participation.Committed, 12, 5), 1, 2, 2));
        Assert.Equal(freelance, Field(details, 20).ToArray());
        Assert.Equal(30, VarintOf(details, 12));
        Assert.Equal(5, VarintOf(Field(details, 17), 2));
        CorporationProjectGateway.PublishFreelance(hub, new(contract, 7, 2, Personal: 12, Contributors: 2), [8], [7]);
        Assert.Equal(12, VarintOf(Next(pilot, "freelance.project.api.ParticipantContributedNotice"), 3));
        foreach (var member in new[] { pilot, peer })
        {
            Assert.Equal(30, VarintOf(Next(member, "freelance.project.api.ProgressedNotice"), 2));
            Next(member, "freelance.project.api.CompletedNotice");
        }
        Assert.False(outsider.Frames.Reader.TryRead(out _));

        static ReadOnlyMemory<byte> Next(NoticeSubscriber subscriber, string name)
        {
            Assert.True(subscriber.Frames.Reader.TryRead(out var bytes));
            var any = Field(bytes.AsMemory(5), 5);
            Assert.Equal(GatewayEnvelope.TypeUrlPrefix + "eve_public." + name, StringOf(any, 1));
            return Field(any, 2);
        }
    }
}
