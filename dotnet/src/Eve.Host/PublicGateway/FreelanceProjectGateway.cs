using Eve.Corporations;
using Eve.Inventory;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Ships;
using static Eve.Host.PublicGateway.CorporationProjectWire;
using static Eve.Host.PublicGateway.FreelanceProjectWire;
using static Eve.Host.PublicGateway.SkillPlanWire;

namespace Eve.Host.PublicGateway;

internal sealed partial class CorporationProjectGateway
{
    private static byte[] FreelanceError(string method, ProjectError error)
    {
        var field = (method, error.Message) switch
        {
            ("Create", "at capacity of active goals") => 3,
            ("Create", "invalid broadcast location") => 4,
            ("Create", "CANNOT_MANAGE_GOALS") => 5,
            ("Create", "broadcast capacity") => 6,
            ("Create", "outdated contribution method") => 7,
            ("Create", "outdated project cost") => 8,
            ("Create", "invalid delivery location" or "delivery location offline") => 9,
            ("Create", "cannot manage ACL") => 10,
            ("Close" or "Kick", "CANNOT_MANAGE_GOALS") => 3,
            ("Close" or "Kick", "GOAL_NOT_ACTIVE") => 4,
            ("Kick", "invalid participation") => 5,
            ("Commit" or "Resign", "GOAL_NOT_ACTIVE") => 3,
            ("Commit" or "Resign", "invalid participation") => 4,
            ("Commit", "participant capacity") => 5,
            ("Commit", "commit capacity") => 6,
            ("Commit", "invalid age") => 7,
            ("Commit", "restricted") => 8,
            ("Deliver", "invalid delivery location") => 3,
            ("Deliver", "delivery location offline") => 4,
            ("Deliver", "not docked") => 5,
            ("Deliver", "not owned") => 6,
            ("Deliver", "invalid item location") => 7,
            ("Deliver", "missing item") => 8,
            ("Deliver", "invalid item type") => 9,
            ("Deliver", "invalid delivery quantity") => 10,
            ("Deliver", "not committed") => 11,
            ("Deliver", "project does not allow item delivery") => 12,
            ("Deliver", "GOAL_NOT_FOUND") => 13,
            _ => 0,
        };
        if (field == 0) return method is "Create" or "Commit" or "Resign" or "Close" or "Kick" or "Deliver"
            ? Write(w => w.Bool(2, true)) : [];
        return Write(w => w.Message(field, Write(detail =>
        {
            if (method == "Create" && field is 3 or 6)
                detail.Uint(1, (ulong)(field == 3 ? CorporationStore.ProjectCapacity : FreelanceTerms.MaxListings));
            if (method == "Commit" && error.Restriction is { } terms) detail.Message(1, Age(terms));
        })));
    }

