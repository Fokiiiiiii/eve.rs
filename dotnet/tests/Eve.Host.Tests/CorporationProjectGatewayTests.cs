using Eve.Corporations;
using Eve.Host.PublicGateway;
using static Eve.Host.PublicGateway.CorporationProjectWire;
using static Eve.Host.PublicGateway.SkillPlanWire;

namespace Eve.Host.Tests;

public sealed class CorporationProjectGatewayTests
{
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

        static ReadOnlyMemory<byte> Next(NoticeSubscriber subscriber, string name)
        {
            Assert.True(subscriber.Frames.Reader.TryRead(out var bytes));
            var any = Field(bytes.AsMemory(5), 5);
            Assert.Equal(GatewayEnvelope.TypeUrlPrefix + "eve_public." + name, StringOf(any, 1));
            return Field(any, 2);
        }
    }
}
