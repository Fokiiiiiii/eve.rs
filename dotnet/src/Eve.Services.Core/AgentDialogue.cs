using System.Globalization;
using Eve.Agents;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;


public static class AgentDialogueButton
{
    public const int ViewMission = 1;
    public const int RequestMission = 2;
    public const int Accept = 3;
    public const int AcceptRemotely = 5;
    public const int Complete = 6;
    public const int CompleteRemotely = 7;
    public const int Continue = 8;
    public const int Decline = 9;
    public const int Defer = 10;
    public const int Quit = 11;
    public const int StartResearch = 12;
    public const int CancelResearch = 13;
    public const int BuyDatacores = 14;
    public const int LocateCharacter = 15;
    public const int LocateAccept = 16;
    public const int LocateReject = 17;
}

/// <summary>

/// the slot maps to a stable button. The values are the reference's, and the client echoes them.
/// </summary>
public static class AgentDialogueToken
{
    public const int Request = 376;
    public const int Accept = 377;
    public const int Decline = 378;
    public const int Defer = 379;
    public const int Complete = 380;
    public const int Quit = 381;
    public const int CompleteReady = 382;
    public const int QuitReady = 383;
    public const int RequestAfterCompletion = 384;


    public const int StartResearch = 830;
    public const int CancelResearch = 831;
    public const int BuyDatacores = 832;

    private static readonly Dictionary<long, int> ButtonByToken = new()
    {
        [Request] = AgentDialogueButton.RequestMission,
        [Accept] = AgentDialogueButton.Accept,
        [Decline] = AgentDialogueButton.Decline,
        [Defer] = AgentDialogueButton.Defer,
        [Complete] = AgentDialogueButton.Complete,
        [Quit] = AgentDialogueButton.Quit,
        [CompleteReady] = AgentDialogueButton.Complete,
        [QuitReady] = AgentDialogueButton.Quit,
        [RequestAfterCompletion] = AgentDialogueButton.RequestMission,
        [StartResearch] = AgentDialogueButton.StartResearch,
        [CancelResearch] = AgentDialogueButton.CancelResearch,
        [BuyDatacores] = AgentDialogueButton.BuyDatacores,
    };

    /// <summary>The button an action names: a slot maps to its button, a button id is itself; null for anything else.</summary>
    public static int? ButtonOf(long actionId) =>
        ButtonByToken.TryGetValue(actionId, out var button) ? button : actionId is > 0 and <= 19 ? (int)actionId : null;
}

/// <summary>What the dialogue needs from the rest of the server. Each is a read or an effect the host provides.</summary>
/// <param name="Store">The agents store: the offers and the mission states.</param>

/// <param name="ReadSkillLevel">A trained skill level of the character (0 when untrained).</param>
/// <param name="FactionOfCorporation">The faction of an NPC corporation (0 when it has none).</param>
/// <param name="PickOffer">


/// </param>
/// <param name="Now">The clock.</param>

public sealed record AgentDialogueSources(
    AgentMissionStore Store,
    Func<long, long, long, long, CancellationToken, ValueTask<AgentStandings>> ReadStandings,
    Func<long, int, CancellationToken, ValueTask<int>> ReadSkillLevel,
    Func<long, long> FactionOfCorporation,
    Func<AgentMissionAgentData, long, CancellationToken, ValueTask<AgentMissionContent?>> PickOffer,
    Func<DateTimeOffset> Now,
    Func<long, AgentMissionAgentData, bool, CancellationToken, ValueTask>? OnConversation = null,
    IAgentResearchPort? Research = null,
    IAgentLocatorPort? Locator = null,
    Func<AgentMissionChange, CancellationToken, ValueTask>? OnAccepted = null,
    Func<long, long, CancellationToken, ValueTask>? OnQuit = null,
    Func<long, long, CancellationToken, ValueTask<long?>>? OnMissionTurnIn = null,
    Func<long, AgentMissionAgentData, DateTimeOffset, string, CancellationToken, ValueTask>? OnMissionDecline = null,
    Func<long, string, long?>? ReadMissionMessageId = null,
    Func<AgentMissionRecord, long?>? CourierTurnInStation = null,
    Func<AgentMissionRecord, long, CancellationToken, ValueTask<long?>>? OnCourierTurnIn = null,
    Func<long, bool>? IsFetchMission = null,
    Func<long, long, IReadOnlyList<MissionStatic>>? DialogueBranches = null,
    Func<long, AgentMissionAgentData, bool, bool>? AtConversationLocation = null,
    Func<long, int[], CancellationToken, ValueTask<IReadOnlyDictionary<int, int>>>? ReadAccessSkillLevels = null,
    Func<AgentMissionRecord, bool>? CanAcceptRemotely = null,
    Func<AgentMissionRecord, bool>? CanCompleteRemotely = null);


public sealed record AgentDialogueReply(PyValue AgentSays, IReadOnlyList<(long ActionId, int ButtonType)> Actions, PyDict LastActionInfo)
{
    public IReadOnlyList<PyValue> BranchActions { get; init; } = [];
    /// <summary>
    /// <c>((agentSays, actions), lastActionInfo)</c> as the reference marshals it (agentMgrService.js buildDoActionResponsePayload):
    /// agentSays is (message, contentID); a message is a plain text or (localization label, keyword dictionary).
    /// </summary>
    public PyValue ToWire() => new PyTuple(
    [
        new PyTuple([AgentSays, new PyList([.. Actions.Select(action => (PyValue)new PyTuple([new PyInt(action.ActionId), new PyInt(action.ButtonType)])), .. BranchActions])]),
        LastActionInfo,
    ]);
}

/// <summary>A client dialog the server raises before it answers (agents.YesNo, SingleChoiceBox or GetQuantity), with the continuation that takes the client's answer.</summary>
public sealed record AgentDialoguePrompt(string Method, IReadOnlyList<PyValue> Args, PyDict Kwargs, Func<PyValue?, ValueTask<AgentDialogueStep>> Then);


