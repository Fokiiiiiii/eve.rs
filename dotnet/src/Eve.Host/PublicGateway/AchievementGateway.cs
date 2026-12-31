using System.Globalization;
using Eve.Characters;

namespace Eve.Host.PublicGateway;

internal sealed class AchievementGateway(AchievementCatalog? catalog, AchievementTrackerStore tracker, CharacterTitleStore titles,
    CharacterTitleRewardService titleRewards, IReadOnlySet<Guid> knownTitles, Guid? warpAchievement,
    IReadOnlyDictionary<Guid, int> legacyBindings, Func<long> now, Func<long, bool>? hasOmega = null,
    AchievementRewardGrants? otherGrants = null, Func<long, bool>? hasQaRole = null)
{
    private const string Achievement = "eve_public.achievement.api.";
    private const string Category = "eve_public.achievement.category.api.";
    private const string Reward = "eve_public.achievement.reward.api.";
    private const string Showcase = "eve_public.achievement.showcase.api.";

    private sealed record Reached(short Kind, Guid Source, AchievementMilestone Milestone, long At);
    private sealed record Snapshot(Dictionary<Guid, (long At, ulong Progress, bool Completed)> Entries,
        Dictionary<Guid, uint> Scores, uint Total, List<Reached> Reached);

    public async Task RecordWarpAsync(long character, NoticeHub notices, CancellationToken cancellationToken)
    {
        if (!await tracker.RecordWarpAsync(character, now(), cancellationToken) || catalog is null || warpAchievement is not { } id)
            return;
        var state = await ReadAsync(character, true, cancellationToken);
        if (!state.Entries.TryGetValue(id, out var progress))
            return;

        foreach (var (category, score) in state.Scores)
            Publish(Category + "ProgressedNotice", category, score);
        foreach (var milestone in state.Reached.Where(r => r.Kind == 2))
            notices.Publish("eve_public.achievement.category.milestone.api.ReachedNotice", EncodeSource(milestone), character);
        Publish(Achievement + "ProgressedNotice", id, progress.Progress);
        foreach (var milestone in state.Reached.Where(r => r.Kind == 1))
            notices.Publish("eve_public.achievement.milestone.api.ReachedNotice", EncodeSource(milestone), character);
        if (progress.Completed)
            Publish(Achievement + "CompletedNotice", id, 0);

        void Publish(string type, Guid identifier, ulong value)
        {
            var payload = new ProtoWriter();
            payload.Message(1, SkillPlanWire.EncodeIdentifier(identifier));
            payload.Uint(2, value);
            notices.Publish(type, payload.ToArray(), character);
        }
    }

    public IReadOnlyDictionary<string, GatewayHandler> Handlers()
    {
        var handlers = new Dictionary<string, GatewayHandler>(StringComparer.Ordinal);
        Add(Achievement, "Get", async (character, payload, _, ct) =>
        {
            var id = Id(payload, 1);
            var state = await ReadAsync(character, false, ct);
            if (!state.Entries.TryGetValue(id, out var progress))
                return (404, []);
            var writer = new ProtoWriter();
            if (progress.Completed)
                writer.Message(1, ProtoWriter.Timestamp(progress.At));
            else
                writer.Bool(2, true);
            writer.Uint(3, progress.Progress);
            foreach (var reached in state.Reached.Where(r => r.Kind == 1 && r.Source == id))
                writer.Message(5, EncodeMilestone(reached));
            return (200, writer.ToArray());
        });
        Add(Category, "Get", async (character, payload, _, ct) =>
        {
            var id = Id(payload, 1);
            var state = await ReadAsync(character, false, ct);
            if (!state.Scores.TryGetValue(id, out var score))
                return (404, []);
            var writer = new ProtoWriter();
            writer.Uint(1, score);
            foreach (var reached in state.Reached.Where(r => r.Kind == 2 && r.Source == id))
                writer.Message(2, EncodeMilestone(reached));
            return (200, writer.ToArray());
        });
        Add(Showcase, "GetCharacterScore", async (character, payload, _, ct) =>
        {
            var id = SkillPlanWire.VarintOf(SkillPlanWire.Message(payload, 1) ?? ReadOnlyMemory<byte>.Empty, 1);
            if (id <= 0)
                id = character;
            if (id <= 0)
                return (400, []);
            var score = (await ReadAsync(id, true, ct)).Total;
            if (score == 0)
                return (404, []);
            var writer = new ProtoWriter();
            writer.Uint(1, score);
            return (200, writer.ToArray());
        }, characterRequired: false);

        Add(Reward, "GetUnclaimed", async (character, payload, _, ct) =>
        {
            var page = SkillPlanWire.Message(payload, 1) ?? ReadOnlyMemory<byte>.Empty;
            var size = SkillPlanWire.VarintOf(page, 1) is > 0 and var count ? (int)Math.Min(count, int.MaxValue) : 100;
            var token = SkillPlanWire.StringOf(page, 2);
            if (!TryCursor(token, out var after))
                return (400, []);
            var snapshot = await ReadAsync(character, true, ct);
            var claimed = await titles.ClaimedAchievementRewardsAsync(character, ct);
            var sources = snapshot.Reached.OrderBy(r => r.Kind).ThenBy(r => r.Source).ThenBy(r => r.Milestone.Id)
                .Where(r => (r.Kind, r.Source, r.Milestone.Id).CompareTo(after) > 0)
                .Select(r => (Source: r, Rewards: r.Milestone.Rewards.Where(reward => UsableReward(reward)
                    && !claimed.Contains((r.Kind, r.Source, r.Milestone.Id, reward.Id))).ToArray()))
                .Where(r => r.Rewards.Length > 0).ToList();
            var writer = new ProtoWriter();
            foreach (var entry in sources.Take(size))
            {
                var row = new ProtoWriter();
                row.Message(entry.Source.Kind, EncodeSource(entry.Source));
                foreach (var reward in entry.Rewards)
                    row.Message(3, SkillPlanWire.EncodeIdentifier(reward.Id));
                // The definition has no configured claim deadline.
                row.Message(4, ProtoWriter.Timestamp(int.MaxValue * 1000L));
                writer.Message(1, row.ToArray());
            }
            if (sources.Count > size)
            {
                var last = sources[size - 1].Source;
                var next = new ProtoWriter();
                next.String(1, FormattableString.Invariant($"{last.Kind}:{last.Source:N}:{last.Milestone.Id:N}"));
                writer.Message(2, next.ToArray());
            }
            return (200, writer.ToArray());
        });
        Add(Reward, "Claim", async (character, payload, omega, ct) =>
        {
            var achievement = SkillPlanWire.Message(payload, 1);
            var category = SkillPlanWire.Message(payload, 2);
            var selection = SkillPlanWire.Message(payload, 4);
            var all = SkillPlanWire.VarintOf(payload, 3) != 0;
            if ((achievement is null) == (category is null) || all == (selection is not null))
                return (400, []);
            var source = (achievement ?? category)!.Value;
            var id = Id(source, 1);
            var milestone = Id(source, 2);
            if (id == Guid.Empty || milestone == Guid.Empty)
                return (400, []);
            var kind = (short)(achievement is not null ? 1 : 2);
            var state = await ReadAsync(character, true, ct);
            if (state.Reached.FirstOrDefault(r => r.Kind == kind && r.Source == id && r.Milestone.Id == milestone) is not { } reached)
                return (404, []);
            var available = reached.Milestone.Rewards.Where(UsableReward).ToDictionary(r => r.Id);
            var selected = all ? available.Values.Where(reward => omega || !reward.RequiresOmega).Select(reward => reward.Id).ToArray() : SkillPlanWire.Messages(selection!.Value, 1).Select(SkillPlanWire.IdentifierOf).Distinct().ToArray();
            if (selected.Length == 0)
                return (all ? 404u : 400u, []);
            if (selected.Any(reward => !available.ContainsKey(reward)))
                return (400, []);
            if (selected.Any(reward => available[reward].RequiresOmega && !omega))
                return (403, []);
            var claimed = await titleRewards.ClaimAsync(character, kind, id, milestone,
                selected.Select(reward => available[reward]).ToArray(), all, now(), otherGrants, ct);
            return (claimed ? 200u : 410u, []);
        });

        // achievement_system/client/repository/message_bus/request_messenger.py:145,210,223.
        // achievementGatewayService.js:400-435 checks the connected character's QA role first.
        AddReset(Achievement + "admin.Reset");
        AddReset(Category + "admin.Reset", category: true);
        AddReset(Achievement + "admin.ResetAll", all: true);

        void AddReset(string method, bool category = false, bool all = false)
        {
            handlers.Add(method + "Request", async (request, ct) =>
            {
                GatewayAnswer Answer(uint status) => new(status, "", method + "Response", []);
                if (request.CharacterId is not { } character || hasQaRole?.Invoke(character) != true)
                    return Answer(403);

                var selected = new HashSet<Guid>();
                if (category)
                {
                    var id = Id(request.Payload, 1);
                    if (catalog is null || !catalog.Categories.ContainsKey(id))
                        return Answer(404);
                    foreach (var definition in catalog.Achievements.Values)
                        if (InCategory(catalog, definition, id))
                            selected.Add(definition.Id);
                }
                else if (!all)
                {
                    var id = Id(request.Payload, 1);
                    if (catalog is null || !catalog.Achievements.ContainsKey(id))
                        return Answer(404);
                    selected.Add(id);
                }
                var completions = selected.Where(legacyBindings.ContainsKey).Select(key => legacyBindings[key]).ToArray();
                await tracker.ResetAsync(character, completions, warpAchievement is { } warp && selected.Contains(warp), all, now(), ct);
                return Answer(200);
            });
        }

        return handlers;

        void Add(string prefix, string method, Func<long, ReadOnlyMemory<byte>, bool, CancellationToken, Task<(uint Status, byte[] Payload)>> body,
            bool characterRequired = true)
        {
            var response = prefix + method + "Response";
            handlers.Add(prefix + method + "Request", async (request, ct) =>
            {
                if (characterRequired && request.CharacterId is null)
                    return new GatewayAnswer(400, "no active character", response, []);
                // The client raises on any other status: without definitions there is no progress and nothing to claim.
                if (catalog is null)
                    return new GatewayAnswer(method == "GetUnclaimed" ? 200u : 404u, "", response, []);
                var omega = method == "Claim" && request.AuthenticatedAccountId is { } account && hasOmega?.Invoke(account) == true;
                var (status, payload) = await body(request.CharacterId ?? 0, request.Payload, omega, ct);
                return new GatewayAnswer(status, "", response, payload);
            });
        }
    }

    private static bool InCategory(AchievementCatalog definitions, AchievementDefinition achievement, Guid category)
    {
        for (Guid? current = achievement.CategoryId; current is { } id; current = definitions.Categories[id].ParentId)
            if (id == category)
                return true;
        return false;
    }

    private bool UsableReward(AchievementReward reward) =>
        reward.TitleId is { } title ? knownTitles.Contains(title) : otherGrants?.Supports(reward) == true;

    private async Task<Snapshot> ReadAsync(long character, bool authoritativeOnly, CancellationToken ct)
    {
        var definitions = catalog!;
        var entries = new Dictionary<Guid, (long At, ulong Progress, bool Completed)>();
        var scores = new Dictionary<Guid, uint>();
        var reached = new List<Reached>();
        uint total = 0;
        if (warpAchievement is { } warp && definitions.Achievements.TryGetValue(warp, out var warpDefinition) &&
            await tracker.FirstWarpAtAsync(character, ct) is { } warpedAt)
            Add(warpDefinition, warpedAt, 1);
        if (!authoritativeOnly && legacyBindings.Count > 0 && await tracker.ReadAsync(character, ct) is { } record)
        {
            var completions = record.Completed.ToDictionary(pair => pair.AchievementId, pair => pair.CompletedFileTime);
            foreach (var (id, legacyId) in legacyBindings)
                if (id != warpAchievement && definitions.Achievements.TryGetValue(id, out var definition) &&
                    completions.TryGetValue(legacyId, out var fileTime) && fileTime is >= 116444736000000000L and <= 2650467743999999999L)
                    Add(definition, DateTimeOffset.FromFileTime(fileTime).ToUnixTimeMilliseconds(),
                        definition.Milestones.LastOrDefault()?.Target ?? 0);
        }

        // Each category milestone unlocks at the event that crosses its target, including descendant contributions.
        var contributions = reached.Where(r => r.Milestone.Points > 0).OrderBy(r => r.At).ToArray();
        foreach (var earned in contributions)
        {
            var category = definitions.Categories[definitions.Achievements[earned.Source].CategoryId];
            if (category.ContributesToTotal)
                total += earned.Milestone.Points;
            while (true)
            {
                var previous = scores.GetValueOrDefault(category.Id);
                var score = previous + earned.Milestone.Points;
                scores[category.Id] = score;
                foreach (var milestone in category.Milestones.Where(m => previous < m.Target && score >= m.Target))
                    reached.Add(new Reached(2, category.Id, milestone, earned.At));
                if (category.ParentId is not { } parent)
                    break;
                category = definitions.Categories[parent];
            }
        }
        return new Snapshot(entries, scores, total, reached);

        void Add(AchievementDefinition definition, long at, ulong progress)
        {
            if (at < definition.ReleasedMs || (definition.ExpiresMs > 0 && at >= definition.ExpiresMs))
                return;
            var milestones = definition.Milestones.Where(m => m.Target <= progress).ToArray();
            entries.Add(definition.Id, (at, progress, milestones.Length > 0 && milestones.Length == definition.Milestones.Length));
            foreach (var milestone in milestones)
                reached.Add(new Reached(1, definition.Id, milestone, at));
        }
    }

    private static bool TryCursor(string text, out (short, Guid, Guid) cursor)
    {
        cursor = default;
        if (text.Length == 0)
            return true;
        var fields = text.Split(':');
        if (fields.Length != 3 || !short.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var kind)
            || kind is not (1 or 2) || !Guid.TryParseExact(fields[1], "N", out var source)
            || !Guid.TryParseExact(fields[2], "N", out var milestone))
            return false;
        cursor = (kind, source, milestone);
        return true;
    }

    private static Guid Id(ReadOnlyMemory<byte> payload, int field) =>
        SkillPlanWire.IdentifierOf(SkillPlanWire.Message(payload, field) ?? ReadOnlyMemory<byte>.Empty);

    private static byte[] EncodeMilestone(Reached reached)
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeIdentifier(reached.Milestone.Id));
        writer.Message(2, ProtoWriter.Timestamp(reached.At));
        if (reached.Kind == 1)
            writer.Uint(3, reached.Milestone.Points);
        return writer.ToArray();
    }

    private static byte[] EncodeSource(Reached reached)
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeIdentifier(reached.Source));
        writer.Message(2, SkillPlanWire.EncodeIdentifier(reached.Milestone.Id));
        return writer.ToArray();
    }
}