    private async Task<byte[]> FreelanceAsync(string method, ReadOnlyMemory<byte> data, long actor,
        Func<Guid> id, Func<Guid> request, CancellationToken ct)
    {
        static byte[] Success(byte[]? payload = null) => Write(w => w.Message(1, payload ?? []));
        switch (method)
        {
            case "GetCreationLimits":
                return Write(w =>
                {
                    w.Uint(1, CorporationStore.ProjectCapacity);
                    w.Uint(2, FreelanceTerms.MaxListings);
                    w.Uint(3, FreelanceTerms.MaxAgeDays);
                    w.Uint(4, FreelanceTerms.MaxSystems);
                    w.Uint(5, FreelanceTerms.MaxParticipants);
                    w.Double(6, 2);
                    w.Message(7, Write(t => t.Uint(1, FreelanceTerms.MaxDurationSeconds)));
                });
            case "GetCreationPrices":
                return Success(Write(w =>
                {
                    w.Message(1, Money(FreelanceTerms.DailyFee));
                    w.Message(2, Money(FreelanceTerms.DailyBroadcast));
                }));
            case "GetCommitLimits":
                var limit = await store.CommitLimitAsync(actor, ct);
                return Write(w =>
                {
                    w.Uint(1, (ulong)limit);
                    w.Uint(2, FreelanceTerms.MaxParticipants);
                });
            case "Create":
                var created = await store.CreateProjectAsync(actor, request(), Parse(data), scheduler, ct);
                return Success(Write(w => w.Message(1, EncodeIdentifier(created.Id))));
            case "Close":
                await store.EditProjectAsync(actor, id(), ProjectEdit.Close, 0, 0, ct, freelance: true);
                return Success();
            case "Commit":
            case "Resign":
            case "Kick":
                var state = method == "Commit" ? Participation.Committed : method == "Kick" ? Participation.Kicked : Participation.Resigned;
                await store.ChangeParticipationAsync(actor, id(), state, method == "Kick" ? VarintOf(Field(data, 2), 1) : actor, ct);
                return Success();
            case "RedeemReward":
                await store.RedeemProjectsAsync(actor, id(), ct, request(), freelance: true);
                return [];
            case "GetStatus":
                var units = await store.DeliveryStatusAsync(actor, id(), ct);
                return Write(w => w.Message(2, Write(result => result.Uint(1, (ulong)units))));
            case "Deliver":
                var receipt = request();
                var projectId = id();
                var destination = Field(data, 2);
                var station = VarintOf(Message(destination, 1) ?? Field(destination, 2), 1);
                var quantity = VarintOf(data, 4);
                var source = Field(data, 5);
                var sourceId = VarintOf(Field(source, 1), 1);
                var sourceFlag = VarintOf(Field(source, 2), 1);
                var delivery = await store.DeliverFreelanceAsync(items, actor, receipt, projectId, station, VarintOf(Field(data, 3), 1),
                    quantity, sourceId, sourceFlag,
                    async (draft, item) => await types.GetAsync(item, ct) is { } info &&
                        new ProjectContribution(2, quantity, Type: item, Group: info.GroupId).Count(draft) > 0, ct);
                notices.Publish(Delivery + "ContributionSucceededNotice", Write(w =>
                {
                    w.Message(1, EncodeIdentifier(receipt));
                    w.Uint(2, (ulong)quantity);
                }), actor);
                if (delivery.ReplayProgress is { } progress)
                    PublishFreelanceProgress(notices, projectId, actor, progress.Personal, progress.Total, progress.Contributors,
                        progress.State == ProjectState.Completed, [actor]);
                if (delivery.Item is { } after && sessions?.Of(actor) is { } session &&
                    await types.GetAsync(after.TypeId, ct) is { } type)
                    ShipNotifications.SendItemChange(session,
                        new ItemChanged(after, sourceId, (int)sourceFlag, delivery.PreviousQuantity, actor),
                        item => new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag,
                            item.QuantityForClient(), type.GroupId, type.CategoryId));
                return Success(Write(w => w.Message(1, EncodeIdentifier(receipt))));
            case "Get":
            case "GetForManager":
                var manager = method == "GetForManager";
                var detailsId = id();
                var row = (await ReadWatchedFreelanceAsync(actor, manager ? FreelanceList.ManagerDetails : FreelanceList.Details,
                    ct, [detailsId])).SingleOrDefault() ?? throw new ProjectError(404, "project not found");
                return Write(w =>
                {
                    w.Message(1, FreelanceProjectWire.Attributes(row));
                    if (manager) w.Message(2, Admin(row.Project));
                    var start = manager ? 3 : 2;
                    w.Uint(start, (ulong)row.Mine.State);
                    w.Uint(start + 1, (ulong)row.Mine.Progress);
                    w.Uint(start + 2, (ulong)row.Mine.Unclaimed);
                });
            case "GetParticipationDetails":
                return Page((await store.ParticipantsAsync(actor, id(), ct)).Select(p => Write(w =>
                {
                    w.Message(1, EncodeTypeId(p.Character));
                    w.Uint(2, (ulong)p.State);
                    w.Uint(3, (ulong)p.Progress);
                })), Message(data, 2));
            case "GetAllBroadcasted":
                var systems = Messages(data, 1).Select(s => VarintOf(s, 1)).Distinct().ToArray();
                var broadcasts = await ReadWatchedFreelanceAsync(actor, FreelanceList.Broadcast, ct, systems: systems);
                var bySystem = broadcasts.SelectMany(r => r.Project.Draft.Freelance!.Systems.Select(s => (System: s, r.Project.Id)))
                    .ToLookup(pair => pair.System, pair => pair.Id);
                return Write(w =>
                {
                    foreach (var system in systems)
                        w.Message(1, Write(b =>
                        {
                            b.Message(1, EncodeTypeId(system));
                            foreach (var project in bySystem[system]) b.Message(2, EncodeIdentifier(project));
                        }));
                });
            case "GetStats":
                var ids = Messages(data, 1).Select(IdentifierOf).Distinct().ToArray();
                var stats = await ReadWatchedFreelanceAsync(actor, FreelanceList.Details, ct, ids);
                return Write(w =>
                {
                    foreach (var r in stats)
                        w.Message(1, Write(s =>
                        {
                            s.Message(1, EncodeIdentifier(r.Project.Id));
                            s.Uint(2, (ulong)r.Project.Progress);
                            Counts(s, r, 3);
                        }));
                    foreach (var missing in ids.Except(stats.Select(r => r.Project.Id))) w.Message(2, EncodeIdentifier(missing));
                });
        }
        var list = method switch
        {
            "GetAllActive" => FreelanceList.Managed,
            "GetAllActiveForCorporation" => FreelanceList.Corporation,
            "GetAllInactive" => FreelanceList.Inactive,
            "GetAllCommitted" => FreelanceList.Committed,
            "GetAllUnredeemed" => FreelanceList.Unredeemed,
            _ => throw new ProjectError(404, "unknown project request"),
        };
        var rows = await ReadWatchedFreelanceAsync(actor, list, ct, corporation: VarintOf(Field(data, 1), 1));
        if (list == FreelanceList.Inactive)
        {
            var start = Milliseconds(Field(data, 1));
            var end = checked(start + Milliseconds(Field(data, 2)));
            return Page(rows.Where(r => r.Project.FinishedMs >= start && r.Project.FinishedMs < end)
                .Select(r => EncodeIdentifier(r.Project.Id)), Message(data, 3));
        }
        return Page(rows.Select(r => EncodeIdentifier(r.Project.Id)), list == FreelanceList.Unredeemed ? Message(data, 1) : null);
    }

    private async Task<IReadOnlyList<FreelanceView>> ReadWatchedFreelanceAsync(long actor, FreelanceList list,
        CancellationToken ct, Guid[]? ids = null, long[]? systems = null, long corporation = 0)
    {
        var rows = await store.FreelanceAsync(actor, list, ct, ids, systems, corporation);
        if (!notices.WatchFreelance(actor, rows))
            return rows;

        // The first read establishes visibility. Subscribe before taking the snapshot returned to the client.
        var current = await store.FreelanceAsync(actor, list, ct, ids, systems, corporation);
        var active = current.Where(row => row.Project.State == ProjectState.Active).Select(row => row.Project.Id).ToHashSet();
        foreach (var row in rows)
            if (row.Project.State == ProjectState.Active && !active.Contains(row.Project.Id))
                notices.UnwatchFreelance(actor, row.Project.Id);
        // A row can be returned only if it was visible when the subscriptions were added.
        var previouslyVisible = rows.Select(row => row.Project.Id).ToHashSet();
        return [.. current.Where(row => previouslyVisible.Contains(row.Project.Id))];
    }

    private static void PublishFreelanceProgress(NoticeHub hub, Guid project, long actor, long personal, long total,
        long contributors, bool completed, IEnumerable<long> audience)
    {
        var id = EncodeIdentifier(project);
        hub.Publish(Api + "ParticipantContributedNotice", Write(w =>
        {
            w.Message(1, id);
            w.Message(2, EncodeTypeId(actor));
            w.Uint(3, (ulong)personal);
        }), actor);
        var progress = Write(w =>
        {
            w.Message(1, id);
            w.Uint(2, (ulong)total);
            w.Uint(3, (ulong)contributors);
        });
        var targets = audience.Distinct().ToArray();
        foreach (var target in targets)
            hub.Publish(Api + "ProgressedNotice", progress, target);
        if (completed)
        {
            var finished = Write(w => w.Message(1, id));
            foreach (var target in targets)
                hub.Publish(Api + "CompletedNotice", finished, target);
        }
    }

    internal static void PublishFreelance(NoticeHub hub, ProjectChange change, IReadOnlyList<long> managers, IReadOnlyList<long> viewers)
    {
        var project = change.Project;
        void Send(string name, IEnumerable<long> targets, Action<ProtoWriter>? extra = null)
        {
            var bytes = Write(w =>
            {
                w.Message(1, EncodeIdentifier(project.Id));
                extra?.Invoke(w);
            });
            foreach (var target in targets.Distinct()) hub.Publish(Api + name + "Notice", bytes, target);
        }
        var audience = managers.Concat(viewers).Append(change.Actor).Where(id => id > 0);
        if (change.Redeemed > 0)
            Send("ParticipantRewardRedeemed", [change.Actor], w => w.Message(2, EncodeTypeId(change.Actor)));
        else if (change.Participation != 0)
        {
            if (change.Participation == (int)Participation.Committed)
                Send("ParticipantAdded", audience, w =>
                {
                    w.Uint(2, (ulong)change.Committed);
                    w.Uint(3, (ulong)change.Participants);
                });
            else
            {
                Send("ParticipantRemoved", audience, w => w.Uint(2, (ulong)change.Committed));
                if (change.Participation == (int)Participation.Kicked)
                    Send("ParticipantKicked", [change.Actor], w => w.Message(2, EncodeTypeId(change.Actor)));
            }
        }
        else if (change.Delta > 0)
        {
            PublishFreelanceProgress(hub, project.Id, change.Actor, change.Personal, project.Progress, change.Contributors,
                project.State == ProjectState.Completed, audience);
        }
        else if (project.State == ProjectState.Active)
            Send("Created", managers, w =>
            {
                w.Message(2, FreelanceProjectWire.Attributes(new(project, new(0, Participation.None, 0, 0), 0, 0, 0)));
                w.Message(3, Admin(project));
            });
        else Send(project.State == ProjectState.Expired ? "Expired" : "Closed", audience);
        if (project.State != ProjectState.Active)
            hub.EndFreelance(project.Id);
    }
}
