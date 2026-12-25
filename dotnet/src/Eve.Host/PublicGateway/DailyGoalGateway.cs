using Eve.Host.DailyGoals;

namespace Eve.Host.PublicGateway;

/// <summary>
/// The daily goals namespace of the public gateway (eve_public.dailygoal.api): the goals of the day with the milestones of the month, claiming, and finishing a goal for
/// EverMarks. The field numbers are the client's descriptors.
/// </summary>
internal static class DailyGoalGateway
{
    private const string Prefix = "eve_public.dailygoal.api.";
    private const int DefaultPageSize = 100;

    // eve_public.dailygoal.Category
    private const int CategoryDaily = 1;
    private const int CategoryDailyBonus = 2;
    private const int CategoryMonthlyBonus = 3;

    private const int PaymentAtCompletion = 1;

    /// <summary>A goal or a milestone as the client reads either: the two differ only in where the values come from.</summary>
    private sealed record Card(Guid Id, int Name, int Description, int Help, int Category, GoalActivity Activity, int Career, GoalReward Reward, int Target, long Progress,
        long AfterMs, long UntilMs, bool Omega, bool Claimable, bool Paid);

    public static IReadOnlyDictionary<string, GatewayHandler> Handlers(DailyGoalService goals)
    {
        var handlers = new Dictionary<string, GatewayHandler>(StringComparer.Ordinal);

        Add("GetAllCurrent", async (_, character, ct) => (200, await CurrentGoalsAsync(goals, character, ct)));

        // the client's claim history: the milestones that wait. The daily goals carry their claim on their own card.
        Add("GetAllWithRewards", async (request, character, ct) =>
        {
            var page = SkillPlanWire.Message(request.Payload, 1) ?? ReadOnlyMemory<byte>.Empty;
            var size = SkillPlanWire.VarintOf(page, 1) is > 0 and <= DefaultPageSize and var requested ? (int)requested : DefaultPageSize;
            var offset = int.TryParse(SkillPlanWire.StringOf(page, 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var start) ? start : 0;
            var waiting = (await goals.MilestonesAsync(character, ct)).Where(milestone => milestone is { Earned: true, Claimed: false }).ToArray();
            var writer = new ProtoWriter();
            foreach (var milestone in waiting.Skip(offset).Take(size))
                writer.Message(1, SkillPlanWire.EncodeIdentifier(milestone.Id));
            if (waiting.Length > (long)offset + size)
            {
                var next = new ProtoWriter();
                next.String(1, (offset + size).ToString(System.Globalization.CultureInfo.InvariantCulture));
                writer.Message(2, next.ToArray());
            }
            return (200, writer.ToArray());
        });

        Add("GetAllCompletedWithEntitlements", (_, _, _) => Task.FromResult((200, Array.Empty<byte>())));

        Add("Get", async (request, character, ct) =>
        {
            var id = GoalOf(request);
            if ((await CardsAsync(goals, character, ct)).FirstOrDefault(card => card.Id == id) is not { } card)
                return (404, []);
            var writer = new ProtoWriter();
            writer.Message(1, Attributes(card));
            writer.Uint(2, (ulong)card.Progress);
            WriteEarnings(writer, 4, card);
            return (200, writer.ToArray());
        });

        Add("Redeem", async (request, character, ct) =>
            (StatusOf(await goals.RedeemAsync(character, GoalOf(request), SkillPlanWire.VarintOf(request.Payload, 2) != 0, ct)), []));

        Add("RedeemAll", async (_, character, ct) =>
        {
            await goals.RedeemAllAsync(character, ct);
            return (200, []);
        });

        Add("PayForCompletion", async (request, character, ct) => (StatusOf(await goals.PayForCompletionAsync(character, GoalOf(request), ct)), []));
        return handlers;

        void Add(string method, Func<GatewayRequest, long, CancellationToken, Task<(int Status, byte[] Payload)>> body)
        {
            var response = Prefix + method + "Response";
            handlers.Add(Prefix + method + "Request", async (request, ct) =>
            {
                if (request.CharacterId is not { } character)
                    return new GatewayAnswer(400, "no active character", response, []);
                var (status, payload) = await body(request, character, ct);
                return new GatewayAnswer((uint)status, status == 200 ? "" : "the goal cannot do that", response, payload);
            });
        }
    }

    /// <summary>Tells a character's client of a change of one of its goals.</summary>
    public static void Publish(NoticeHub notices, long characterId, GoalNotice notice, Guid id, long progress)
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeIdentifier(id));
        if (notice == GoalNotice.Progressed)
            writer.Uint(2, (ulong)progress);
        notices.Publish($"{Prefix}{notice}Notice", writer.ToArray(), characterId);
    }

    /// <summary>Tells a client the goals of a new day.</summary>
    public static async Task PublishNewDayAsync(NoticeHub notices, DailyGoalService goals, long characterId, CancellationToken cancellationToken = default) =>
        notices.Publish(Prefix + "CurrentGoalsNotice", await CurrentGoalsAsync(goals, characterId, cancellationToken), characterId);

    /// <summary>The goals and milestones as field 1, the shape of both the answer and the notice of a new day.</summary>
    private static async Task<byte[]> CurrentGoalsAsync(DailyGoalService goals, long characterId, CancellationToken cancellationToken)
    {
        var writer = new ProtoWriter();
        foreach (var card in await CardsAsync(goals, characterId, cancellationToken))
            writer.Message(1, CurrentGoal(card));
        return writer.ToArray();
    }

    private static Guid GoalOf(GatewayRequest request) => SkillPlanWire.IdentifierOf(SkillPlanWire.Message(request.Payload, 1) ?? ReadOnlyMemory<byte>.Empty);

    private static int StatusOf(GoalAnswer answer) => answer switch { GoalAnswer.Done => 200, GoalAnswer.Refused => 403, _ => 404 };

    private static async Task<IReadOnlyList<Card>> CardsAsync(DailyGoalService goals, long character, CancellationToken cancellationToken) =>
    [
        .. (await goals.GoalsAsync(character, cancellationToken)).Select(goal => new Card(goal.Id, goal.Template.NameId, goal.Template.DescriptionId, goal.Template.HelpId,
            goal.Template == DailyGoalCatalog.Bonus ? CategoryDailyBonus : CategoryDaily, goal.Template.Activity, goal.Template.Career, goal.Template.Reward, goal.Template.Target,
            goal.Progress, goal.AfterMs, goal.UntilMs, false, goal is { Completed: true, Redeemed: false }, goal.Paid)),
        .. (await goals.MilestonesAsync(character, cancellationToken)).Select(state => new Card(state.Id, state.Milestone.NameId, DailyGoalCatalog.MonthlyDescriptionId,
            state.Milestone.HelpId, CategoryMonthlyBonus, GoalActivity.CompleteDailyGoal, 0, state.Milestone.Reward, state.Milestone.Target, state.Progress, state.AfterMs, state.UntilMs,
            state.Milestone.Omega, state is { Earned: true, Claimed: false }, false)),
    ];

    private static byte[] CurrentGoal(Card card)
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeIdentifier(card.Id));
        writer.Message(2, Attributes(card));
        writer.Uint(3, (ulong)card.Progress);
        WriteEarnings(writer, 5, card);
        writer.Bool(6, card.Paid);
        return writer.ToArray();
    }

    /// <summary>What can be claimed now: nothing before the goal is finished and nothing after, so the client shows its button only in between.</summary>
    private static void WriteEarnings(ProtoWriter writer, int field, Card card)
    {
        if (!card.Claimable)
            return;
        foreach (var unit in Units(card.Reward))
        {
            var earning = new ProtoWriter();
            earning.Message(1, unit);
            earning.Bool(2, card.Omega);
            writer.Message(field, earning.ToArray());
        }
    }

    private static byte[] Attributes(Card card)
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeTypeId(card.Name));
        writer.Message(2, SkillPlanWire.EncodeTypeId(card.Description));
        writer.Message(3, SkillPlanWire.EncodeTypeId(card.Help));
        writer.Uint(5, (ulong)card.Category);
        var contribution = new ProtoWriter();
        contribution.Message((int)card.Activity, []);
        writer.Message(6, contribution.ToArray());
        writer.Uint(7, (ulong)card.Career);
        var index = 0;
        foreach (var unit in Units(card.Reward))
        {
            var payment = new ProtoWriter();
            // the client needs an asset id that is not empty for every reward
            payment.Message(1, SkillPlanWire.EncodeIdentifier(DailyGoalCatalog.IdOf(0, index++, card.Id.ToString("N"))));
            payment.Uint(2, PaymentAtCompletion);
            payment.Message(3, unit);
            writer.Message(8, payment.ToArray());
        }
        writer.Uint(9, (ulong)card.Target);
        writer.Message(10, Timestamp(card.AfterMs));
        writer.Message(11, Timestamp(card.UntilMs));
        writer.Bool(12, card.Omega);
        return writer.ToArray();
    }

    /// <summary>The rewards as eve_public.dailygoal.Unit: isk 1, lp 2, sp 3, item 5.</summary>
    private static IEnumerable<byte[]> Units(GoalReward reward)
    {
        if (reward.Isk > 0)
        {
            var currency = new ProtoWriter();
            currency.Uint(1, (ulong)reward.Isk << 1); // sint64
            yield return Unit(1, Wrapped(currency));
        }
        if (reward.Evermarks > 0)
        {
            var currency = new ProtoWriter();
            currency.Uint(1, (ulong)reward.Evermarks);
            currency.Message(2, SkillPlanWire.EncodeTypeId(DailyGoalCatalog.EvermarkIssuer));
            yield return Unit(2, Wrapped(currency));
        }
        if (reward.SkillPoints > 0)
        {
            var points = new ProtoWriter();
            points.Uint(1, (ulong)reward.SkillPoints);
            yield return Unit(3, points.ToArray());
        }
        if (reward.ItemTypeId > 0)
        {
            var item = new ProtoWriter();
            item.Uint(1, (ulong)reward.ItemQuantity);
            item.Message(2, SkillPlanWire.EncodeTypeId(reward.ItemTypeId));
            yield return Unit(5, item.ToArray());
        }
    }

    private static byte[] Unit(int field, byte[] value)
    {
        var writer = new ProtoWriter();
        writer.Message(field, value);
        return writer.ToArray();
    }

    /// <summary>A message whose field 1 is the currency.</summary>
    private static byte[] Wrapped(ProtoWriter currency) => Unit(1, currency.ToArray());

    private static byte[] Timestamp(long ms)
    {
        var writer = new ProtoWriter();
        writer.Uint(1, (ulong)(ms / 1000));
        return writer.ToArray();
    }
}
