using Eve.Corporations;
using Eve.Host.PublicGateway;
using static Eve.Host.PublicGateway.CorporationProjectWire;
using static Eve.Host.PublicGateway.SkillPlanWire;

namespace Eve.Host.Tests;

public sealed class CorporationProjectGatewayTests
{
    [Fact]
    public void Public_freelance_notices_update_cached_lists_and_personal_notices_stay_private()
    {
        var hub = new NoticeHub();
        var manager = hub.Subscribe(1);
        manager.Character = 7;
        var participant = hub.Subscribe(2);
        participant.Character = 8;
        var browser = hub.Subscribe(3);
        browser.Character = 9;
        var terms = new FreelanceTerms([], [], 10, null, null, 0, 0, []);
        var draft = new ProjectDraft("NPC contract", "", 10, 1, [], 200000m, 10000, null, Freelance: terms);
        var project = new CorporationProject(Guid.NewGuid(), 4, 7, 1000, draft, 5, ProjectState.Active, null, 1000);

        CorporationProjectGateway.PublishFreelance(hub, new(project, 8, Participation: (int)Participation.Committed,
            Committed: 1, Participants: 1), [7], [8]);
        CorporationProjectGateway.PublishFreelance(hub, new(project, 8, 5, Personal: 5, Contributors: 1), [7], [8]);
        CorporationProjectGateway.PublishFreelance(hub, new(project, 8, Redeemed: 5), [], []);
        CorporationProjectGateway.PublishFreelance(hub, new(project, 8, Participation: (int)Participation.Kicked), [7], []);
        CorporationProjectGateway.PublishFreelance(hub, new(project with { State = ProjectState.Closed }, 7), [7], []);
        CorporationProjectGateway.PublishFreelance(hub, new(project with { State = ProjectState.Expired }, 0), [7], []);
        CorporationProjectGateway.PublishFreelance(hub,
            new(project with { State = ProjectState.Completed, Progress = 10 }, 8, 5, Personal: 10, Contributors: 1), [7], [8]);

        foreach (var observer in new[] { manager, browser })
            Assert.Equal(["ParticipantAdded", "Progressed", "ParticipantRemoved", "Closed", "Expired", "Progressed", "Completed"], Read(observer));
        Assert.Equal(["ParticipantAdded", "ParticipantContributed", "Progressed", "ParticipantRewardRedeemed", "ParticipantRemoved",
            "ParticipantKicked", "Closed", "Expired", "ParticipantContributed", "Progressed", "Completed"], Read(participant));

        var restricted = project with { Draft = draft with { Freelance = terms with { AccessList = 42 } } };
        CorporationProjectGateway.PublishFreelance(hub, new(restricted with { State = ProjectState.Closed }, 7), [7], [8]);
        Assert.Equal(["Closed"], Read(manager));
        Assert.Equal(["Closed"], Read(participant));
        Assert.Empty(Read(browser));

        string[] Read(NoticeSubscriber subscriber)
        {
            var names = new List<string>();
            while (subscriber.Frames.Reader.TryRead(out var frame))
            {
                var notice = Field(frame.AsMemory(5), 5);
                Assert.Equal(project.Id, IdentifierOf(Field(Field(notice, 2), 1)));
                var type = StringOf(notice, 1);
                var prefix = GatewayEnvelope.TypeUrlPrefix + FreelanceProjectWire.Api;
                Assert.StartsWith(prefix, type);
                Assert.EndsWith("Notice", type);
                names.Add(type[prefix.Length..^"Notice".Length]);
            }
            return [.. names];
        }
    }

    [Fact]
    public void Project_filters_currency_paging_and_private_progress_follow_the_client_contract()
    {
        var config = Write(w => w.Message(25, Write(m =>
        {
            m.Message(1, Write(s => s.Bool(1, true)));
            m.Message(2, Write(s => s.Message(2, Write(set => set.Message(3, Write(ore => ore.Message(2, EncodeTypeId(462))))))));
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
            item.Message(1, EncodeTypeId(34));
            item.Message(3, EncodeTypeId(123));
        })))));
        var order = draft with { Configuration = delivery };
        Assert.Equal(2, ProjectContribution.Validate(delivery));
        Assert.Equal(3, new ProjectContribution(2, 3, Type: 34, Facility: 123).Count(order));
        Assert.Equal(0, new ProjectContribution(2, 3, Type: 34, Facility: 124).Count(order));
        var production = Write(w => w.Message(14, Write(m => m.Message(3, Write(job =>
        {
            job.Message(2, Write(owner => owner.Bool(2, true)));
            job.Message(3, any);
            job.Message(4, Write(item => item.Message(2, EncodeTypeId(34))));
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
        var page = Page([summary, summary], Write(w => w.Uint(1, 1)));
        Assert.Single(Messages(page, 1));
        Assert.Equal("1", StringOf(Field(page, 2), 1));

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