public sealed record AgentDialogueStep(AgentDialogueReply? Reply, AgentDialoguePrompt? Prompt)
{
    public static AgentDialogueStep Of(AgentDialogueReply reply) => new(reply, null);
}

/// <summary>

/// transitions it names through the agents store. Implemented: the greeting, the standing refusal, request (an offer from

/// the states that show them, research (A6) and the locator (A7) when their ports are given (refused by name otherwise). The reference's


/// </summary>
public sealed class AgentDialogueMachine(AgentDialogueSources sources)
{

    public const string GreetingLabel = "UI/Agents/DefaultMessages/RootAgentSays/GenericGreetings";


    public const string ResearchTooLowLabel = "UI/Agents/Research/TooLowStandings";


    public const string TooLowStandingsText = "Your current standings are not high enough for this agent to issue you a mission yet.";

    private static readonly AccessReading UnconditionalAccess = new(true, new(0, 0, 0), 0, new Dictionary<int, int>());


    public async ValueTask<AgentDialogueReply> DoActionAsync(
        long characterId, AgentMissionAgentData agent, PyValue? action, bool atAgentLocation, CancellationToken cancellationToken) =>
        (await StepAsync(characterId, agent, action, atAgentLocation, cancellationToken)).Reply
            ?? throw new InvalidOperationException("the dialogue asks the client first: use StepAsync");

