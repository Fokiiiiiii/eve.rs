using Eve.Macho;
using Eve.Marshal;
using System.Runtime.CompilerServices;

namespace Eve.Services;

/// <summary>
/// Routes decoded MachoNet packets after the handshake: calls to services, pings, and notifications
/// about bound objects. Behaves like the reference server's PacketDispatcher, whose recorded packets
/// the tests replay byte for byte.
/// </summary>
public sealed class PacketDispatcher
{
    private const string ReleaseMethod = "ClientHasReleasedTheseObjects";
    private const string ServiceNotFoundClass = "eveexceptions.ServiceNotFound";
    private const string AttributeErrorClass = "exceptions.AttributeError";
    private const string ReleaseKey = "OID-";

    private readonly ServiceRegistry _registry;
    private readonly Func<long> _nowUnixMs;
    private readonly ConditionalWeakTable<ClientSession, ExpensiveRpcBudget> _expensiveBudgets = new();
    private readonly ConditionalWeakTable<ClientSession, ExpensiveRpcBudget> _inventoryBudgets = new();
    private readonly ConditionalWeakTable<ClientSession, ExpensiveRpcBudget> _industryBudgets = new();
    private readonly ConditionalWeakTable<ClientSession, ExpensiveRpcBudget> _marketBudgets = new();
    private readonly ConditionalWeakTable<ClientSession, ExpensiveRpcBudget> _corpStationBudgets = new();
    private readonly ConditionalWeakTable<ClientSession, ExpensiveRpcBudget> _dogmaBudgets = new();
    private readonly ConditionalWeakTable<ClientSession, ExpensiveRpcBudget> _stationBudgets = new();
    private readonly ConditionalWeakTable<ClientSession, ExpensiveRpcBudget> _corporationBudgets = new();
    private readonly ConditionalWeakTable<ClientSession, ExpensiveRpcBudget> _contractBudgets = new();

