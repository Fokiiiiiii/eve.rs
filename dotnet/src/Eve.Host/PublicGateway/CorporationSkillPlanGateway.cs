using Eve.Characters;
using Eve.Corporations;
using Eve.Skills;

namespace Eve.Host.PublicGateway;

internal static class CorporationSkillPlanGateway
{
    private const string Plan = "eve_public.corporation.skill.plan.";
    private const string Milestone = Plan + "milestone.";

    public static IReadOnlyDictionary<string, GatewayHandler> Handlers(PgSkillPlanStore store, SkillCatalog catalog,
        PgCharacterStore characters, CorporationStore corporations, NoticeHub notices)
    {
        var handlers = new Dictionary<string, GatewayHandler>(StringComparer.Ordinal);
        Add(Plan, "GetAll", async (_, corporation, _, _, ct) =>
        {
            var response = new ProtoWriter();
            foreach (var summary in await store.SummariesAsync(corporation, ct))
            {
                var entry = WithId(summary.PlanId);
                entry.Message(2, SkillPlanWire.EncodeCorporationPlan(summary, summary: true));
                response.Message(1, entry.ToArray());
            }
            return response.ToArray();
        });
        Add(Plan, "Get", async (payload, corporation, _, _, ct) =>
        {
            var id = Id(payload);
            // The controller for a public link lazily calls Get to load the requirements.
            var plan = await store.GetAsync(corporation, id, ct) ?? await store.GetSharedAsync(id, ct)
                ?? throw new SkillPlanException(SkillPlanError.NotFound, "Skill plan not found");
            return PlanResponse(plan);
        });
        Add(Plan, "GetShared", async (payload, _, _, _, ct) => PlanResponse(await store.GetSharedAsync(Id(payload), ct)));

        Add(Plan, "Create", async (payload, corporation, writer, _, ct) =>
        {
            var data = SkillPlanWire.Message(payload, 1) ?? ReadOnlyMemory<byte>.Empty;
            var name = SkillPlanWire.StringOf(data, 1);
            var description = SkillPlanWire.StringOf(data, 2);
            var requirements = Requirements(data, 3);
            var category = Id(data, 4);
            var id = await writer.CreateAsync(corporation, name, description, requirements, ct, category);
            var notice = WithId(id);
            notice.Message(2, SkillPlanWire.EncodeCorporationPlan(new(id, name.Trim(), description.Trim(), requirements, category)));
            await PublishAsync(Plan + "CreatedNotice", corporation, notice);
            return WithId(id).ToArray();
        }, write: true);
        Add(Plan, "Delete", async (payload, corporation, writer, actor, ct) =>
        {
            var id = Id(payload);
            await writer.DeleteAsync(corporation, id, ct);
            // The requester removes the plan when the response arrives. A notice can make that pop fail.
            await PublishAsync(Plan + "DeletedNotice", corporation, WithId(id), actor);
            return [];
        }, write: true);
        Add(Plan, "SetName", async (payload, corporation, writer, _, ct) =>
        {
            var id = Id(payload);
            var name = SkillPlanWire.StringOf(payload, 2);
            await writer.UpdateAsync(corporation, id, name: name, cancellationToken: ct);
            var notice = WithId(id);
            notice.String(2, name.Trim());
            await PublishAsync(Plan + "NameUpdatedNotice", corporation, notice);
            return [];
        }, write: true);
        Add(Plan, "SetDescription", async (payload, corporation, writer, _, ct) =>
        {
            var id = Id(payload);
            var description = SkillPlanWire.StringOf(payload, 2);
            await writer.UpdateAsync(corporation, id, description: description, cancellationToken: ct);
            var notice = WithId(id);
            notice.String(2, description.Trim());
            await PublishAsync(Plan + "DescriptionUpdatedNotice", corporation, notice);
            return [];
        }, write: true);
        Add(Plan, "SetSkillRequirements", async (payload, corporation, writer, _, ct) =>
        {
            var id = Id(payload);
            var requirements = Requirements(payload, 2);
            await writer.UpdateAsync(corporation, id, requirements: requirements, cancellationToken: ct);
            var notice = WithId(id);
            foreach (var requirement in requirements)
                notice.Message(2, SkillPlanWire.EncodeRequirement(requirement.SkillTypeId, requirement.Level));
            await PublishAsync(Plan + "SkillRequirementsUpdatedNotice", corporation, notice);
            return [];
        }, write: true);
        Add(Plan, "SetCategory", async (payload, corporation, writer, _, ct) =>
        {
            var id = Id(payload);
            var category = Id(payload, 2);
            await writer.UpdateAsync(corporation, id, cancellationToken: ct, categoryId: category);
            var notice = WithId(id);
            notice.Message(2, SkillPlanWire.EncodeIdentifier(category));
            await PublishAsync(Plan + "CategoryUpdatedNotice", corporation, notice);
            return [];
        }, write: true);

        Add(Milestone, "GetAll", async (payload, corporation, _, _, ct) =>
        {
            var id = Id(payload);
            var response = new ProtoWriter();
            foreach (var milestone in await store.MilestonesAsync(corporation, id, ct))
                response.Message(1, SkillPlanWire.EncodeMilestoneEntry(milestone));
            return response.ToArray();
        });
        Add(Milestone, "Create", async (payload, corporation, writer, _, ct) =>
        {
            var data = SkillPlanWire.Message(payload, 1) ?? ReadOnlyMemory<byte>.Empty;
            var (plan, trainTo, skill, description) = SkillPlanWire.DecodeMilestone(data);
            var level = Math.Clamp(skill?.Level ?? 0, 0, 5);
            var id = await writer.CreateMilestoneAsync(corporation, plan, description, trainTo, skill?.SkillTypeId, level, ct);
            var notice = WithId(id);
            notice.Message(2, SkillPlanWire.EncodeMilestone(new(id, plan, description.Trim(), trainTo, skill?.SkillTypeId, level)));
            notice.Message(3, SkillPlanWire.EncodeIdentifier(plan));
            await PublishAsync(Milestone + "CreatedNotice", corporation, notice);
            return WithId(id).ToArray();
        }, write: true);
        Add(Milestone, "Delete", async (payload, corporation, writer, _, ct) =>
        {
            var id = Id(payload);
            await writer.DeleteMilestoneAsync(corporation, id, ct);
            await PublishAsync(Milestone + "DeletedNotice", corporation, WithId(id));
            return [];
        }, write: true);
        Add(Milestone, "SetDescription", async (payload, corporation, writer, _, ct) =>
        {
            var id = Id(payload);
            var description = SkillPlanWire.StringOf(payload, 2);
            await writer.SetMilestoneDescriptionAsync(corporation, id, description, ct);
            var notice = WithId(id);
            notice.String(2, description.Trim());
            await PublishAsync(Milestone + "DescriptionSetNotice", corporation, notice);
            return [];
        }, write: true);
        return handlers;

        List<SkillPlanRequirement> Requirements(ReadOnlyMemory<byte> payload, int field) =>
            SkillPlanCanonical.Canonicalize(SkillPlanWire.Messages(payload, field).Select(SkillPlanWire.DecodeRequirement), catalog).ToList();

        async Task PublishAsync(string type, long corporation, ProtoWriter payload, long? requester = null)
        {
            var bytes = payload.ToArray();
            var connected = notices.ConnectedCharacters().Where(id => id != requester).ToArray();
            if (connected.Length == 0)
                return;
            var members = await characters.GetManyAsync(connected, CancellationToken.None);
            foreach (var member in members)
                if (member.CorporationId == corporation)
                    notices.Publish(type, bytes, member.Id);
        }

        void Add(string prefix, string method,
            Func<ReadOnlyMemory<byte>, long, PgSkillPlanStore, long, CancellationToken, Task<byte[]>> body, bool write = false)
        {
            var response = prefix + method + "Response";
            handlers.Add(prefix + method + "Request", async (request, ct) =>
            {
                if (request.CharacterId is not { } actor)
                    return new GatewayAnswer(400, "no active character", response, []);
                var corporation = (await characters.GetAsync(actor, ct))?.CorporationId;
                if (corporation is not { } owner)
                    return new GatewayAnswer(404, "character not found", response, []);
                var writer = write ? store.ForCorporationWrites((connection, tx, corporationId, token) =>
                    corporations.RequireSkillPlanManagerAsync(connection, tx, corporationId, actor, token)) : store;
                try
                {
                    return new GatewayAnswer(200, "", response, await body(request.Payload, owner, writer, actor, ct));
                }
                catch (CorporationError)
                {
                    return new GatewayAnswer(403, "skill plan manager role required", response, []);
                }
                catch (SkillPlanException error)
                {
                    return new GatewayAnswer(error.Error == SkillPlanError.NotFound ? 404u : 400u, error.Message, response, []);
                }
            });
        }
    }

    private static Guid Id(ReadOnlyMemory<byte> payload, int field = 1) =>
        SkillPlanWire.IdentifierOf(SkillPlanWire.Message(payload, field) ?? ReadOnlyMemory<byte>.Empty);

    private static ProtoWriter WithId(Guid id)
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeIdentifier(id));
        return writer;
    }

    private static byte[] PlanResponse(SkillPlanRecord? plan)
    {
        var writer = new ProtoWriter();
        if (plan is not null)
            writer.Message(1, SkillPlanWire.EncodeCorporationPlan(plan));
        return writer.ToArray();
    }
}