    /// <summary>One DoAction. <paramref name="action"/> is the argument the window sent (PyNone for the first contact).</summary>
    public async ValueTask<AgentDialogueStep> StepAsync(
        long characterId,
        AgentMissionAgentData agent,
        PyValue? action,
        bool atAgentLocation,
        CancellationToken cancellationToken,
        long stationId = 0)
    {
        var now = sources.Now();
        if (sources.OnConversation is { } onConversation)
        {
            await onConversation(characterId, agent, atAgentLocation, cancellationToken);
        }
        var button = ButtonOfArgument(action);
        var standing = await ReadAccessAsync(characterId, agent, cancellationToken);
        var mission = await sources.Store.ReadAsync(characterId, agent.AgentId, cancellationToken);
        var acceptedByThisAction = false;
        ValueTask<AgentDialogueReply> ShowConversation(PyDict info, bool actionResponse = false) =>
            ConversationAsync(characterId, agent, standing, atAgentLocation, stationId, cancellationToken, info, actionResponse);

        if (mission is { State: AgentMissionState.Accepted or AgentMissionState.Completed, AcceptedAt: not null, ChosenSuccessorId: null } &&
            sources.DialogueBranches?.Invoke(mission.Content.MissionId, agent.AgentId) is { Count: > 0 } branches &&
            button != AgentDialogueButton.Quit)
        {
            var token = action switch { PyInt i => i.Value, PyLong l => l.Value, _ => 0L };
            if ((sources.AtConversationLocation?.Invoke(characterId, agent, atAgentLocation) ?? atAgentLocation) &&
                branches.Any(branch => -branch.MissionId == token))
            {
                await sources.Store.ChooseSuccessorAsync(mission, -token, cancellationToken);
                if (sources.OnConversation is { } advance)
                    await advance(characterId, agent, atAgentLocation, cancellationToken);
            }
            return AgentDialogueStep.Of(await ShowConversation(LastInfo()));
        }

        switch (button)
        {
            case AgentDialogueButton.RequestMission or AgentDialogueButton.ViewMission
                when mission?.State is not (AgentMissionState.Offered or AgentMissionState.Accepted) && standing.CanUse:
                if (await sources.PickOffer(agent, characterId, cancellationToken) is { } content)
                {
                    try
                    {
                        await sources.Store.OfferAsync(characterId, agent.AgentId, content, now,
                            $"offer:{characterId}:{agent.AgentId}:{now.ToUnixTimeMilliseconds()}:{mission?.DeclineUntil?.ToUnixTimeMilliseconds() ?? 0}", cancellationToken);
                    }
                    catch (AgentMissionRefusedException)
                    {
                        // the state changed since it was read: the conversation shows what is held now
                    }
                }
                break;

            case AgentDialogueButton.Accept or AgentDialogueButton.AcceptRemotely when mission?.State == AgentMissionState.Offered:
                var atConversationLocation = sources.AtConversationLocation?.Invoke(characterId, agent, atAgentLocation) ?? atAgentLocation;
                if ((!atConversationLocation || button == AgentDialogueButton.AcceptRemotely) &&
                    !(sources.CanAcceptRemotely?.Invoke(mission) ??
                      AgentMissionKindRules.MissionKindOf(mission.Content.MissionTypeLabel) != "courier"))
                    break;
                try
                {
                    var accepted = await sources.Store.AcceptAsync(characterId, agent.AgentId, now,
                        $"accept:{characterId}:{agent.AgentId}:{now.ToUnixTimeMilliseconds()}", cancellationToken);
                    if (accepted is not null)
                    {
                        acceptedByThisAction = true;
                        if (sources.OnAccepted is { } onAccepted)
                            await onAccepted(accepted, cancellationToken);
                    }
                }
                catch (AgentMissionRefusedException)
                {
                    // expired or already changed: the greeting is shown again
                }
                break;

            case AgentDialogueButton.Complete or AgentDialogueButton.CompleteRemotely when mission?.State == AgentMissionState.Accepted:
                long? loyaltyPointsPaid = null;
                try
                {
                    if (sources.CourierTurnInStation?.Invoke(mission) is { } destination)
                    {
                        if (stationId == destination && sources.OnCourierTurnIn is { } deliver)
                            loyaltyPointsPaid = await deliver(mission, stationId, cancellationToken);
                    }
                    // a fetch is turned in where its items are, docked at the agent's base station; for an agent in space that is not
                    // where the agent is, so the agent's place is asked only of the other missions
                    else if (sources.OnMissionTurnIn is { } turnIn && (IsFetch(mission)
                        ? stationId > 0 && stationId == agent.BaseLocationId
                        : (atAgentLocation || AllowsRemoteTurnIn(mission)) && mission.ObjectiveCompleted))
                    {
                        loyaltyPointsPaid = await turnIn(characterId, agent.AgentId, cancellationToken);
                    }
                }
                catch (AgentMissionRefusedException)
                {
                    loyaltyPointsPaid = null;
                }
                return AgentDialogueStep.Of(await ShowConversation(LastInfo(
                    completed: loyaltyPointsPaid.HasValue, loyaltyPoints: loyaltyPointsPaid.GetValueOrDefault())));

            // The reference asks before it declines or quits (sendAgentDeclineConfirmation, sendAgentQuitConfirmation): the
            // transition runs only on a yes, and a no shows the conversation as it was.
            case AgentDialogueButton.Decline when mission?.State == AgentMissionState.Offered:
                return new AgentDialogueStep(null, YesNo(
                    "UI/Agents/StandardMission/DeclineMissionTitle", "UI/Agents/StandardMission/DeclineMessage",
                    new PyDict([new KeyValuePair<PyValue, PyValue>(new PyStr("when"), new PyLong(Py.FileTimeFromUnixMs(now.ToUnixTimeMilliseconds())))]),
                    agent.AgentId, DeclineContentId, "AgtDeclineMission",
                    async yes =>
                    {
                        if (yes)
                        {
                            try
                            {
                                var reference = $"decline:{characterId}:{agent.AgentId}:{now.ToUnixTimeMilliseconds()}:{mission.DeclineUntil?.ToUnixTimeMilliseconds() ?? 0}";
                                var confirmedAt = sources.Now();
                                if (sources.OnMissionDecline is { } onDecline)
                                    await onDecline(characterId, agent, confirmedAt, reference, cancellationToken);
                                else
                                    await sources.Store.DeclineAsync(characterId, agent.AgentId, confirmedAt, reference, cancellationToken);
                                return AgentDialogueStep.Of(await ShowConversation(LastInfo(declined: true)));
                            }
                            catch (AgentMissionRefusedException)
                            {
                            }
                        }
                        return AgentDialogueStep.Of(await ShowConversation(LastInfo()));
                    }));

            case AgentDialogueButton.Quit when mission?.State == AgentMissionState.Accepted && CanQuit(mission, atAgentLocation):
                return new AgentDialogueStep(null, YesNo(
                    "UI/Agents/StandardMission/QuitMissionTitle", "UI/Agents/StandardMission/QuitMissionMessage",
                    EmptyDict(), agent.AgentId, mission.Content.MissionId, "AgtQuitMission",
                    async yes =>
                    {
                        if (yes)
                        {
                            try
                            {
                                await sources.Store.QuitAsync(characterId, agent.AgentId, sources.Now(),
                                    $"quit:{characterId}:{agent.AgentId}:{now.ToUnixTimeMilliseconds()}", cancellationToken);
                                if (sources.OnQuit is { } onQuit) await onQuit(characterId, agent.AgentId, cancellationToken);
                                return AgentDialogueStep.Of(await ShowConversation(LastInfo(quit: true)));
                            }
                            catch (AgentMissionRefusedException)
                            {
                            }
                        }
                        return AgentDialogueStep.Of(await ShowConversation(LastInfo()));
                    }));

            case AgentDialogueButton.LocateCharacter when agent.IsLocatorAgent && sources.Locator is not null:
                return await LocateAskAsync(characterId, agent, standing, now, cancellationToken);

            case AgentDialogueButton.LocateAccept when agent.IsLocatorAgent && sources.Locator is not null:
                return await LocateAcceptAsync(characterId, agent, standing, now, cancellationToken);

            case AgentDialogueButton.LocateReject when agent.IsLocatorAgent && sources.Locator is not null:
                await sources.Locator.Locates.SetTargetAsync(characterId, agent.AgentId, null, cancellationToken);
                break;

            case AgentDialogueButton.StartResearch when sources.Research is not null:
                return await StartResearchAsync(characterId, agent, standing, now, cancellationToken);

            case AgentDialogueButton.CancelResearch when sources.Research is not null:
                return await CancelResearchAsync(characterId, agent, mission, now, cancellationToken);

            case AgentDialogueButton.BuyDatacores when sources.Research is not null:
                return await BuyDatacoresAsync(characterId, agent, now, stationId, cancellationToken);

            case AgentDialogueButton.StartResearch or AgentDialogueButton.CancelResearch or AgentDialogueButton.BuyDatacores
                or AgentDialogueButton.LocateCharacter or AgentDialogueButton.LocateAccept or AgentDialogueButton.LocateReject:
                throw MachoErrors.ThrowUserError("CustomInfo",
                    ("info", new PyStr("This agent service is not available on this server yet.")));
        }

        return AgentDialogueStep.Of(await ShowConversation(LastInfo(), actionResponse: acceptedByThisAction));
    }

    /// <summary>What the window is told when a prompt could not be answered (a client call that failed or raised).</summary>
    public static AgentDialogueReply FailureReply() => new(PlainText("The agent could not answer that request."), [], LastInfo());


    private const long DeclineContentId = 4802;