    public PacketDispatcher(ServiceRegistry registry, Func<long>? nowUnixMs = null)
    {
        _registry = registry;
        _nowUnixMs = nowUnixMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>Called with a problem worth logging (a failed handler, an unroutable call; an unroutable name is told once).</summary>
    public Action<string, Exception?>? OnProblem { get; set; }

    // a client chooses these names, so no more than this many are kept
    private const int MaxUnroutableNames = 1_000;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _unroutable = new(StringComparer.Ordinal);

    private void ReportUnroutable(string problem)
    {
        if (OnProblem is { } report && problem.Length <= 200 && _unroutable.Count < MaxUnroutableNames && _unroutable.TryAdd(problem, 0))
            report(problem, null);
    }

    /// <summary>Translates expected refusals from game domains owned by the host.</summary>
    public Func<Exception, MachoError?>? MapDomainException { get; init; }

    /// <summary>
    /// An unknown service, an unknown method and a call with no service are answered with the Macho error the V24.01
    /// server sends for them (a wrapped <c>ServiceNotFound</c> or <c>AttributeError</c>), which the client raises at
    /// its call site; a None result would be read as the call's answer (the client dies on <c>None.level</c>).
    /// A handler that throws an exception other than a user error is answered with the V24.01 server's wrapped
    /// <c>RuntimeError</c> carrying an error ID; the host logs the exception under that ID. Strict mode (EVE_STRICT_RPC=1)
    /// also names the failure in the error text and logs the call's arguments and the stack trace.
    /// </summary>
    public bool StrictRpc { get; init; }

    /// <summary>Makes the call to the service; null calls it directly. The host sets it when mods filter calls.</summary>
    public Func<IService, ServiceCall, ValueTask<PyValue>>? Invoker { get; init; }

    /// <summary>Releases bound objects owned by a session which has disconnected.</summary>
    public Task<int> ReleaseSessionBoundObjectsAsync(ClientSession session, CancellationToken cancellationToken = default) =>
        _registry.ReleaseSessionBoundObjectsAsync(session, cancellationToken);

    /// <summary>Weighted work units available to one session during a rolling minute.</summary>
    public int MaxExpensiveRpcUnitsPerMinute { get; init; } = 6_000;

    /// <summary>Weighted industry job work units available to one session during a rolling minute.</summary>
    public int MaxIndustryRpcUnitsPerMinute { get; init; } = 6_000;

    /// <summary>Weighted market work units available to one session during a rolling minute.</summary>
    public int MaxMarketRpcUnitsPerMinute { get; init; } = 6_000;

    /// <summary>
    /// Handles one decoded packet from <paramref name="session"/>. Returns whether it was handled;
    /// responses go out through the session's sink.
    /// </summary>
    public async Task<bool> DispatchAsync(PyValue raw, ClientSession session, CancellationToken ct = default)
    {
        var packet = MachoPacket.Decode(raw);
        if (packet is null)
        {
            return false;
        }
        switch (packet.Type)
        {
            case MachoMessage.CallReq:
                await session.WaitForLocationChangeAsync(ct);
                return await HandleCallRequestAsync(packet, session, ct);
            case MachoMessage.CallRsp:
                // The client's answer to a call the server made (SendClientCall); any other answer has no waiter.
                session.CompleteClientCall(JsSemantics.IsNumber(packet.CallId) ? (long)JsSemantics.NumberValue(packet.CallId) : 0, ClientAnswer(packet));
                return true;
            case MachoMessage.PingRsp:
            case MachoMessage.SessionChangeNotification:
            case MachoMessage.ErrorResponse:
                return true;
            case MachoMessage.Notification:
                await HandleNotificationAsync(packet, session, ct).ConfigureAwait(false);
                return true;
            case MachoMessage.PingReq:
                session.Send(ResponseBuilder.PingResponse(packet, _nowUnixMs()));
                return true;
            default:
                return false;
        }
    }

    // ── calls ───────────────────────────────────────────────────────────────

    private async Task<bool> HandleCallRequestAsync(MachoPacket packet, ClientSession session, CancellationToken ct)
    {
        var serviceName = packet.Service;
        var call = CallRequest.Decode(packet.Payload);
        if (call is null)
        {
            SendError(packet, MachoErrors.UserError("UnMachoDestination", ("what", new PyStr("Invalid call request."))), session, serviceName);
            return true;
        }

        // A bound-object call names its object in the call body, not in the address.
        if (string.IsNullOrEmpty(serviceName) && JsSemantics.Truthy(call.RemoteObject))
        {
            serviceName = BoundObjects.ExtractName(call.RemoteObject) ?? serviceName;
        }

        // EVE_TRACE_RPC=1 traces unhandled calls; =full adds the argument and result trees to every call.
        var traceMode = Environment.GetEnvironmentVariable("EVE_TRACE_RPC");
        var traceRpc = traceMode is "1" or "full";
        var traceFull = traceMode == "full";

        if (string.IsNullOrEmpty(serviceName))
        {
            if (traceRpc)
                Console.Error.WriteLine($"[rpc-trace] unhandled session={session.SessionId} service=<none> method={call.Method} reason=missing-service-address");
            if (StrictRpc)
                LogStrictFailure(session, null, call, "unknown service", "the call names no service");
            SendError(packet, MachoErrors.UserError("UnMachoDestination", ("what", new PyStr("The call has no destination."))), session, null);
            return true;
        }

        var service = _registry.Lookup(serviceName, session);
        var traceLogin = string.Equals(
            Environment.GetEnvironmentVariable("EVE_TRACE_LOGIN"), "1", StringComparison.Ordinal);
        var trace = traceRpc || traceLogin;
        var traceLabel = traceRpc ? "rpc-trace" : "login-trace";
        if (trace)
        {
            Console.Error.WriteLine(
                $"[{traceLabel}] request session={session.SessionId} service={service?.Name ?? serviceName} " +
                $"method={call.Method} args={call.Args.Count} bound={call.RemoteObject is not null}" +
                (traceFull ? $" values={RpcDiagnostics.Args(call.Args)}" : ""));
        }
        if (service is null)
        {
            if (serviceName.StartsWith(BoundObjects.OidPrefix, StringComparison.Ordinal))
            {
                if (traceRpc)
                    Console.Error.WriteLine($"[rpc-trace] unhandled session={session.SessionId} service={serviceName} method={call.Method} reason=released-bound-object");
                if (StrictRpc)
                    Console.Error.WriteLine($"[strict-rpc] unregistered bound object {serviceName}.{call.Method} session={session.SessionId}: answered UnMachoDestination");
                // A released bound object. Answering None would be read as the call's result (a colony
                // that dies on None.level); UnMachoDestination makes the client unresolve, rebind and
                // retry once.
                SendError(packet, MachoErrors.UserError("UnMachoDestination", ("what", new PyStr($"The specified object ({serviceName}) is not a member of this session."))), session, serviceName);
                return true;
            }
            if (StrictRpc)
                LogStrictFailure(session, serviceName, call, "unknown service", serviceName);
            else
            {
                if (traceRpc)
                    Console.Error.WriteLine($"[rpc-trace] unhandled session={session.SessionId} service={serviceName} method={call.Method} reason=service-not-registered");
                ReportUnroutable($"unknown service {serviceName} (method {call.Method})");
            }
            // The V24.01 server's answer to an unknown service: ServiceNotFound, wrapped (machoNetTransport.SessionCall).
            SendError(packet, MachoErrors.Wrapped(ServiceNotFoundClass, [new PyStr(serviceName)]), session, serviceName);
            return true;
        }

        if (!service.HasMethod(call.Method))
        {
            if (traceRpc)
                Console.Error.WriteLine($"[rpc-trace] unhandled session={session.SessionId} service={service.Name} method={call.Method} reason=method-not-registered");
            if (StrictRpc)
                LogStrictFailure(session, service.Name, call, "unknown method", $"{service.Name}.{call.Method}");
            else
                ReportUnroutable($"unknown method {service.Name}.{call.Method}");
            // The V24.01 server's answer to a method it does not export: the AttributeError of getattr, wrapped
            // (ObjectCallGPCS.ObjectCall, then ExceptionWrapper.CallUp).
            SendError(packet, MachoErrors.Wrapped(AttributeErrorClass,
                [new PyStr($"'{service.Name}' object has no attribute '{call.Method}'")]), session, service.Name);
            return true;
        }

        var cost = ExpensiveRpcCost(service.Name, call.Method, call.Args);
        if (call.Method == "MachoBindObject" && call.Args.Count > 1 &&
            NestedBoundMethod(call.Args[1]) is { } nestedMethod)
            cost = Math.Max(cost, ExpensiveRpcCost(service.Name, nestedMethod));
        var (budgetGroup, budget) = service.Name switch
        {
            "invbroker" => ("inventory", _inventoryBudgets),
            "industryManager" => ("industry", _industryBudgets),
            "marketProxy" => ("market", _marketBudgets),
            "corpStationMgr" => ("corpStation", _corpStationBudgets),
            "corpRegistry" or "corporation" => ("corporation", _corporationBudgets),
            "contractProxy" => ("contract", _contractBudgets),
            "dogmaIM" => ("dogma", _dogmaBudgets),
            "station" or "stationSvc" => ("station", _stationBudgets),
            _ => ("shared", _expensiveBudgets),
        };
        var budgetLimit = service.Name switch
        {
            "industryManager" => MaxIndustryRpcUnitsPerMinute,
            "marketProxy" => MaxMarketRpcUnitsPerMinute,
            _ => MaxExpensiveRpcUnitsPerMinute,
        };
        if (budgetLimit != 0 && cost > 0 && !budget.GetValue(session, _ => new ExpensiveRpcBudget())
                .TryConsume(_nowUnixMs(), cost, budgetLimit, out var used))
        {
            Console.Error.WriteLine($"[rpc-budget] refused service={service.Name} method={call.Method} cost={cost} group={budgetGroup} used={used} limit={budgetLimit}");
            SendError(packet, MachoErrors.UserError("ThrottleGeneric"), session, serviceName);
            return true;
        }

        var previousBoundObjectId = session.CurrentBoundObjectId;
        try
        {
            session.CurrentBoundObjectId = serviceName.StartsWith(BoundObjects.OidPrefix, StringComparison.Ordinal) ? serviceName : null;
            var request = new ServiceCall
            {
                Method = call.Method,
                Args = WideIntegers.Narrow(call.Args),
                Kwargs = WideIntegers.Narrow(ApplicationKwargs(call.Kwargs)),
                Session = session,
                CallId = packet.CallId,
                BoundObjectId = session.CurrentBoundObjectId,
                BoundObjectParameters = session.CurrentBoundObjectId is { } oid
                    ? _registry.GetBoundObjectParams(oid)
                    : null,
                Cancellation = ct,
            };
            var result = Invoker is { } invoker ? await invoker(service, request) : await service.CallAsync(request);
            if (trace)
            {
                Console.Error.WriteLine(
                    $"[{traceLabel}] response session={session.SessionId} service={service.Name} " +
                    $"method={call.Method} result={result.GetType().Name}" +
                    (traceFull ? $" tree={RpcDiagnostics.Describe(result)}" : ""));
            }

            if (result is PyDeferred deferred)
            {
                await deferred.Start(new DeferredContext(
                    packet, session, service.Name, reply =>
                    {
                        if (traceRpc)
                            Console.Error.WriteLine($"[rpc-trace] deferred-response session={session.SessionId} service={service.Name} method={call.Method} result={reply.GetType().Name}");
                        SendCallResponse(packet, reply, session, service.Name);
                    }, () => SendProvisional(packet, session, service.Name)));
                return true;
            }

            RegisterBoundObjects(
                result,
                service,
                session,
                call.Method == "MachoBindObject" && call.Args.Count > 0 ? call.Args[0] : null);
            SendCallResponse(packet, result, session, service.Name);
            session.RunAfterResponse(error =>
            {
                var message = $"{service.Name}.{call.Method}: after-response callback failed ({error.GetType().Name}: {error.Message})";
                try
                {
                    if (OnProblem is { } onProblem)
                        onProblem(message, error);
                    else
                        Console.Error.WriteLine(message);
                }
                catch (Exception loggingError)
                {
                    Console.Error.WriteLine($"{message}; reporting failed ({loggingError.GetType().Name})");
                }
            });
            return true;
        }
        catch (MachoWrappedException wrapped)
        {
            session.DropAfterResponse();
            if (traceRpc)
                Console.Error.WriteLine($"[rpc-trace] error session={session.SessionId} service={service.Name} method={call.Method} class={wrapped.Error.ClassName}");
            if (!wrapped.Error.IsUserError)
            {
                OnProblem?.Invoke($"{service.Name}.{call.Method}: wrapped exception {wrapped.Error.ClassName}", wrapped);
            }
            SendError(packet, wrapped.Error, session, service.Name, call.Method);
            return true;
        }
        catch (RpcFailureWithReplyException failure)
        {
            session.DropAfterResponse();
            var error = failure.InnerException ?? failure;
            if (trace)
            {
                Console.Error.WriteLine(
                    $"[{traceLabel}] exception session={session.SessionId} service={service.Name} " +
                    $"method={call.Method} error={error.GetType().Name}");
            }
            _ = ReportUnexpectedFailure(session, service.Name, call, error);
            SendError(packet, MachoErrors.CustomNotify(failure.Reply), session, service.Name);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (trace)
            {
                Console.Error.WriteLine(
                    $"[{traceLabel}] exception session={session.SessionId} service={service.Name} " +
                    $"method={call.Method} error={ex.GetType().Name}");
            }
            session.DropAfterResponse();
            if (service is IServiceExceptionMapper mapper && mapper.MapException(ex) is { } mappedError)
            {
                OnProblem?.Invoke($"{service.Name}.{call.Method}: {ex.GetType().Name}: {ex.Message}", ex);
                SendError(packet, mappedError, session, service.Name, call.Method);
                return true;
            }
            if (ex is RpcArgumentException)
            {
                _ = ReportUnexpectedFailure(session, service.Name, call, ex);
                SendError(packet, MachoErrors.SmallFailureNotice(), session, service.Name);
                return true;
            }
            if (MapDomainException?.Invoke(ex) is { } refusal)
            {
                SendError(packet, refusal, session, service.Name, call.Method);
                return true;
            }
            // ExceptionWrapper.CallUp reports the correlation ID and keeps the exception details in server logs.
            var errorId = ReportUnexpectedFailure(session, service.Name, call, ex);
            SendError(packet, MachoErrors.UnexpectedFailure(errorId, $"{service.Name}.{call.Method}"), session, service.Name);
            return true;
        }
        finally
        {
            session.CurrentBoundObjectId = previousBoundObjectId;
        }
    }

    /// <summary>
    /// Strict mode: answers the call with a Macho error that names the failure and a correlation id, and logs the
    /// failure with the call's arguments (and the exception's stack trace, when there is one) to stderr.
    /// </summary>
    private static PyValue ApplicationKwargs(PyValue kwargs)
    {
        if (kwargs is not PyDict dict)
            return kwargs;
        var entries = dict.Entries
            .Where(entry => JsSemantics.StringValue(entry.Key) != "machoVersion")
            .ToArray();
        return entries.Length == dict.Entries.Count
            ? kwargs
            : entries.Length == 0 ? PyNone.Instance : new PyDict(entries);
    }

    private static int ExpensiveRpcCost(string service, string method, IReadOnlyList<PyValue>? args = null)
    {
        if (method == "GetAllInfo")
            return 10;
        if (service == "config" && method is
            "GetMultiOwnersEx" or "GetMultiCorpTickerNamesEx" or "GetMultiAllianceShortNamesEx" or "GetMultiLocationsEx")
        {
            // Recordset sends uncapped batches; charge by requested rows with a bounded cost.
            var count = args is { Count: > 0 } ? args[0] switch
            {
                PyList list => list.Items.Count,
                PyTuple tuple => tuple.Items.Count,
                _ => 0,
            } : 0;
            return Math.Max(1, (Math.Min(count, 10_000) + 99) / 100);
        }
        if (service == "marketProxy" && method is
            "GetOrders" or "GetStationAsks" or "GetSystemAsks" or "GetRegionBest" or
            "GetMarketOrderHistory" or "GetOldPriceHistory" or "GetNewPriceHistory" or
            "GetCharOrders" or "GetCorporationOrders" or "GetCharEscrow" or
            "GetPlexOrders" or "GetPlexBest" or "GetPlexHistory" or
            "GetPlexOldPriceHistory" or "GetPlexNewPriceHistory" or "CharGetTransactions" or
            "CorpGetTransactions" or "BuyMultipleItems" or "PlaceMultiSellOrder" or
            "GetHistoryForManyTypeIDs")
            return 10;
        if (service == "corporationSvc" && method is "GetEmploymentRecord" or "GetEmployementRecordAndCharacterTransfers" or "GetMyCorporationInfo" or "GetMedalsReceived" or "GetAllCorpMedals" or "GetRecipientsOfMedal" or "SetMedalStatus" or "GiveMedalToCharacters")
            return 10;
        if (service == "corpmgr" && method is "GetPublicInfo" or "GetCorporations" or "GetCorporationIDForCharacter")
            return 10;
        if (service == "mutualWarInviteMgr")
            return 10;
        if (service == "posMgr" && method is "GetControlTowers" or "UnanchorStructure")
            return 10;
        if (service == "vaultManager" && method == "get_account_balance")
            return 10;
        if (service == "charUnboundMgr" && method is
            "GetCharacterInfo" or "GetCharacterSelectionData" or "CreateCharacterWithDoll" or
            "UpdateCharacterGender" or "UpdateCharacterBloodline" or "SelectCharacterID" or
            "CancelCharacterDeletePrepare" or "PrepareCharacterForDelete" or "DeleteCharacter")
            return 10;
        if (service == "charUnboundMgr" && method is "GetValidRandomName" or "ValidateNameEx")
            return 1;
        if (service == "storeManager" && method == "buy_offer" || service == "FastCheckoutService" && method == "BuyOffer")
            return 10;
        if (service == "repairSvc" && method is "GetRepairQuotes" or "RepairItemsInStation")
            return 10;
        if (service == "ownerGroupManager")
            return 10;
        if (service == "mailMgr" && method is "SyncMail" or "GetMailHeaders" or "GetBody" or "MarkAsRead" or "SendMail" or "PokePlayerAboutChatMsgGm")
            return 10;
        if (service == "mailingListsMgr")
            return 10;
        if (service == "contractProxy")
            return 10;
        if (service == "insuranceSvc" && method == "GetContracts")
            return 10;
        if (service == "kiringMgr" && method is "PerformKiringServerSideAuthenticationFromCode" or "GetSAuthAid" or "PlaceKiringOrder")
            return 10;
        if (service == "eventLog" && method == "LogClientStats")
            return 1;
        if (service == "alert" && method == "SendClientStackTraceAlert")
            return 1;
        if (service == "ProjectDiscovery")
            return 1;
        if (service == "bannedwords")
            return method == "fetch_regexes" ? 1 : 10;
        if (service == "air_npe" && method is "is_air_npe_enabled" or "get_air_npe_state")
            return 1;
        if (service == "air_npe" && method == "skip_air_npe")
            return 10;
        if (service == "authentication" && method == "AmUnderage")
            return 10;
        if (service == "authentication" && method is "AccruedTime" or "SetLanguageID")
            return 1;
        if (service == "infoGatheringMgr" && method == "GetStateAndConfig")
            return 1;
        if (service == "infoGatheringMgr" && method == "LogInfoEventsFromClient")
            return 10;
        if (service == "browserLockdownSvc")
            return 1;
        if (service == "cache" && method == "GetServerVersionAndBuild")
            return 1;
        if (service == "custom_agency_provider" && method == "get_content_data")
            return 1;
        if (service == "custom_agency_provider" && method == "warp_to_content")
            return 10;
        if (service == "communityTrackMgr" && method is "get_instance_attributes_public" or "change_qa_mode")
            return 1;
        if (service == "subscriptionMgr" && method is "GetSubscriptionStatus" or "GetSubscriptionInfo" or "GetSubscriptionTime" or "GetCloneGrade")
            return 1;
        if (service == "loginRewardFacilities" && method == "get_my_clone_grade")
            return 1;
        if (service == "dungeonExplorationMgr" && method == "GetMyEscalatingPathDetails")
            return 1;
        if (service == "abyssal_content_manager" && method == "generate_abyss_npc_spawn_report")
            return 10;
        if (service == "alphaInjectorMgr" && method == "GetNextAvailableInjection")
            return 1;
        if (service == "FastCheckoutService" && method is "IsFastCheckoutEnabledForUser" or "ClearFastCheckoutCacheForUser" or "GetTestingConfiguration" or "GetOffersForUser")
            return 1;
        if (service == "shipKillCounter" && method == "GetItemKillCountPlayer")
            return 1;
        if (service == "securityMgr" && method == "get_modified_systems")
            return 1;
        if (service == "pingService" && method == "Ping")
            return 1;
        if (service == "chatAuthenticationService" && method == "GetAuthenticationToken")
            return 1;
        if (service == "jumpTimers" && method == "GetTimers")
            return 1;
        if (service == "epicArcStatus" && method == "AgentHasEpicMissionsForCharacter")
            return 1;
        if (service == "dynamicBountyMgr" && method == "GetOutputForClientSolarSystem")
            return 1;
        if (service == "RWManager" && method is "get_closest_rw_stations" or "solarsystem_contains_rw_instances")
            return 1;
        if (service == "clientStatLogger" && method == "LogString")
            return 1;
        if (service == "characterEnergyMgr" && method == "GetMyEnergyState")
            return 1;
        if (service == "achievementTrackerMgr" && method is "HasEverWarped" or "GetCompletedAchievementsAndClientEventCount")
            return 1;
        if (service == "achievementTrackerMgr" && method == "UpdateClientAchievmentsAndCounters")
            return 10;
        if (service == "abyssalMgr" && method is "ClientIsReady" or "AbyssalEntranceDeployment" or
            "AbyssalEntranceGateActivation" or "AbyssalGateActivation" or "AbyssalEndGateActivation")
            return 10;
        if (service == "paperDollServer" && method == "GetPaperDollDataBatch")
            return 10;
        if (service == "paperDollServer" && method is "GetMyPaperDollData" or "GetPaperDollData" or "GetPaperDollPortraitDataFor")
            return 1;
        if (service == "XmppChatMgr" && method is "SetMotd" or "CreatePlayerOwnedChannel" or "AddCharacterToChannel" or "GrantChannelOwnership" or "ResyncSystemChannelAccess" or "GMMute" or "GMUnmute")
            return 10;
        if (service == "contextualOfferMgr" && method is "TrackOfferDelivered" or "TrackOfferSeen" or "TrackOfferBuyPress" or "TrackOfferClosed" or "TrackOfferPurchased" or "TrackOfferPurchasedSeen")
            return 1;
        if (service == "planetOrbitalRegistryBroker" && method == "GetTaxRate")
            return 2;
        if (service == "planetOrbitalRegistryBroker" && method == "UpdateSettings")
            return 10;
        if (service == "corpStationMgr" && method == "MachoBindObject")
            return 10;
        if (service == "billMgr")
            return 10;
        if (service == "industryManager" && method is ("GetJobCounts" or "GetJob" or "GetJobsByOwner" or "InstallJob" or "CompleteJob" or "CompleteManyJobs" or "CancelJob"))
            return 10;
        if (service == "shipCosmeticsMgr" && method is ("GetLicencedSkins" or "GiveSkin" or "RemoveSkin" or "GMExpireSkinLicense" or "ApplySkinToShip" or "ActivateSkinLicense"))
            return 10;
        if ((service is "charFittingMgr" or "corpFittingMgr" or "allianceFittingMgr") && (method is "GetFittings" or "SaveFitting" or "UpdateFitting" or "SaveManyFittings" or "DeleteFitting" or "DeleteManyFittings" or "UpdateNameAndDescription" or "GetCommunityFittings"))
            return 10;
        if (service == "invbroker" && method is "MultiMerge" or "MultiAdd" or "StackAll" or "FitFitting")
            return 10;
        if (service == "repackagingSvc" && method == "RepackageItems")
            return 10;
        if (service == "invbroker" && method is "GetDamageForCrystals" or "ValidateItemListCanBeOpened" or "ListIncludingContainers" or "ListStations" or "ListStationItems" or "ImportExportWithPlanet" or "GetAssetWorth")
            return 10;
        if (service == "invbroker" && method is "GetInventory" or "GetInventoryFromId" or "GetContainerContents" or "GetItems" or "List" or "ListByFlags" or "GetCapacity")
            return 2;
        if (service == "corpMgr" && (method is "GetAssetInventory" or "GetAssetInventoryForLocation" or "SearchAssets" or "GetAggressionSettingsForCorps" or "AuditMember"))
            return 10;
        if (service == "itemLocking" && (method is "GetItemsByLocation" or "GetLockedItemLocations"))
            return 10;
        if ((service == "crimewatch" && method == "GetSecurityStatusTransactions") ||
            (service == "killRightMgr" && method == "GetKillRights"))
            return 10;
        if (service == "account" && method is "GetTransactions" or "GiveCash" or "GiveCashFromCorpAccount")
            return 10;
        if (service == "config" && method == "GetAverageMarketPrices")
            return 10;
        if (service == "LPStoreMgr" && method is "GetAvailableOffersFromCorp" or "TakeOfferForCharacter" or "TakeOfferForCorporation")
            return 10;
        if (service == "corpRegistry" && method is "GetCorporation" or "GetEveOwners" or "GetMemberIDsByQuery" or "GetMemberIDsWithMoreThanAvgShares" or "GetNumberOfPotentialCEOs" or "GetMembersByIds" or "GetMembersPaged" or "GetMemberTrackingInfo" or "GetMemberTrackingInfoSimple" or "GetShareholders" or "GetSharesByShareholder" or "PayoutDividend" or "ExecuteActions" or "UpdateMembers" or "KickOutMembers" or "UpdateTitles" or "UpdateCorporation" or "UpdateLogo" or "UpdateDivisionNames" or "UpdateCorporationAbilities" or "RegisterNewAcceptStructureSettings" or "RegisterNewCorpMailRestrictionSettings" or "SetStructureReinforceDefault" or "RegisterNewAggressionSettings" or "AddCorporation" or "InsertApplication" or "InsertInvitation" or "ResignFromCEO" or "KickOutMember" or "SetAccountKey" or "CreateAlliance" or "GetSuggestedAllianceShortNames" or "GetAllianceApplications" or "UpdateTitle" or "DeleteTitle" or "AddCorporateContact" or "EditCorporateContact" or "CreateLabel" or "DeleteLabel" or "EditLabel" or "AssignLabels" or "RemoveLabels" or "AddBulletin" or "UpdateBulletin" or "DeleteBulletin" or "RemoveCorporateContacts" or "EditContactsRelationshipID" or "AssignLabels" or "RemoveLabels" or "UpdateBulletinOrder" or "GetRecentKills" or "GetRecentLosses" or "GetCorporateContacts" or "GetContactList" or "GetBulletins" or "GetBulletinEntries" or "GetApplications" or "GetOldApplications" or "GetMyApplications" or "GetMyOldApplications" or "GetMyOpenInvitations" or "UpdateApplicationOffer" or "GetRecruitmentAd" or "GetRecruitmentAdsByCorpID" or "GetRecruitmentAdsForCorporation")
            return 10;
        if (service == "allianceRegistry" && method is "GetAlliance" or "GetAlliancePublicInfo" or "GetAllianceSovereigntyStructuresInfo" or "GetRelationships" or "SetRelationship" or "GetCapitalSystemInfo" or "SetCapitalSystem" or "SetPrimeHour" or "CancelCapitalSystemTransition" or "UpdateAlliance" or "DeclareWarAgainst" or "PayBill" or "GetBillBalance" or "GetBills" or "GetBillsReceivable" or "GetApplications" or "GetEveOwners" or "GetRankedAlliances" or "GetAllianceMembers" or "GetMembers" or "GetEmploymentRecord" or "GetAllianceMembersOlderThan" or "GetDaysInAlliance" or "GetAllianceContacts" or "GetContactList" or "GetBulletins" or "GetBulletinEntries" or "DeclareExecutorSupport" or "AddAllianceContact" or "EditAllianceContact" or "RemoveAllianceContacts" or "EditContactsRelationshipID" or "CreateLabel" or "DeleteLabel" or "EditLabel" or "AssignLabels" or "RemoveLabels" or "UpdateBulletin" or "DeleteBulletin" or "UpdateBulletinOrder")
            return 10;
        if (service == "charMgr" && method is "GetPublicInfo" or "GetPublicInfo3" or "GetCharacterDescription" or "GetCharacterCreationDate" or "GetRecentShipKillsAndLosses" or "GetPrivateInfo" or "GetRecentShipKillsAndLosses" or "GetOrganizationInfoForCharacters" or "SetCharacterDescription" or "GetContactList" or "GetCharacterSettings" or "SaveCharacterSetting" or "DeleteCharacterSetting" or "GetLabels" or "GetOwnerNoteLabels" or "GetOwnerNote" or "GetNote" or "LogSettings" or "AddOwnerNote" or "EditOwnerNote" or "RemoveOwnerNote" or "SetNote" or "AddContact" or "EditContact" or "DeleteContacts" or "BlockOwners" or "UnblockOwners" or "EditContactsRelationshipID" or "AssignLabels" or "RemoveLabels" or "CreateLabel" or "DeleteLabel" or "EditLabel" or "List" or "ListStations" or "ListStationItems" or "ListIncludingContainers" or "GetAssetWorth")
            return 10;
        if (service == "fleetProxy")
            return 10;
        if (service == "fleetMgr" && method is "ForceLeaveFleet" or "BroadcastToBubble" or "BroadcastToSystem")
            return 10;
        if (service == "fleetObject" && method is "SendBroadcast" or "Invite" or "MassInvite" or "Init" or "GetInitState" or "GetFleetComposition" or "GetJoinRequests")
            return 10;
        if (service == "corpRecProxy" && method is "SearchCorpAds")
            return 10;
        if (service == "warRegistry" && method is "GetWars" or "SetOpenForAllies" or "RetractMutualWar")
            return 10;
        if (service == "structureDirectory" && method == "GetMyDockableStructures")
            return 1;
        if (service == "structureDirectory" && method is "CheckMyDockingAccessToStructures" or "GetMyCharacterStructures" or "GetMyCorporationStructures")
            return 10;
        if (service == "structureJumpBridgeMgr" && method is "GetJbStructureDestination" or "GetLinkedStructure")
            return 10;
        if (service == "officeManager" && method is "GetMyCorporationsOffices" or "HasCorpImpoundedItems" or "GetImpoundReleasePrice" or "RentOffice" or "UnrentOffice" or "GetItemsFromImpound" or "TrashImpoundedOffice")
            return 10;
        if (service == "stationSvc" && method is ("GetCorporationsWithOffices" or "GetEmptyOfficeCount" or "HasCorpImpoundedItems" or "GetImpoundReleasePrice" or "TrashImpoundedOffice" or "PrimeOfficeItem" or "UnrentOffice"))
            return 10;
        if (service == "stationSvc" && method == "GetGuests")
            return 10;
        if (service == "skillHandler" && method is "InjectSkillIntoBrain" or "InjectSkillpoints" or "ExtractSkills" or "GetDiminishedSpFromInjectors" or "SplitSkillInjector" or "CombineSkillInjector")
            return 10;
        if (service == "accessGroupBookmarkMgr" && method is "GetMyActiveBookmarks" or "SearchFoldersWithAdminAccess" or "DeleteBookmarks" or "MoveBookmarksToFolderAndSubfolder" or "CopyBookmarksToFolderAndSubfolder")
            return 10;
        return 0;
    }

    private static string? NestedBoundMethod(PyValue value)
    {
        var items = value switch
        {
            PyTuple tuple => tuple.Items,
            PyList list => list.Items,
            _ => Array.Empty<PyValue>(),
        };
        return items.Count > 0 ? JsSemantics.StringValue(items[0]) : null;
    }

    private sealed class ExpensiveRpcBudget
    {
        private const long WindowMilliseconds = 60_000;
        private readonly object _gate = new();
        private long _windowStartedAt;
        private int _used;

        public bool TryConsume(long now, int cost, int limit, out int used)
        {
            lock (_gate)
            {
                if (_windowStartedAt == 0 || now < _windowStartedAt || now - _windowStartedAt >= WindowMilliseconds)
                {
                    _windowStartedAt = now;
                    _used = 0;
                }
                used = _used;
                if (limit <= 0 || cost > limit - _used)
                    return false;
                _used += cost;
                return true;
            }
        }
    }

    private static string LogStrictFailure(ClientSession session, string? serviceName, CallRequest call, string kind, string detail, Exception? error = null)
    {
        var correlation = RpcDiagnostics.CorrelationId();
        Console.Error.WriteLine(
            $"[strict-rpc] {correlation} session={session.SessionId} {kind}: {detail} at {serviceName ?? "<none>"}.{call.Method} args={RpcDiagnostics.Args(call.Args)}");
        if (error is not null)
            Console.Error.WriteLine(error.ToString());
        return correlation;
    }

    private static void SendCallResponse(MachoPacket packet, PyValue result, ClientSession session, string? serviceName) =>
        session.Send(ResponseBuilder.CallResponse(packet, result, session.Get("userid"), serviceName));

    private static void SendProvisional(MachoPacket packet, ClientSession session, string? serviceName) =>
        session.Send(ResponseBuilder.CallResponse(packet, new PyTuple([]), session.Get("userid"), serviceName, new CallResponseOptions
        {
            WrapResultInSubstream = false,
            NamedPayloadEntries = [new(new PyStr("provisional"), Py.Tuple(new PyInt(86400), new PyStr("OnAgentProvisionalResponse"), new PyTuple([])))],
        }));

    private static PyValue? ClientAnswer(MachoPacket packet)
    {
        var body = packet.Payload is PyTuple { Items.Count: 1 } tuple ? tuple.Items[0] : packet.Payload;
        var value = body is PySubStream stream ? stream.Decoded : body;
        return value is PyNone ? null : value;
    }

    private string ReportUnexpectedFailure(ClientSession session, string serviceName, CallRequest call, Exception error)
    {
        var errorId = StrictRpc
            ? LogStrictFailure(session, serviceName, call, "unhandled exception", $"{error.GetType().Name}: {error.Message}", error)
            : RpcDiagnostics.CorrelationId();
        OnProblem?.Invoke($"{serviceName}.{call.Method} [{errorId}]: {error.GetType().Name}: {error.Message}", error);
        return errorId;
    }

    private static void SendError(MachoPacket packet, MachoError error, ClientSession session, string? serviceName,
        string? method = null)
    {
        var clientError = MachoErrors.ForClient(error, method);
        session.Send(ResponseBuilder.ErrorResponse(packet, clientError.ErrorCode, clientError.Payload, session.Get("userid"),
            serviceName, clientError.Detail));
    }

    /// <summary>
    /// A result that hands out a bound object (<c>[substruct(substream((oid, refID))), callResult]</c>, or the
    /// substruct itself) registers the object so later calls to its OID reach this service.
    /// </summary>
    private void RegisterBoundObjects(PyValue result, IService service, ClientSession session, PyValue? bindParameters)
    {
        if (!JsSemantics.Truthy(result))
        {
            return;
        }
        try
        {
            if (result is PyTuple tuple)
            {
                foreach (var element in tuple.Items)
                {
                    TryRegister(element, service, session, bindParameters);
                }
            }
            TryRegister(result, service, session, bindParameters);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            OnProblem?.Invoke($"registering a bound object from a call result failed: {ex.Message}", ex);
        }
    }

    private void TryRegister(PyValue value, IService service, ClientSession session, PyValue? bindParameters)
    {
        if (value is PySubStruct substruct && BoundObjects.TryRegistration(substruct, out var registration))
        {
            _registry.RegisterBoundObjectForSession(registration.Oid, service, session, registration.RefId);
            if (bindParameters is not null)
            {
                _registry.RegisterBoundObjectParams(registration.Oid, bindParameters);
            }
        }
    }

    // ── notifications ───────────────────────────────────────────────────────

    private async Task HandleNotificationAsync(MachoPacket packet, ClientSession session, CancellationToken cancellationToken)
    {
        var carriers = new[] { packet.NamedPayload, packet.Oob };
        var hasReleaseMetadata = carriers.Any(carrier =>
            JsSemantics.DictEntries(carrier).Any(entry => JsSemantics.ToJsString(entry.Key) == ReleaseKey));
        var notification = hasReleaseMetadata ? CallRequest.Decode(packet.Payload) : null;
        if (notification is null || notification.Method != ReleaseMethod)
        {
            return;
        }

        var released = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        void Collect(PyValue? value) => BoundObjects.CollectIds(value, oid =>
        {
            if (released.Add(oid))
            {
                ordered.Add(oid);
            }
        });

        Collect(notification.RemoteObject);
        foreach (var carrier in carriers)
        {
            foreach (var (key, value) in JsSemantics.DictEntries(carrier))
            {
                if (JsSemantics.ToJsString(key) == ReleaseKey)
                {
                    Collect(value);
                }
            }
        }

        var refIds = ReleasedRefIds(carriers);
        foreach (var oid in session.OwnedBoundObjects(ordered))
        {
            await _registry.UnregisterBoundObjectAsync(oid, session, refIds.GetValueOrDefault(oid), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <c>OID-</c> maps each released object to the refID of the newest bind the client still knew about.
    /// Objects named only by the notification's remote object carry no refID.
    /// </summary>
    private static Dictionary<string, long?> ReleasedRefIds(IEnumerable<PyValue> carriers)
    {
        var refIds = new Dictionary<string, long?>(StringComparer.Ordinal);
        foreach (var carrier in carriers)
        {
            foreach (var (key, value) in JsSemantics.DictEntries(carrier))
            {
                if (JsSemantics.ToJsString(key) != ReleaseKey)
                {
                    continue;
                }
                foreach (var (objectId, refId) in JsSemantics.DictEntries(value))
                {
                    if (JsSemantics.PlainText(objectId) is { } oid && oid.StartsWith(BoundObjects.OidPrefix, StringComparison.Ordinal))
                    {
                        refIds[oid] = NormalizeRefId(refId);
                    }
                }
            }
        }
        return refIds;
    }

    private static long? NormalizeRefId(PyValue value) => value switch
    {
        PyLong number => number.Value,
        PyInt number => number.Value,
        PyReal number when double.IsFinite(number.Value) => (long)Math.Truncate(number.Value),
        _ => null,
    };
}
