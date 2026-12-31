using Eve.Corporations;
using Eve.Events;
using Eve.Scheduler;
using Eve.Wallet;
using static Eve.Host.PublicGateway.CorporationProjectWire;
using static Eve.Host.PublicGateway.SkillPlanWire;

namespace Eve.Host.PublicGateway;

internal sealed partial class CorporationProjectGateway(CorporationStore store, DurableScheduler scheduler, NoticeHub notices,
    Eve.Inventory.PgItemStore items, Eve.Inventory.ItemTypeCatalog types, Eve.Services.CharacterSessions? sessions)
{
    private const string Goal = "eve_public.goal.api.";
    private const string Corporation = "eve_public.corporationgoal.api.";

    public void Register(Dictionary<string, GatewayHandler> handlers, EventBus events)
    {
        store.RegisterProjectExpiry(scheduler);
        events.Subscribe("corporation.project.notices", [ProjectChange.Topic], NotifyAsync);
        Add(FreelanceProjectWire.Api, "Create", "Close", "Commit", "Resign", "Kick", "RedeemReward", "Get", "GetForManager",
            "GetAllBroadcasted", "GetAllActiveForCorporation", "GetAllActive", "GetAllInactive", "GetAllCommitted", "GetAllUnredeemed",
            "GetCommitLimits", "GetCreationLimits", "GetCreationPrices", "GetStats", "GetParticipationDetails");
        Add(FreelanceProjectWire.Definitions, "GetAllLatest", "GetAllLatestWithinMajor");
        Add(FreelanceProjectWire.Delivery, "Deliver", "GetStatus");
        Add(Goal, "Create", "Get", "GetAll", "Close", "Delete", "SetCurrentProgress", "GetCapacity");
        Add(Corporation, "GetActive", "GetInactive", "GetAll", "GetMineWithRewards", "GetMyContributorSummaries",
            "GetContributorSummariesForGoal", "GetMyContributorSummaryForGoal", "RedeemMyRewards", "RedeemAllMyRewards");

        void Add(string prefix, params string[] methods)
        {
            foreach (var method in methods)
            {
                var response = prefix + method + "Response";
                handlers.Add(prefix + method + "Request", async (request, ct) =>
                {
                    if (request.CharacterId is not { } actor) return new(400, "no active character", response, []);
                    try
                    {
                        if (prefix == FreelanceProjectWire.Definitions)
                        {
                            var within = method == "GetAllLatestWithinMajor";
                            if (within && VarintOf(request.Payload, 1) != 1) return new(404, "unknown version", response, []);
                            if (Field(request.Payload, within ? 2 : 1).Span.SequenceEqual(FreelanceProjectWire.Version))
                                return new(304, "", response, []);
                            return new(200, "", response, FreelanceProjectWire.Catalog());
                        }
                        return new(200, "", response, await HandleAsync(prefix, method, request, actor, ct));
                    }
                    catch (ProjectError error)
                    {
                        return new(error.Status, error.Message, response, prefix is FreelanceProjectWire.Api or FreelanceProjectWire.Delivery
                            ? FreelanceError(method, error) : []);
                    }
                    catch (Exception error) when (error is FormatException or OverflowException or ArgumentOutOfRangeException)
                    {
                        return new(400, "invalid project request", response, []);
                    }
                    catch (Exception error) when (error is WalletNotFoundException or MoneyLimitException)
                    {
                        return new(400, method == "Create" ? ProjectError.Reserve : error.Message, response, []);
                    }
                });
            }
        }
    }

    private async Task<byte[]> HandleAsync(string prefix, string method, GatewayRequest request, long actor, CancellationToken ct)
    {
        ReadOnlyMemory<byte> data = request.Payload;
        Guid Id() => IdentifierOf(Field(data, 1)) is var id && id != Guid.Empty ? id : throw new ProjectError(400, "invalid goal id");
        Guid RequestId() => request.CorrelationUuid.Length == 16 ? new Guid(request.CorrelationUuid, bigEndian: true) :
            throw new ProjectError(400, "invalid correlation uuid");
        if (prefix is FreelanceProjectWire.Api or FreelanceProjectWire.Delivery)
            return await FreelanceAsync(method, data, actor, Id, RequestId, ct);
        switch (method)
        {
            case "Create":
                var created = await store.CreateProjectAsync(actor, RequestId(), Draft(data), scheduler, ct);
                return Write(w => w.Message(1, EncodeIdentifier(created.Id)));
            case "Get":
                var project = await store.ProjectAsync(actor, Id(), ct);
                return Write(w => w.Message(1, Attributes(project)));
            case "Close":
            case "Delete":
            case "SetCurrentProgress":
                var edit = method == "Close" ? ProjectEdit.Close : method == "Delete" ? ProjectEdit.Delete : ProjectEdit.SetProgress;
                await store.EditProjectAsync(actor, Id(), edit, VarintOf(data, 2), VarintOf(data, 3), ct);
                return [];
            case "RedeemMyRewards":
            case "RedeemAllMyRewards":
                await store.RedeemProjectsAsync(actor, method == "RedeemMyRewards" ? Id() : null, ct, RequestId());
                return [];
            case "GetMyContributorSummaryForGoal":
                var own = (await store.ProjectContributorsAsync(actor, Id(), true, ct)).SingleOrDefault();
                if (own is null) throw new ProjectError(404, "no contribution");
                return Write(w => w.Message(1, Summary(own)));
            case "GetContributorSummariesForGoal":
                return Page((await store.ProjectContributorsAsync(actor, Id(), false, ct)).Select(Summary), Message(data, 2));
            case "GetMyContributorSummaries":
                var period = Message(data, 2);
                return Page((await store.ProjectContributorsAsync(actor, null, true, ct)).Where(c => InPeriod(period, c.AtMs)).Select(Summary), Message(data, 1));
        }

        var projects = await store.ListProjectsAsync(actor, method == "GetMineWithRewards", ct,
            method switch { "GetActive" or "GetCapacity" => true, "GetInactive" => false, _ => null });
        var now = scheduler.Now;
        bool Active(CorporationProject p) => p.State == ProjectState.Active && !(p.Draft.DueMs <= now);
        if (method == "GetCapacity")
            return Write(w =>
            {
                w.Uint(1, (ulong)projects.Count(Active));
                w.Uint(2, CorporationStore.ProjectCapacity);
            });
        if (prefix == Goal)
            return Write(w =>
            {
                var state = VarintOf(data, 2);
                foreach (var p in projects.Where(p => state == 0 || (long)p.State == state))
                    w.Message(3, Write(row =>
                    {
                        row.Message(1, EncodeIdentifier(p.Id));
                        row.Message(2, Attributes(p));
                    }));
            });
        var ended = Message(data, 1);
        var selected = method switch
        {
            "GetActive" => projects.Where(Active),
            "GetInactive" => projects.Where(p => p.FinishedMs is { } at && InPeriod(ended, at)),
            _ => projects,
        };
        return Page(selected.Select(p => EncodeIdentifier(p.Id)), method == "GetAll" ? null : Message(data, method == "GetInactive" ? 2 : 1));
    }

    private async Task NotifyAsync(EventContext context, CancellationToken ct)
    {
        var change = context.Event.Payload<ProjectChange>()!;
        if (change.Project.Draft.Freelance is not null)
        {
            var (managers, viewers) = change.Redeemed > 0 ? (Array.Empty<long>(), Array.Empty<long>())
                : await store.FreelanceNoticeAudienceAsync(context.Connection, context.Transaction, change.Project,
                    notices.ConnectedCharacters(), notices.FreelanceReaders(change.Project.Id), ct);
            context.AfterCommit(_ =>
            {
                PublishFreelance(notices, change, managers, viewers);
                return Task.CompletedTask;
            });
            return;
        }
        var members = change.Redeemed > 0 ? [] : await store.ActiveMemberCharacterIdsAsync(
            context.Connection, context.Transaction, change.Project.CorporationId, ct);
        context.AfterCommit(_ =>
        {
            Publish(notices, change, members, context.Event.OccurredMs);
            return Task.CompletedTask;
        });
    }

    internal static void Publish(NoticeHub hub, ProjectChange change, IReadOnlyList<long> members, long at)
    {
        var project = change.Project;
        var id = EncodeIdentifier(project.Id);
        byte[] WithId(Action<ProtoWriter>? extra = null) => Write(w =>
        {
            w.Message(1, id);
            extra?.Invoke(w);
        });
        void Broadcast(string name, byte[] payload)
        {
            foreach (var member in members) hub.Publish(name, payload, member);
        }
        if (change.Redeemed > 0)
        {
            hub.Publish(Corporation + "RedeemedNotice", WithId(w => w.Uint(2, (ulong)change.Redeemed)), change.Actor);
            return;
        }
        if (change.Delta > 0)
        {
            hub.Publish("eve_public.goal.contribution.api.ContributedNotice", Write(w =>
            {
                w.Message(1, Time(at));
                w.Message(2, ProtoWriter.Identifier(change.Actor));
                w.Message(3, id);
                w.Uint(4, (ulong)(project.Progress - change.Delta));
                w.Uint(5, (ulong)project.Progress);
            }), change.Actor);
            Broadcast(Goal + "ProgressedNotice", WithId(w => w.Uint(2, (ulong)project.Progress)));
            if (project.State == ProjectState.Completed) Broadcast(Goal + "CompletedNotice", WithId());
            return;
        }
        switch (project.State)
        {
            case ProjectState.Active: Broadcast(Goal + "CreatedNotice", WithId(w => w.Message(2, Attributes(project)))); break;
            case ProjectState.Closed: Broadcast(Goal + "ClosedNotice", WithId(w => w.Message(2, ProtoWriter.Identifier(change.Actor)))); break;
            case ProjectState.Expired: Broadcast(Corporation + "ExpiredNotice", WithId()); break;
            case ProjectState.Deleted: Broadcast(Goal + "DeletedNotice", WithId()); break;
        }
    }
}