    private static AgentDialoguePrompt YesNo(string titleLabel, string bodyLabel, PyDict bodyKwargs, long agentId, long contentId, string suppressId,
        Func<bool, ValueTask<AgentDialogueStep>> then) => new(
            "YesNo",
            [
                new PyTuple([new PyStr(titleLabel), EmptyDict()]),
                new PyTuple([new PyStr(bodyLabel), bodyKwargs]),
                new PyInt(agentId),
                new PyInt(contentId),
                new PyStr(suppressId),
            ],
            new PyDict([new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1))]),
            answer => then(answer is PyBool { Value: true }));

    /// <summary>Whether the mission's objective is items brought to the agent (a fetch).</summary>
    private bool IsFetch(AgentMissionRecord mission) => sources.IsFetchMission?.Invoke(mission.Content.MissionId) == true;

    private bool AllowsRemoteTurnIn(AgentMissionRecord mission) => sources.CanCompleteRemotely?.Invoke(mission) == true;

    private static bool CanQuit(AgentMissionRecord mission, bool atAgentLocation) =>
        atAgentLocation || AgentMissionKindRules.MissionKindOf(mission.Content.MissionTypeLabel) == "courier";

    /// <summary>The conversation the window shows after an action: the held mission's, or the greeting and what can be asked.</summary>
    private async ValueTask<AgentDialogueReply> ConversationAsync(
        long characterId, AgentMissionAgentData agent, AccessReading standing, bool atAgentLocation, long stationId,
        CancellationToken cancellationToken, PyDict lastInfo,
        bool actionResponse = false)
    {
        var now = sources.Now();
        var mission = await sources.Store.ReadAsync(characterId, agent.AgentId, cancellationToken);
        if (mission is { State: AgentMissionState.Accepted or AgentMissionState.Completed, AcceptedAt: not null, ChosenSuccessorId: null } &&
            sources.DialogueBranches?.Invoke(mission.Content.MissionId, agent.AgentId) is { Count: > 0 } branches)
        {
            return new AgentDialogueReply(MissionMessage(mission.Content, ClientMissionMessages.BriefingKey),
                mission.State == AgentMissionState.Accepted && CanQuit(mission, atAgentLocation)
                    ? [(AgentDialogueToken.QuitReady, AgentDialogueButton.Quit)] : [], lastInfo)
            {
                BranchActions = (sources.AtConversationLocation?.Invoke(characterId, agent, atAgentLocation) ?? atAgentLocation)
                    ? branches.Select(branch => (PyValue)new PyTuple([new PyInt(-branch.MissionId),
                    new PyDict([new(new PyStr("ContentID"), new PyInt(branch.MissionId)),
                        new(new PyStr("Mission Title ID"), branch.NameId > 0 ? new PyInt(branch.NameId) : new PyStr(branch.NameEn)),
                        new(new PyStr("Mission Briefing ID"), PyNone.Instance),
                        new(new PyStr("Mission Keywords"), MissionViews.Keywords(agent, branch.NameEn))])])).ToArray() : [],
            };
        }
        if (mission?.State == AgentMissionState.Offered)
        {
            return new AgentDialogueReply(
                MissionMessage(mission.Content,
                    ClientMissionMessages.OfferedAgentSaysKey,
                    ClientMissionMessages.BriefingKey),
                [
                    (AgentDialogueToken.Accept, AgentDialogueButton.Accept),
                    (AgentDialogueToken.Decline, AgentDialogueButton.Decline),
                    (AgentDialogueToken.Defer, AgentDialogueButton.Defer),
                ],
                ActiveLastInfo());
        }
        if (mission?.State == AgentMissionState.Accepted)
        {
            var heldActions = new List<(long ActionId, int ButtonType)>();
            var remote = AllowsRemoteTurnIn(mission) &&
                !(sources.AtConversationLocation?.Invoke(characterId, agent, atAgentLocation) ?? atAgentLocation);
            var canAttemptTurnIn = sources.CourierTurnInStation?.Invoke(mission) is { } destination
                ? stationId == destination && sources.OnCourierTurnIn is not null
                : sources.OnMissionTurnIn is not null && (IsFetch(mission)
                    ? stationId > 0 && stationId == agent.BaseLocationId
                    : atAgentLocation || AllowsRemoteTurnIn(mission));
            if (actionResponse || canAttemptTurnIn)
                heldActions.Add((actionResponse ? AgentDialogueToken.Complete : AgentDialogueToken.CompleteReady,
                    remote ? AgentDialogueButton.CompleteRemotely : AgentDialogueButton.Complete));
            if (CanQuit(mission, atAgentLocation))
                heldActions.Add((actionResponse ? AgentDialogueToken.Quit : AgentDialogueToken.QuitReady, AgentDialogueButton.Quit));
            var message = mission.ObjectiveCompleted
                ? MissionMessage(mission.Content,
                    ClientMissionMessages.CompletedAgentSaysKey,
                    ClientMissionMessages.CompletedNextMissionAgentSaysKey,
                    ClientMissionMessages.InProgressAgentSaysKey,
                    ClientMissionMessages.AcceptedAgentSaysKey,
                    ClientMissionMessages.BriefingKey)
                : MissionMessage(mission.Content,
                    ClientMissionMessages.InProgressAgentSaysKey,
                    ClientMissionMessages.AcceptedAgentSaysKey,
                    ClientMissionMessages.BriefingKey);
            return new AgentDialogueReply(
                message,
                heldActions,
                ActiveLastInfo());
        }
        if (!standing.CanUse)
        {
            return agent.AgentTypeId == AgentAccessRule.ResearchAgentType
                ? new AgentDialogueReply(ResearchTooLow(), [], lastInfo)
                : new AgentDialogueReply(PlainText(TooLowStandingsText), [], lastInfo);
        }
        var offerable = await sources.PickOffer(agent, characterId, cancellationToken) is not null;
        IReadOnlyList<(long ActionId, int ButtonType)> actions = offerable ? [(AgentDialogueToken.Request, AgentDialogueButton.RequestMission)] : [];
        return new AgentDialogueReply(
            Greeting(null),
            [.. actions, .. await IdleActionsAsync(characterId, agent, standing, now, cancellationToken)],
            lastInfo);
    }


    private const string SkillsNotSufficientLabel = "UI/Agents/Research/CharacterSkillsNotSufficient";
    private const string TooLowRpmLabel = "UI/Agents/Research/TooLowRpm";
    private const string ResearchStartedLabel = "UI/Agents/Research/ResearchStarted";
    private const string ResearchCancelledLabel = "UI/Agents/Research/ResearchCancelled";
    private const string BoughtDatacoresLabel = "UI/Agents/Research/BoughtDatacores";
    private const string NotEnoughRpLabel = "UI/Agents/Research/NotEnoughRPForDatacores";
    private const string NotEnoughIskLabel = "UI/Agents/Research/NotEnoughISKForDatacores";
    private const string InvalidInputLabel = "UI/Agents/Research/DatacoreInvalidInput";
    private const string DatacorePriceLabel = "UI/Agents/Research/DatacorePrice";
    private const string DatacoresCaptionLabel = "UI/Agents/Research/Datacores";
    private const string SelectTypeTitleLabel = "UI/Agents/Research/SelectResearchTypeTitle";
    private const string SelectTypeMessageLabel = "UI/Agents/Research/SelectResearchTypeMessage";
    private const string SkillListingLabel = "UI/Agents/Research/SkillListing";
    private const string CancelQuestionLabel = "UI/Agents/Research/CancelResearchQuestion";
    private const string SureToCancelLabel = "UI/Agents/Research/SureToCancelResearch";
    private const string SureToCancelAndMissionLabel = "UI/Agents/Research/SureToCancelResearchAndMission";

    /// <summary>Start research (button 12): the refusals in the reference's order, then the field choice; the answer starts the project.</summary>
    private async ValueTask<AgentDialogueStep> StartResearchAsync(
        long characterId, AgentMissionAgentData agent, AccessReading standing, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var research = sources.Research!;
        if (!standing.CanUse) return Refusal(ResearchTooLowLabel);
        var science = await SkillAsync(characterId, ResearchRules.ScienceSkillTypeId, cancellationToken);
        if (science < ResearchRules.ScienceRequiredLevel) return Refusal(SkillsNotSufficientLabel);
        var fields = new List<AgentResearchField>();
        foreach (var field in research.FieldsFor(agent.AgentId))
        {
            if (ResearchRules.Qualifies(science, await SkillAsync(characterId, (int)field.SkillTypeId, cancellationToken), (int)agent.Level))
                fields.Add(field);
        }
        if (fields.Count == 0) return Refusal(SkillsNotSufficientLabel);
        var slots = ResearchRules.MaxConcurrentProjects(await SkillAsync(characterId, ResearchRules.ResearchProjectManagementSkillTypeId, cancellationToken));
        if ((await research.Projects.ReadAllAsync(characterId, cancellationToken)).Count >= slots) return Refusal(TooLowRpmLabel);

        var choices = fields.Select(field => (PyValue)new PyTuple(
            [new PyStr(SkillListingLabel), Dict(("skillID", new PyInt(field.SkillTypeId)), ("skillLevel", new PyInt(agent.Level)))])).ToArray();
        return new AgentDialogueStep(null, new AgentDialoguePrompt("SingleChoiceBox",
            [Label(SelectTypeTitleLabel), Label(SelectTypeMessageLabel), new PyList(choices), new PyInt(agent.AgentId)],
            EmptyDict(),
            async answer =>
            {
                var index = ChoiceIndex(answer);
                if (index is not { } chosen || chosen < 0 || chosen >= fields.Count)
                    return await AnswerAsync(characterId, agent, InvalidInputLabel, null, idle: true, cancellationToken);
                var field = fields[chosen];
                var negotiation = await SkillAsync(characterId, ResearchRules.NegotiationSkillTypeId, cancellationToken);
                var specialty = await SkillAsync(characterId, (int)field.SkillTypeId, cancellationToken);
                var effective = AgentAccessRule.EffectiveStanding(standing.Standings.Character, standing.FactionId,
                    skill => standing.Levels.GetValueOrDefault(skill));
                var perDay = ResearchRules.PointsPerDay(negotiation, effective, specialty, (int)agent.Level);
                try
                {
                    await research.Projects.StartAsync(new ResearchProject(characterId, agent.AgentId, field.SkillTypeId, sources.Now(), perDay, 0),
                        slots, cancellationToken);
                }
                catch (ResearchRefusedException)
                {
                    return await AnswerAsync(characterId, agent, TooLowRpmLabel, null, idle: true, cancellationToken);
                }
                return await AnswerAsync(characterId, agent, ResearchStartedLabel, null, idle: true, cancellationToken);
            }));
    }

    /// <summary>Cancel research (button 13): a YesNo, and a yes deletes the project (its points are lost) and quits an accepted mission.</summary>
    private async ValueTask<AgentDialogueStep> CancelResearchAsync(
        long characterId, AgentMissionAgentData agent, AgentMissionRecord? mission, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var research = sources.Research!;
        if (await research.Projects.ReadAsync(characterId, agent.AgentId, cancellationToken) is null)
            return await AnswerAsync(characterId, agent, InvalidInputLabel, null, idle: true, cancellationToken);
        var accepted = mission?.State == AgentMissionState.Accepted;
        return new AgentDialogueStep(null, new AgentDialoguePrompt("YesNo",
            [Label(CancelQuestionLabel), Label(accepted ? SureToCancelAndMissionLabel : SureToCancelLabel), new PyInt(agent.AgentId)],
            EmptyDict(),
            async answer =>
            {
                // The reference answers a no with the invalid-input line (researchDialogue.js planCancelResearch).
                if (answer is not PyBool { Value: true })
                    return await AnswerAsync(characterId, agent, InvalidInputLabel, null, idle: true, cancellationToken);
                if (accepted)
                {
                    try
                    {
                        await sources.Store.QuitAsync(characterId, agent.AgentId, now,
                            $"research-cancel:{characterId}:{agent.AgentId}:{now.ToUnixTimeMilliseconds()}", cancellationToken);
                        if (sources.OnQuit is { } onQuitResearch) await onQuitResearch(characterId, agent.AgentId, cancellationToken);
                    }
                    catch (AgentMissionRefusedException)
                    {
                        // the mission changed since it was read: the project is cancelled all the same
                    }
                }
                await research.Projects.CancelAsync(characterId, agent.AgentId, cancellationToken);
                return await AnswerAsync(characterId, agent, ResearchCancelledLabel, null, idle: true, cancellationToken);
            }));
    }

    /// <summary>Buy datacores (button 14): the affordable quantity is asked; the purchase is the port's (RP, ISK and the item in one transaction).</summary>
    private async ValueTask<AgentDialogueStep> BuyDatacoresAsync(
        long characterId, AgentMissionAgentData agent, DateTimeOffset now, long stationId, CancellationToken cancellationToken)
    {
        var research = sources.Research!;
        var project = await research.RefreshAsync(characterId, agent.AgentId, now, cancellationToken);
        var field = project is null ? null : research.FieldsFor(agent.AgentId).FirstOrDefault(candidate => candidate.SkillTypeId == project.SkillTypeId && candidate.DatacoreTypeId > 0);
        if (project is null || field is null)
            return await AnswerAsync(characterId, agent, InvalidInputLabel, null, idle: true, cancellationToken);
        var affordable = (long)Math.Floor(ResearchProjectStore.AccruedPoints(project, now) / ResearchRules.DatacoreResearchPoints);
        if (affordable < 1)
            return await AnswerAsync(characterId, agent, NotEnoughRpLabel,
                Dict(("datacoreTypeID", new PyInt(field.DatacoreTypeId)), ("rpAmount", new PyInt(ResearchRules.DatacoreResearchPoints))),
                idle: true, cancellationToken);

        return new AgentDialogueStep(null, new AgentDialoguePrompt("GetQuantity", [],
            Dict(
                ("maxvalue", new PyInt(affordable)),
                ("minvalue", new PyInt(1)),
                ("setvalue", new PyInt(affordable)),
                ("caption", Label(DatacoresCaptionLabel)),
                ("label", new PyTuple([new PyStr(DatacorePriceLabel), Dict(
                    ("datacoreTypeID", new PyInt(field.DatacoreTypeId)),
                    ("rpAmount", new PyInt(ResearchRules.DatacoreResearchPoints)),
                    ("iskAmount", new PyInt(ResearchRules.DatacoreIsk)))])),
                ("digits", new PyInt(0))),
            async answer =>
            {
                var quantity = Quantity(answer);
                if (quantity <= 0 || stationId <= 0)
                    return await AnswerAsync(characterId, agent, InvalidInputLabel, null, idle: true, cancellationToken);
                var purchase = await research.BuyDatacoresAsync(characterId, agent.AgentId, field.SkillTypeId, quantity, stationId, cancellationToken);
                var datacore = ("datacoreTypeID", (PyValue)new PyInt(field.DatacoreTypeId));
                return purchase.Refusal switch
                {
                    AgentDatacoreRefusal.None => await AnswerAsync(characterId, agent, BoughtDatacoresLabel, null, idle: true, cancellationToken),
                    AgentDatacoreRefusal.NotEnoughRp => await AnswerAsync(characterId, agent, NotEnoughRpLabel,
                        Dict(datacore, ("rpAmount", new PyInt(ResearchRules.DatacoreResearchPoints))), idle: true, cancellationToken),
                    AgentDatacoreRefusal.NotEnoughIsk => await AnswerAsync(characterId, agent, NotEnoughIskLabel,
                        Dict(datacore, ("iskAmount", new PyInt(ResearchRules.DatacoreIsk))), idle: true, cancellationToken),
                    _ => await AnswerAsync(characterId, agent, InvalidInputLabel, null, idle: true, cancellationToken),
                };
            }));
    }


    private async ValueTask<IReadOnlyList<(long ActionId, int ButtonType)>> ResearchIdleActionsAsync(
        long characterId, AgentMissionAgentData agent, CancellationToken cancellationToken)
    {
        if (agent.AgentTypeId != AgentAccessRule.ResearchAgentType || sources.Research is not { } research) return [];
        return await research.Projects.ReadAsync(characterId, agent.AgentId, cancellationToken) is null
            ? [(AgentDialogueToken.StartResearch, AgentDialogueButton.StartResearch)]
            : [(AgentDialogueToken.BuyDatacores, AgentDialogueButton.BuyDatacores), (AgentDialogueToken.CancelResearch, AgentDialogueButton.CancelResearch)];
    }


    private const string LocateCaption = "Locate a pilot";
    private const string LocateLabel = "Enter the name of the pilot to locate.";
    private const string LocateUnavailableText = "This locator cannot find that pilot right now.";
    private const string LocateNotFoundText = "No pilot by that name could be found.";
    private const string LocateDoneText = "The result has been sent to you.";
    private const string LocateNoFundsText = "You cannot pay the locate fee.";

    /// <summary>Locate (button 15): the name is asked; a found, online, reachable pilot is offered with the fee (accept 16, reject 17).</summary>
    private async ValueTask<AgentDialogueStep> LocateAskAsync(
        long characterId, AgentMissionAgentData agent, AccessReading standing, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var locator = sources.Locator!;
        if (!LocatorUsable(agent, standing) || await LocatorCoolingAsync(characterId, agent, now, cancellationToken))
            return Say(LocateUnavailableText, await IdleActionsAsync(characterId, agent, standing, now, cancellationToken));
        return new AgentDialogueStep(null, new AgentDialoguePrompt("RemoteNamePopup",
            [new PyStr(LocateCaption), new PyStr(LocateLabel), new PyInt(agent.AgentId)],
            EmptyDict(),
            async answer =>
            {
                var name = (JsSemantics.StringValue(answer) ?? "").Trim();
                var idle = await IdleActionsAsync(characterId, agent, standing, now, cancellationToken);
                if (name.Length == 0 || await locator.FindCharacterAsync(name, cancellationToken) is not { } target)
                    return Say(LocateNotFoundText, idle);
                if (await LocateQuoteAsync(agent, target, cancellationToken) is not { } quote)
                    return Say(LocateUnavailableText, idle);
                await locator.Locates.SetTargetAsync(characterId, agent.AgentId, target, cancellationToken);
                return Say($"Locate {name} for {quote.Fee:N0} ISK?",
                    [(AgentDialogueButton.LocateAccept, AgentDialogueButton.LocateAccept), (AgentDialogueButton.LocateReject, AgentDialogueButton.LocateReject)]);
            }));
    }

    /// <summary>Accept (button 16): the fee is charged and the result sent in one transaction; a pilot who cannot pay gets nothing.</summary>
    private async ValueTask<AgentDialogueStep> LocateAcceptAsync(
        long characterId, AgentMissionAgentData agent, AccessReading standing, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var locator = sources.Locator!;
        var idle = await IdleActionsAsync(characterId, agent, standing, now, cancellationToken);
        var open = await locator.Locates.ReadAsync(characterId, agent.AgentId, cancellationToken);
        if (open?.TargetCharacterId is not { } target || !LocatorUsable(agent, standing) || await LocatorCoolingAsync(characterId, agent, now, cancellationToken))
            return Say(LocateUnavailableText, idle);
        if (await LocateQuoteAsync(agent, target, cancellationToken) is not { } quote)
        {
            await locator.Locates.SetTargetAsync(characterId, agent.AgentId, null, cancellationToken);
            return Say(LocateUnavailableText, idle);
        }
        var delivered = await locator.DeliverAsync(characterId, agent.AgentId, target, quote.Fee,
            LocatorRules.CooldownMinutesFor((int)agent.Level), LocateResult(target, agent, quote), cancellationToken);
        return delivered switch
        {
            LocateDeliveryResult.Delivered => Say(LocateDoneText,
                await IdleActionsAsync(characterId, agent, standing, now, cancellationToken)),
            LocateDeliveryResult.InsufficientFunds => Say(LocateNoFundsText, idle),
            _ => Say(LocateUnavailableText, await IdleActionsAsync(characterId, agent, standing, now, cancellationToken)),
        };
    }

    /// <summary>


    /// </summary>
    private static System.Text.Json.Nodes.JsonObject LocateResult(long targetCharacterId, AgentMissionAgentData agent, LocateQuote quote)
    {
        var agentLocation = new System.Text.Json.Nodes.JsonObject { ["5"] = agent.SolarSystemId };
        if (agent.StationId is > 0) agentLocation["15"] = agent.StationId;
        var targetLocation = new System.Text.Json.Nodes.JsonObject
        {
            ["3"] = quote.Place.RegionId, ["4"] = quote.Place.ConstellationId, ["5"] = quote.Location.SolarSystemId,
        };
        if (quote.Location.StationId > 0) targetLocation["15"] = quote.Location.StationId;
        return new System.Text.Json.Nodes.JsonObject
        {
            ["characterID"] = targetCharacterId,
            ["messageIndex"] = 0,
            ["agentLocation"] = agentLocation,
            ["targetLocation"] = targetLocation,
        };
    }


    private async ValueTask<LocateQuote?> LocateQuoteAsync(AgentMissionAgentData agent, long targetCharacterId, CancellationToken cancellationToken)
    {
        var locator = sources.Locator!;
        if (await locator.TargetAsync(targetCharacterId, cancellationToken) is not { } location || LocatorRules.IsWormhole(location.SolarSystemId)) return null;
        if (agent.SolarSystemId is not { } agentSystem || await locator.PlaceAsync(agentSystem, cancellationToken) is not { } agentPlace) return null;
        if (await locator.PlaceAsync(location.SolarSystemId, cancellationToken) is not { } targetPlace) return null;
        var distance = LocatorRules.Classify(agentSystem, agentPlace.ConstellationId, agentPlace.RegionId,
            location.SolarSystemId, targetPlace.ConstellationId, targetPlace.RegionId);
        return LocatorRules.Fee((int)agent.Level, distance) is { } fee ? new LocateQuote(fee, location, targetPlace) : null;
    }

    private sealed record LocateQuote(long Fee, LocateTarget Location, LocatePlace Place);

    private static bool LocatorUsable(AgentMissionAgentData agent, AccessReading standing) =>
        standing.CanUse && (LocatorRules.RequiredStandingFor((int)agent.Level) is not { } required ||
            AgentAccessRule.EffectiveStanding(standing.Standings.Character, standing.FactionId, skill => standing.Levels.GetValueOrDefault(skill)) >= required);

    private async ValueTask<bool> LocatorCoolingAsync(long characterId, AgentMissionAgentData agent, DateTimeOffset now, CancellationToken cancellationToken) =>
        await sources.Locator!.Locates.ReadAsync(characterId, agent.AgentId, cancellationToken) is { LocatedAt: { } last } &&
        now < last.AddMinutes(LocatorRules.CooldownMinutesFor((int)agent.Level));


    private async ValueTask<IReadOnlyList<(long ActionId, int ButtonType)>> IdleActionsAsync(
        long characterId, AgentMissionAgentData agent, AccessReading standing, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var research = await ResearchIdleActionsAsync(characterId, agent, cancellationToken);
        if (!agent.IsLocatorAgent || sources.Locator is null) return research;
        var open = await sources.Locator.Locates.ReadAsync(characterId, agent.AgentId, cancellationToken);
        if (open?.TargetCharacterId is not null)
            return [.. research, (AgentDialogueButton.LocateAccept, AgentDialogueButton.LocateAccept), (AgentDialogueButton.LocateReject, AgentDialogueButton.LocateReject)];
        return LocatorUsable(agent, standing) && !await LocatorCoolingAsync(characterId, agent, now, cancellationToken)
            ? [.. research, (AgentDialogueButton.LocateCharacter, AgentDialogueButton.LocateCharacter)]
            : research;
    }

    private static AgentDialogueStep Say(string text, IReadOnlyList<(long ActionId, int ButtonType)> actions) =>
        AgentDialogueStep.Of(new AgentDialogueReply(PlainText(text), actions, LastInfo()));


    private async ValueTask<AgentDialogueStep> AnswerAsync(
        long characterId, AgentMissionAgentData agent, string label, PyDict? kwargs, bool idle, CancellationToken cancellationToken) =>
        AgentDialogueStep.Of(new AgentDialogueReply(
            new PyTuple([new PyTuple([new PyStr(label), kwargs ?? EmptyDict()]), PyNone.Instance]),
            idle ? await ResearchIdleActionsAsync(characterId, agent, cancellationToken) : [],
            LastInfo()));


    private static AgentDialogueStep Refusal(string label, PyDict? kwargs = null) => AgentDialogueStep.Of(new AgentDialogueReply(
        new PyTuple([new PyTuple([new PyStr(label), kwargs ?? EmptyDict()]), PyNone.Instance]), [], LastInfo()));

    private static PyTuple Label(string label) => new([new PyStr(label), EmptyDict()]);

    private PyValue MissionMessage(AgentMissionContent content, params string[] keys)
    {
        if (sources.ReadMissionMessageId is { } readMessageId)
        {
            foreach (var key in keys)
            {
                if (readMessageId(content.MissionId, key) is > 0 and var messageId)
                    return new PyTuple([new PyInt(messageId), new PyInt(content.MissionId)]);
            }
        }
        return Greeting(content.MissionId);
    }

    private static PyDict Dict(params (string Key, PyValue Value)[] entries) => new(entries
        .Select(entry => new KeyValuePair<PyValue, PyValue>(new PyStr(entry.Key), entry.Value)).ToList());

    private async ValueTask<int> SkillAsync(long characterId, int skillTypeId, CancellationToken cancellationToken) =>
        await sources.ReadSkillLevel(characterId, skillTypeId, cancellationToken);


    private static int? ChoiceIndex(PyValue? answer) => answer is PyTuple { Items.Count: >= 2 } tuple &&
        tuple.Items[0] is PyBool { Value: true } &&
        JsSemantics.StringValue(tuple.Items[1]) is { } selection &&
        System.Text.RegularExpressions.Regex.Match(selection, "^radioboxOption(\\d+)Selected$") is { Success: true } match
            ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) - 1
            : null;

    /// <summary>The quantity a GetQuantity answer carries, or 0 when it was cancelled.</summary>
    private static long Quantity(PyValue? answer) => answer switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        PyReal real => (long)real.Value,
        _ => 0,
    };

    private static int? ButtonOfArgument(PyValue? action) => action switch
    {
        null or PyNone => null,
        PyInt integer => AgentDialogueToken.ButtonOf(integer.Value) is { } button ? button : null,
        PyLong longValue => AgentDialogueToken.ButtonOf(longValue.Value) is { } button ? button : null,
        _ => null,
    };

    private async ValueTask<AccessReading> ReadAccessAsync(long characterId, AgentMissionAgentData agent, CancellationToken cancellationToken)
    {
        if (AgentAccessRule.AllowsWithoutStandings(agent.Level, agent.AgentTypeId) &&
            (!agent.IsLocatorAgent || sources.Locator is null || LocatorRules.RequiredStandingFor((int)agent.Level) is null))
            return UnconditionalAccess;

        var factionId = sources.FactionOfCorporation(agent.CorporationId);
        var standings = await sources.ReadStandings(characterId, agent.AgentId, agent.CorporationId, factionId, cancellationToken);
        var skillIds = AgentAccessRule.BonusSkills(standings, factionId);
        IReadOnlyDictionary<int, int> levels;
        if (sources.ReadAccessSkillLevels is { } read)
        {
            levels = await read(characterId, skillIds, cancellationToken);
        }
        else
        {
            var trained = new Dictionary<int, int>(skillIds.Length);
            foreach (var skill in skillIds)
                trained[skill] = await sources.ReadSkillLevel(characterId, skill, cancellationToken);
            levels = trained;
        }
        var canUse = AgentAccessRule.CanUse(agent.Level, agent.AgentTypeId, standings, factionId, skill => levels.GetValueOrDefault(skill));
        return new AccessReading(canUse, standings, factionId, levels);
    }

    private sealed record AccessReading(bool CanUse, AgentStandings Standings, long FactionId, IReadOnlyDictionary<int, int> Levels);

    private static PyValue Greeting(long? contentId) => new PyTuple(
    [
        new PyTuple([new PyStr(GreetingLabel), EmptyDict()]),
        contentId is > 0 and var id ? new PyInt(id) : PyNone.Instance,
    ]);

    private static PyValue PlainText(string text) => new PyTuple([new PyStr(text), PyNone.Instance]);

    private static PyValue ResearchTooLow() => new PyTuple([new PyTuple([new PyStr(ResearchTooLowLabel), EmptyDict()]), PyNone.Instance]);

    private static PyDict EmptyDict() => new(new List<KeyValuePair<PyValue, PyValue>>());


    private static PyValue Flag(bool? value) => value switch
    {
        true => PyBool.True,
        false => PyBool.False,
        null => PyNone.Instance,
    };

    internal static AgentDialogueReply Unavailable() =>
        new(Py.Tuple(new PyStr("This agent is unavailable right now."), PyNone.Instance), [], LastInfo());

    private static PyDict ActiveLastInfo() => LastInfo(quit: false, declined: false, completed: false);

    private static PyDict LastInfo(bool? quit = null, bool? declined = null, bool? completed = null, long loyaltyPoints = 0) => new(
    [
        new KeyValuePair<PyValue, PyValue>(new PyStr("missionCompleted"), Flag(completed)),
        new KeyValuePair<PyValue, PyValue>(new PyStr("missionQuit"), Flag(quit)),
        new KeyValuePair<PyValue, PyValue>(new PyStr("missionCantReplay"), PyNone.Instance),
        new KeyValuePair<PyValue, PyValue>(new PyStr("loyaltyPoints"), Py.Number(loyaltyPoints)),
        new KeyValuePair<PyValue, PyValue>(new PyStr("missionDeclined"), Flag(declined)),
    ]);
}
