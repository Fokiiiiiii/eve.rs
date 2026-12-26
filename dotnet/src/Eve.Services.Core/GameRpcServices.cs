using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

/// <summary>The answer of a stance set: the stance it had, and whether the stance changed (a changed stance is announced and the ship is sent again).</summary>
public sealed record ShipStanceChange(
    bool Success, int OldStanceId = 0, string? ErrorCode = null, bool Changed = false, Action<ClientSession>? SendFittingChanges = null);

/// <summary>Optional host data paths for RPCs whose reference services depend on game state.</summary>
public sealed record GameRpcCallbacks(
    Func<int?, CancellationToken, ValueTask<int?>>? SeedRafflesAsync = null,
    Action<bool, PyValue, PyValue>? SetHijackMode = null,
    Func<bool>? IsHijackModeEnabled = null,
    Func<JsonObject?>? ReadSharedSettings = null,
    Func<JsonObject, CancellationToken, ValueTask<bool>>? WriteSharedSettingsAsync = null,
    Func<long, int, long, CancellationToken, ValueTask<ShipStanceChange?>>? SetShipStanceAsync = null,
    Func<CancellationToken, ValueTask<JsonObject?>>? ReadInterferenceTableAsync = null,
    Func<CancellationToken, ValueTask<int?>>? ReadActiveSurveyIdAsync = null,
    Func<string, ServiceCall, CancellationToken, ValueTask>? RecordSurveyEventAsync = null,
    Func<long, CancellationToken, ValueTask<JsonObject?>>? ReadKillmailAsync = null,
    Func<JsonObject?>? ReadOverviewPresets = null,
    Func<JsonObject, bool>? WriteOverviewPresets = null,
    ReadMiningScanResultsCallback? ReadMiningScanResultsAsync = null,
    AbyssalSpawnReportCallback? AbyssalSpawnReportAsync = null,
    ReadPeaceTreatiesCallback? ReadPeaceTreaties = null,
    PublicQaToolsRpcCallbacks? PublicQaTools = null,
    IJumpCloneStore? JumpClones = null,
    Func<long, CancellationToken, ValueTask<ProjectDiscoveryPlayerState?>>? ReadProjectDiscoveryState = null,
    Func<long, string, CancellationToken, ValueTask<ProjectDiscoveryPlayerState?>>? TransitionProjectDiscoveryTutorial = null,
    Func<long, long?, CancellationToken, ValueTask>? FixProjectDiscoveryTaskId = null,
    JumpCloneSpaceLink? JumpCloneSpace = null,
    RaffleProxyCallbacks? RaffleProxy = null,
    Func<ServiceCall, ValueTask<PyValue>>? GetProjectDiscoveryTask = null,
    Func<ServiceCall, ValueTask<PyValue>>? SubmitProjectDiscoveryClassification = null,
    Func<long, CancellationToken, ValueTask<ProjectDiscoveryPlayerStatistics?>>? ReadProjectDiscoveryStatistics = null,
    Func<long, CancellationToken, ValueTask<bool>>? ReadProjectDiscoveryRewardEntitlement = null,
    Func<ServiceCall, ValueTask<ProjectDiscoveryRewardGrant>>? GrantProjectDiscoveryReward = null,
    Action<long, decimal>? AnnounceProjectDiscoveryRewardWallet = null,
    Func<long>? ReadProjectDiscoveryTutorialXpReward = null,
    Func<long, string, CancellationToken, ValueTask<int>>? ReadProjectDiscoveryBonusSamples = null,
    Func<ServiceCall, ValueTask<PyValue>>? NewProjectDiscoveryTrainingTask = null,
    Func<ServiceCall, string, ValueTask<ProjectDiscoveryPlayerState?>>? TransitionProjectDiscoveryTutorialCall = null,
    bool NotifyProjectDiscoveryStateAfterSubmit = false,
    Func<int>? ReadProjectDiscoveryProjectId = null,
    Action<ClientSession, long, long>? AnnounceProjectDiscoveryRewardItem = null,
    WarReportCallbacks? WarReports = null);

public sealed record RaffleProxyCallbacks(
    Func<string, ServiceCall, CancellationToken, ValueTask<PyValue>>? InvokeAsync = null);



[Service("raffleMgr")]
public sealed partial class RaffleMgrService(Func<int?, CancellationToken, ValueTask<int?>>? seedRafflesAsync = null)
{
    [Method("QA_SeedRaffles")]
    public async ValueTask<PyValue> QaSeedRaffles(ServiceCall call)
    {
        if (!CompatibilityRpc.IsStaff(call)) return new PyInt(0);
        var seeded = seedRafflesAsync is null
            ? 0
            : await seedRafflesAsync(NullableInteger(call.Arg(0)), call.Cancellation).ConfigureAwait(false) ?? 0;
        return new PyInt(Math.Max(0, seeded));
    }

    private static int? NullableInteger(PyValue value) => value switch
    {
        PyInt number => (int)Math.Clamp(number.Value, int.MinValue, int.MaxValue),
        PyLong number => (int)Math.Clamp(number.Value, int.MinValue, int.MaxValue),
        PyReal number when double.IsFinite(number.Value) =>
            (int)Math.Clamp(Math.Truncate(number.Value), int.MinValue, int.MaxValue),
        _ => null,
    };
}


[Service("raffleProxy")]
public sealed partial class RaffleProxyService(RaffleProxyCallbacks? callbacks = null)
{
    private ValueTask<PyValue> Invoke(string operation, ServiceCall call) =>
        callbacks?.InvokeAsync is { } invoke
            ? invoke(operation, call, call.Cancellation)
            : throw new InvalidOperationException($"raffleProxy.{operation} is not wired");

    [Method("AmIBanned")] public ValueTask<PyValue> AmIBanned(ServiceCall call) => Invoke("AmIBanned", call);
    [Method("SubscribeToTickets")] public ValueTask<PyValue> SubscribeToTickets(ServiceCall call) => Invoke("SubscribeToTickets", call);
    [Method("UnSubscribeFromTickets")] public ValueTask<PyValue> UnSubscribeFromTickets(ServiceCall call) => Invoke("UnSubscribeFromTickets", call);
    [Method("SubscribeToRaffle")] public ValueTask<PyValue> SubscribeToRaffle(ServiceCall call) => Invoke("SubscribeToRaffle", call);
    [Method("UnsubscribeFromRaffle")] public ValueTask<PyValue> UnsubscribeFromRaffle(ServiceCall call) => Invoke("UnsubscribeFromRaffle", call);
    [Method("CreateRaffle")] public ValueTask<PyValue> CreateRaffle(ServiceCall call) => Invoke("CreateRaffle", call);
    [Method("GetCreatedParticipated")] public ValueTask<PyValue> GetCreatedParticipated(ServiceCall call) => Invoke("GetCreatedParticipated", call);
    [Method("GetActiveHistoricPrices")] public ValueTask<PyValue> GetActiveHistoricPrices(ServiceCall call) => Invoke("GetActiveHistoricPrices", call);
    [Method("AwardItem")] public ValueTask<PyValue> AwardItem(ServiceCall call) => Invoke("AwardItem", call);
    [Method("Grab")] public ValueTask<PyValue> Grab(ServiceCall call) => Invoke("Grab", call);
    [Method("FilteredGrab")] public ValueTask<PyValue> FilteredGrab(ServiceCall call) => Invoke("FilteredGrab", call);
    [Method("GetMyRaffleHistory")] public ValueTask<PyValue> GetMyRaffleHistory(ServiceCall call) => Invoke("GetMyRaffleHistory", call);
    [Method("GetMyActiveTickets")] public ValueTask<PyValue> GetMyActiveTickets(ServiceCall call) => Invoke("GetMyActiveTickets", call);
    [Method("GetRaffle")] public ValueTask<PyValue> GetRaffle(ServiceCall call) => Invoke("GetRaffle", call);
    [Method("BuyTicket")] public ValueTask<PyValue> BuyTicket(ServiceCall call) => Invoke("BuyTicket", call);
    [Method("BuyRandomTickets")] public ValueTask<PyValue> BuyRandomTickets(ServiceCall call) => Invoke("BuyRandomTickets", call);
}



[Service("contractProxy")]
public sealed partial class ContractProxyService(
    Eve.Services.Core.IContractReadModel? readModel = null,
    IContractWriteModel? writeModel = null,
    Func<long, int, CancellationToken, ValueTask<int>>? readSkillLevel = null,
    Func<long, long, CancellationToken, ValueTask<decimal>>? readBrokerFeeAdjustment = null,
    Func<long, long, CancellationToken, ValueTask<bool>>? hasContractManagerRole = null,
    Func<long, CancellationToken, ValueTask<(long CorporationId, long AllianceId)>>? readCurrentOrganizationIds = null,
    Func<long, long, CancellationToken, ValueTask<bool>>? isCharacterInCurrentCorporation = null,
    Func<long, long, int, CancellationToken, ValueTask<bool>>? canTakeCorporateWalletDivision = null)
{
    private readonly ConditionalWeakTable<ClientSession, OwnerContractPagination> _ownerContractPages = new();

    private readonly record struct OwnerContractQuery(
        long CharacterId, long CorporationId, long OwnerId, int Status, int Type, bool? IssuedTo, int PageSize);

    private sealed class OwnerContractPagination
    {
        private readonly object _gate = new();
        private OwnerContractQuery _query;
        private ConcurrentDictionary<long, long> _pageStarts = new();

        public ConcurrentDictionary<long, long> PagesFor(OwnerContractQuery query, bool refresh)
        {
            lock (_gate)
            {
                if (refresh || _query != query)
                {
                    _query = query;
                    _pageStarts = new();
                }
                return _pageStarts;
            }
        }
    }

    public IContractInventoryReader? Inventory { get; set; }

    [Method("GetItemsInContainer")]
    public async Task<PyValue> GetItemsInContainer(ServiceCall call)
    {
        var reader = Inventory ?? throw new InvalidOperationException("contract inventory is not wired");
        var stationId = ContractSearchLong(call.Arg(0));
        var containerId = ContractSearchLong(call.Arg(1));
        var forCorporation = ContractSearchBool(call.Arg(2));
        var flagId = ContractSearchInt(call.Args.Count > 3 ? call.Arg(3) : null, 0);
        var items = await reader.GetContractContainerItemsAsync(
            call.Session, stationId, containerId, forCorporation, flagId, call.Cancellation);
        return Eve.Services.Py.List(items.Select(item => InventoryWire.PackedRow(item)).ToArray());
    }

    [Method("GetNumItemsInContainers")]
    public async Task<PyValue> GetNumItemsInContainers(ServiceCall call)
    {
        var reader = Inventory ?? throw new InvalidOperationException("contract inventory is not wired");
        var stationId = ContractSearchLong(call.Arg(0));
        var containerIds = ContractIds(call.Arg(1)).Where(id => id > 0).Distinct().Order().ToArray();
        if (containerIds.Length > 500)
            throw MachoErrors.ThrowUserError("ConContractNotAvailable");
        var forCorporation = ContractSearchBool(call.Arg(2));
        var flagId = ContractSearchInt(call.Args.Count > 3 ? call.Arg(3) : null, 0);
        var counts = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var containerId in containerIds)
        {
            var items = await reader.GetContractContainerItemsAsync(
                call.Session, stationId, containerId, forCorporation, flagId, call.Cancellation);
            if (items.Count > 0)
                counts.Add(new(new PyInt(containerId), new PyInt(items.Count)));
        }
        return new PyDict(counts);
    }

    [Method("GetItemsInDockableLocation")]
    public async Task<PyValue> GetItemsInDockableLocation(ServiceCall call)
    {
        var reader = Inventory ?? throw new InvalidOperationException("contract inventory is not wired");
        var stationId = ContractSearchLong(call.Arg(0));
        var forCorporation = ContractSearchBool(call.Arg(1));
        var items = await reader.GetContractDockableItemsAsync(
            call.Session, stationId, forCorporation, call.Cancellation);
        return PyValue.PythonSet(items.Select(item => InventoryWire.PackedRow(item)));
    }

    private const long CorpRoleContractManager = 72057594037927936L; // appConst.corpRoleContractManager
    private const int ContractingSkill = 25235;
    private const int AdvancedContractingSkill = 73912;
    private const int CorporationContractingSkill = 25233;
    private const int AccountingSkill = 16622;
    private const int BrokerRelationsSkill = 3446;
    private const int HangarFlag = 4;
    private const int CorporationWalletBase = 1000;
    private const int PersonalWalletKey = 1000;

    [Method("CreateContract")]
    public async Task<PyValue> CreateContract(ServiceCall call)
    {
        var writer = writeModel ?? throw new InvalidOperationException("contract writer is not wired");
        var skillLevel = readSkillLevel ?? throw new InvalidOperationException("contract skill reads are not wired");
        var issuerId = call.Session.CharacterId ?? throw new InvalidOperationException("contract creation requires a character session");
        var (corporationId, allianceId) = await ReadCurrentOrganizationIdsAsync(call);
        var info = ParseCreationInfo(call.Arg(0));

        if (info.ContractType is < 1 or > 3)
            throw MachoErrors.ThrowUserError("ConIllegalType");
        if (info.ForCorp && !await HasContractManagerRoleAsync(call, issuerId, corporationId))
            throw MachoErrors.ThrowUserError("ConNotContractManager");
        var walletAccountKey = PersonalWalletKey;
        if (info.ForCorp)
        {
            var selectedWalletAccountKey = call.Session.GetInt("corpAccountKey")
                ?? call.Session.GetInt("corpaccountkey")
                ?? call.Session.GetInt("accountKey")
                ?? CorporationWalletBase;
            if (selectedWalletAccountKey is < CorporationWalletBase or > CorporationWalletBase + 6 ||
                canTakeCorporateWalletDivision is null ||
                !await canTakeCorporateWalletDivision(issuerId, corporationId, (int)selectedWalletAccountKey, call.Cancellation))
                throw MachoErrors.ThrowUserError("ConNotContractManager");
            walletAccountKey = (int)selectedWalletAccountKey;
        }
        if (call.Session.DockedLocationId != info.StartStationId &&
            (Inventory is null || !await Inventory.CanCreateRemoteContractAsync(info.StartStationId, issuerId,
                corporationId, info.ForCorp && info.ItemList.Count > 0 ? info.StartStationDivision : null, call.Cancellation)))
            throw MachoErrors.ThrowUserError("ConNotInStation");

        var availability = AvailabilityOf(info, corporationId, allianceId);
        var assignedCharacterIsInIssuerCorporation = info.AssignedToId > 0 && isCharacterInCurrentCorporation is not null &&
            await isCharacterInCurrentCorporation(info.AssignedToId, corporationId, call.Cancellation);
        var contracting = await skillLevel(issuerId, ContractingSkill, call.Cancellation);
        var advanced = await skillLevel(issuerId, AdvancedContractingSkill, call.Cancellation);
        var corporationContracting = info.ForCorp ? await skillLevel(issuerId, CorporationContractingSkill, call.Cancellation) : 0;
        var isPrivate = availability > 0;
        var accounting = isPrivate ? 0 : await skillLevel(issuerId, AccountingSkill, call.Cancellation);
        var brokerRelations = isPrivate ? 0 : await skillLevel(issuerId, BrokerRelationsSkill, call.Cancellation);

        // The client gives the shared 500-contract allowance to assignments inside the issuer's corporation.
        var internalAssignment = availability == 2 || assignedCharacterIsInIssuerCorporation;
        var limit = internalAssignment ? ContractCreationLimits.MaxNumContracts
            : info.ForCorp ? ContractCreationLimits.Corporation(corporationContracting)
            : ContractCreationLimits.Personal(contracting, advanced);
        var brokerFeeAdjustment = isPrivate || readBrokerFeeAdjustment is null
            ? 1m
            : await readBrokerFeeAdjustment(issuerId, call.Session.GetInt("solarsystemid2") ?? 0, call.Cancellation);
        var fees = ContractFeesCalculator.Calculate((short)info.ContractType, (short)availability, info.Price, info.Reward,
            info.MinutesExpire, brokerRelations, accounting, brokerFeeAdjustment);
        var courier = info.ContractType == 3;
        var request = new CreateItemExchangeRequest(
            IssuerCharacterId: issuerId,
            IssuerCorporationId: corporationId,
            IsCorporationIssued: info.ForCorp,
            StartStationId: info.StartStationId,
            StartStationDivision: info.ForCorp ? info.StartStationDivision : HangarFlag,
            Availability: availability,
            AssigneeId: availability == 0 ? 0 : info.AssignedToId,
            ExpiryMinutes: info.MinutesExpire,
            Price: info.Price,
            Reward: info.Reward,
            BrokerFee: fees.BrokerFee,
            Deposit: fees.Deposit,
            SalesTax: info.ContractType is 2 or 3 ? 0m : fees.SalesTax,
            WalletAccountKey: walletAccountKey,
            Title: info.Title,
            Description: info.Description,
            Items: info.ItemList,
            OutstandingLimit: limit,
            ContractType: (short)info.ContractType,
            EndStationId: courier ? info.DestinationId : 0,
            Collateral: info.Collateral,
            NumDays: courier ? info.NumDays : 0,
            RequestedItems: info.RequestedTypes,
            AuctionAccountingLevel: info.ContractType == 2 ? accounting : 0,
            InternalAssignment: internalAssignment);

        try
        {
            var created = await writer.CreateContractAsync(request, call.Cancellation);
            return new PyList([new PyInt(created.ContractId)]);
        }
        catch (ContractUserErrorException error)
        {
            throw MachoErrors.ThrowUserError(error.Message, error.Values.ToArray());
        }
        catch (Eve.Wallet.InsufficientFundsException)
        {
            var feeTotal = fees.BrokerFee + request.SalesTax + fees.Deposit;
            var required = info.Reward + feeTotal;
            var description = isPrivate ? "Contract reward escrow and broker fee" : "Contract reward escrow and fees";
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr(
                $"{description} requires {required.ToString("F2", CultureInfo.InvariantCulture)} ISK, but the wallet does not have enough funds.")));
        }
        catch (ArgumentException error)
        {
            var detail = error.ParamName == nameof(request.Title)
                ? $" (title blank={string.IsNullOrWhiteSpace(request.Title)}, length={request.Title.Length})"
                : string.Empty;
            Console.Error.WriteLine($"eve-host: contract writer rejected arguments ({error.GetType().Name}, parameter {error.ParamName ?? "none"}){detail}");
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("The contract terms are outside the supported limits.")));
        }
    }

    private static ContractCreationInfo ParseCreationInfo(PyValue value)
    {
        try
        {
            return ContractCreationInfo.Parse(value);
        }
        catch (ArgumentException)
        {
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("The contract terms are malformed.")));
        }
        catch (OverflowException)
        {
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("The contract terms are malformed.")));
        }
    }

    // Availability codes: 0 public, 1 private (one character), 2 my corporation, 3 my alliance (appConst conAvail*).
    private static int AvailabilityOf(ContractCreationInfo info, long corporationId, long allianceId)
    {
        if (info.AssignedToId == 0)
            return 0;
        if (corporationId > 0 && info.AssignedToId == corporationId)
            return 2;
        if (allianceId > 0 && info.AssignedToId == allianceId)
            return 3;
        return 1;
    }

    private static bool TryPositiveBidAmount(PyValue value, out decimal amount)
    {
        if (value is PyInt integer)
        {
            amount = integer.Value;
            return amount > 0;
        }
        if (value is PyLong longInteger)
        {
            amount = longInteger.Value;
            return amount > 0;
        }
        if (value is PyReal real && double.IsFinite(real.Value) &&
            decimal.TryParse(real.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                out amount))
            return amount > 0;

        amount = 0;
        return false;
    }

    [Method("PlaceBid")]
    public async Task<PyValue> PlaceBid(ServiceCall call)
    {
        var writer = writeModel ?? throw new InvalidOperationException("contract writer is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract bidding requires a character session");
        var (corporationId, allianceId) = await ReadCurrentOrganizationIdsAsync(call);
        var contractId = call.Arg(0) switch
        {
            PyInt value => value.Value,
            PyLong value => value.Value,
            _ => throw MachoErrors.ThrowUserError("ConContractNotFound"),
        };
        if (!TryPositiveBidAmount(call.Arg(1), out var amount))
            throw MachoErrors.ThrowUserError("ConBidTooLow");
        var bidForCorporation = call.Arg(2) switch
        {
            PyBool value => value.Value,
            PyInt value => value.Value != 0,
            PyLong value => value.Value != 0,
            _ => false,
        };
        if (bidForCorporation && !await HasContractManagerRoleAsync(call, characterId, corporationId))
            throw MachoErrors.ThrowUserError("ConNotContractManager");
        var walletKeyValue = call.Session.GetInt("corpAccountKey")
            ?? call.Session.GetInt("corpaccountkey")
            ?? call.Session.GetInt("accountKey")
            ?? CorporationWalletBase;
        if (walletKeyValue is < 1000 or > 1006)
            throw MachoErrors.ThrowUserError("ConNotContractManager");
        try
        {
            var placed = await writer.PlaceBidAsync(contractId, characterId, corporationId, allianceId, bidForCorporation,
                (int)walletKeyValue, amount, call.Cancellation);
            return placed ? PyBool.True : PyBool.False;
        }
        catch (ContractUserErrorException error)
        {
            throw MachoErrors.ThrowUserError(error.Message, error.Values.ToArray());
        }
    }

    [Method("AcceptContract")]
    public async Task<PyValue> AcceptContract(ServiceCall call)
    {
        var writer = writeModel ?? throw new InvalidOperationException("contract writer is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract acceptance requires a character session");
        var (corporationId, allianceId) = await ReadCurrentOrganizationIdsAsync(call);
        var contractId = call.Arg(0) switch
        {
            PyInt value => value.Value,
            PyLong value => value.Value,
            _ => throw MachoErrors.ThrowUserError("ConContractNotFound"),
        };
        var acceptForCorporation = call.Arg(1) switch
        {
            PyBool value => value.Value,
            PyInt value => value.Value != 0,
            PyLong value => value.Value != 0,
            _ => false,
        };
        if (acceptForCorporation && !await HasContractManagerRoleAsync(call, characterId, corporationId))
            throw MachoErrors.ThrowUserError("ConNotContractManager");
        try
        {
            var walletKeyValue = call.Session.GetInt("corpAccountKey")
                ?? call.Session.GetInt("corpaccountkey")
                ?? call.Session.GetInt("accountKey")
                ?? CorporationWalletBase;
            if (walletKeyValue is < 1000 or > 1006)
                throw MachoErrors.ThrowUserError("ConNotContractManager");
            var acceptorWalletKey = (int)walletKeyValue;
            var currentStationId = call.Session.GetInt("stationid") ?? call.Session.GetInt("stationid2") ?? 0;
            var accepted = await writer.AcceptContractAsync(contractId, characterId, corporationId, allianceId,
                acceptForCorporation, acceptorWalletKey, currentStationId, call.Cancellation);
            if (readModel is not null &&
                await readModel.GetContractAsync(accepted.ContractId, call.Cancellation) is { } detail &&
                detail.Contract.ContractId == accepted.ContractId)
                return BuildContractRow(detail.Contract);

            return Eve.Services.Py.KeyVal(
                ("contractID", new PyInt(accepted.ContractId)),
                ("type", new PyInt(accepted.Type)),
                ("status", new PyInt(accepted.Status)),
                ("issuerID", new PyInt(accepted.IssuerId)),
                ("issuerCorpID", new PyInt(accepted.IssuerCorporationId)),
                ("forCorp", accepted.IsCorporationIssued ? PyBool.True : PyBool.False),
                ("acceptorID", new PyInt(accepted.AcceptorId)),
                ("dateAccepted", new PyLong(accepted.DateAcceptedFileTime)),
                ("numDays", new PyInt(accepted.NumDays)),
                ("startStationID", new PyInt(accepted.StartStationId)),
                ("endStationID", new PyInt(accepted.EndStationId)));
        }
        catch (ContractUserErrorException error)
        {
            throw MachoErrors.ThrowUserError(error.Message, error.Values.ToArray());
        }
    }

    [Method("CompleteContract")]
    public async Task<PyValue> CompleteContract(ServiceCall call)
    {
        var writer = writeModel ?? throw new InvalidOperationException("contract writer is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract completion requires a character session");
        var (corporationId, allianceId) = await ReadCurrentOrganizationIdsAsync(call);
        var contractId = call.Arg(0) switch
        {
            PyInt value => value.Value,
            PyLong value => value.Value,
            _ => throw MachoErrors.ThrowUserError("ConContractNotFound"),
        };
        var status = call.Arg(1) switch
        {
            PyInt or PyLong => ContractInt(call.Arg(1)),
            _ => throw MachoErrors.ThrowUserError("ConContractNotAvailable"),
        };
        try
        {
            var currentStationId = call.Session.DockedLocationId ?? call.Session.GetInt("stationid2") ?? 0;
            var isCorpManager = await HasContractManagerRoleAsync(call, characterId, corporationId);
            return await writer.CompleteContractAsync(contractId, status, characterId, corporationId,
                allianceId, currentStationId, isCorpManager, call.Cancellation) ? PyBool.True : PyBool.False;
        }
        catch (ContractUserErrorException error)
        {
            throw MachoErrors.ThrowUserError(error.Message, error.Values.ToArray());
        }
    }

    [Method("DeleteContract")]
    public async Task<PyValue> DeleteContract(ServiceCall call)
    {
        var writer = writeModel ?? throw new InvalidOperationException("contract writer is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract deletion requires a character session");
        var (corporationId, _) = await ReadCurrentOrganizationIdsAsync(call);
        var contractId = call.Arg(0) switch        {
            PyInt value => value.Value,
            PyLong value => value.Value,
            _ => throw MachoErrors.ThrowUserError("ConContractNotFound"),
        };
        try
        {
            var hasCorpContractManager = await HasContractManagerRoleAsync(call, characterId, corporationId);
            return await writer.DeleteContractAsync(contractId, characterId, corporationId,
                hasCorpContractManager, call.Cancellation) ? PyBool.True : PyBool.False;
        }
        catch (ContractUserErrorException error)
        {
            throw MachoErrors.ThrowUserError(error.Message, error.Values.ToArray());
        }
    }

    [Method("SearchContracts")]
    public async Task<PyValue> SearchContracts(ServiceCall call)
    {
        var store = readModel ?? throw new InvalidOperationException("contract read model is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract searches require a character session");
        var (corporationId, allianceId) = await ReadCurrentOrganizationIdsAsync(call);
        var availability = ContractSearchOptionalInt(call.Kwarg("availability"));
        var sortByValue = call.Kwarg("sortBy");
        var sortDirection = ContractSearchOptionalInt(call.Kwarg("sortDir"));
        var searchHint = ContractInt(call.Kwarg("searchHint") ?? PyNone.Instance);
        if (searchHint is < 0 or > 2)
            throw MachoErrors.ThrowUserError("ConContractNotAvailable");

        var query = new ContractSearchQuery(
            characterId,
            corporationId,
            allianceId,
            availability,
            ContractSearchInt(call.Kwarg("contractType"), 0),
            ContractSearchLong(call.Kwarg("locationID")),
            ContractSearchLong(call.Kwarg("endLocationID")),
            ContractSearchLong(call.Kwarg("issuerID")),
            ContractSearchOptionalDecimal(call.Kwarg("minPrice")),
            ContractSearchOptionalDecimal(call.Kwarg("maxPrice")),
            ContractSearchOptionalDecimal(call.Kwarg("minReward")),
            ContractSearchOptionalDecimal(call.Kwarg("maxReward")),
            ContractSearchOptionalDecimal(call.Kwarg("minCollateral")),
            ContractSearchOptionalDecimal(call.Kwarg("maxCollateral")),
            ContractSearchOptionalDecimal(call.Kwarg("minVolume")),
            ContractSearchOptionalDecimal(call.Kwarg("maxVolume")),
            ContractSearchBool(call.Kwarg("excludeTrade")),
            ContractSearchBool(call.Kwarg("excludeMultiple")),
            ContractSearchBool(call.Kwarg("excludeNoBuyout")),
            ContractSearchText(call.Kwarg("description")),
            ContractSearchIntSet(call.Kwarg("itemTypes")),
            ContractSearchInt(call.Kwarg("itemCategoryID"), 0),
            ContractSearchInt(call.Kwarg("itemGroupID"), 0),
            ContractSearchText(call.Kwarg("itemTypeName")),
            ContractSearchIntSet(call.Kwarg("securityClasses"), allowZero: true),
            searchHint,
            ContractSearchInt(sortByValue, 0),
            sortDirection,
            sortByValue is not null and not PyNone,
            ContractSearchInt(call.Kwarg("startNum"), 0));

        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var result = await store.SearchContractsAsync(query, nowFileTime, call.Cancellation);
        return BuildContractSearchResult(result);
    }

    [Method("GetContract")]
    public async Task<PyValue> GetContract(ServiceCall call)
    {
        var store = readModel ?? throw new InvalidOperationException("contract read model is not wired");
        var contractId = ContractLong(call.Arg(0));
        var contract = await store.GetContractAsync(contractId, call.Cancellation)
            ?? throw MachoErrors.ThrowUserError("ConContractNotFound");
        return BuildContractDetail(contract);
    }

    [Method("GetCourierContractFromItemID")]
    public async Task<PyValue> GetCourierContractFromItemId(ServiceCall call)
    {
        var store = readModel ?? throw new InvalidOperationException("contract read model is not wired");
        var itemId = ContractLong(call.Arg(0));
        var contract = await store.GetCourierContractFromItemIdAsync(itemId, call.Cancellation);
        return contract is null ? PyNone.Instance : BuildContractRow(contract);
    }

    [Method("DeleteNotification")]
    public async Task<PyValue> DeleteNotification(ServiceCall call)
    {
        var writer = writeModel ?? throw new InvalidOperationException("contract writer is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract notification dismissal requires a character session");
        var (corporationId, _) = await ReadCurrentOrganizationIdsAsync(call);
        var contractId = ContractLong(call.Arg(0));
        var forCorporation = ContractSearchBool(call.Arg(1));
        var hasRole = await HasContractManagerRoleAsync(call, characterId, corporationId);
        try
        {
            return await writer.DismissNotificationAsync(contractId, characterId, corporationId,
                forCorporation, hasRole, call.Cancellation) ? PyBool.True : PyBool.False;
        }
        catch (ContractUserErrorException error)
        {
            throw MachoErrors.ThrowUserError(error.Message, error.Values.ToArray());
        }
    }

    [Method("DeleteContractNotification")]
    public async Task<PyValue> DeleteContractNotification(ServiceCall call)
    {
        var writer = writeModel ?? throw new InvalidOperationException("contract writer is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract notification dismissal requires a character session");
        var (corporationId, _) = await ReadCurrentOrganizationIdsAsync(call);
        var contractId = ContractLong(call.Arg(0));
        var forCorporation = ContractSearchBool(call.Arg(1));
        var hasRole = await HasContractManagerRoleAsync(call, characterId, corporationId);
        try
        {
            await writer.DismissNotificationAsync(contractId, characterId, corporationId,
                forCorporation, hasRole, call.Cancellation);
            return PyNone.Instance;
        }
        catch (ContractUserErrorException error)
        {
            throw MachoErrors.ThrowUserError(error.Message, error.Values.ToArray());
        }
    }

    [Method("FinishAuction")]
    public async Task<PyValue> FinishAuction(ServiceCall call)
    {
        var store = readModel ?? throw new InvalidOperationException("contract read model is not wired");
        var writer = writeModel ?? throw new InvalidOperationException("contract writer is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("auction settlement requires a character session");
        var (corporationId, _) = await ReadCurrentOrganizationIdsAsync(call);
        var contract = await store.GetContractAsync(ContractLong(call.Arg(0)), call.Cancellation)
            ?? throw MachoErrors.ThrowUserError("ConContractNotFound");
        var snapshot = contract.Contract;
        if (snapshot.Type != 2)
            throw MachoErrors.ThrowUserError("ConIllegalType");
        var isIssuer = ContractSearchBool(call.Arg(1));
        var hasRole = await HasContractManagerRoleAsync(call, characterId, corporationId);
        var actorOwnsIssuer = snapshot.IsCorporationIssued
            ? corporationId == snapshot.IssuerCorporationId && hasRole
            : characterId == snapshot.IssuerId;
        var highestBid = snapshot.Bids.OrderByDescending(bid => bid.Amount)
            .ThenByDescending(bid => bid.CreatedAtFileTime).FirstOrDefault();
        var actorOwnsWinningBid = highestBid is not null &&
            (highestBid.IsCorporation ? corporationId == highestBid.BidderId && hasRole : characterId == highestBid.BidderId);
        if (isIssuer ? !actorOwnsIssuer : !actorOwnsWinningBid)
            throw MachoErrors.ThrowUserError("ConContractNotAvailable");
        if (snapshot.Status == 4)
            return PyBool.True;
        return await writer.FinishAuctionAsync(snapshot.ContractId, characterId, corporationId,
            isIssuer, hasRole, call.Cancellation) ? PyBool.True : PyBool.False;
    }

    [Method("GM_ExpireContract")]
    public async Task<PyValue> GmExpireContract(ServiceCall call)
    {
        if (!CompatibilityRpc.IsStaff(call))
            throw MachoErrors.ThrowUserError("ConContractNotAvailable");
        var writer = writeModel ?? throw new InvalidOperationException("contract writer is not wired");
        return await writer.ExpireContractNowAsync(ContractLong(call.Arg(0)), call.Cancellation)
            ? PyBool.True : PyBool.False;
    }

    [Method("GetLoginInfo")]
    public async Task<PyValue> GetLoginInfo(ServiceCall call)
    {
        var store = readModel ?? throw new InvalidOperationException("contract read model is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract login reads require a character session");
        var (corporationId, allianceId) = await ReadCurrentOrganizationIdsAsync(call);
        var now = Eve.Services.Py.FileTimeFromUnixMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var info = await store.GetLoginInfoAsync(characterId, corporationId, allianceId, now, call.Cancellation);
        return Eve.Services.Py.KeyVal(
            ("needsAttention", Eve.Services.Py.Rowset(
                ["contractID", "state"],
                info.NeedsAttention.Select(row => Eve.Services.Py.Tuple(new PyInt(row.ContractId), new PyInt(row.State))))),
            ("inProgress", Eve.Services.Py.Rowset(
                ["contractID", "startStationID", "endStationID", "expires"],
                info.InProgress.Select(row => Eve.Services.Py.Tuple(
                    new PyInt(row.ContractId), new PyInt(row.StartStationId), new PyInt(row.EndStationId), new PyLong(row.Expires))))),
            ("assignedToMe", Eve.Services.Py.Rowset(
                ["contractID", "issuerID"],
                info.AssignedToMe.Select(row => Eve.Services.Py.Tuple(new PyInt(row.ContractId), new PyInt(row.IssuerId))))));
    }

    [Method("GetMyContractEscrow")]
    public async Task<PyValue> GetMyContractEscrow(ServiceCall call)
    {
        var store = readModel ?? throw new InvalidOperationException("contract read model is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract escrow reads require a character session");
        var (corporationId, _) = await ReadCurrentOrganizationIdsAsync(call);
        var includeCorporateBids = corporationId > 0 && await HasContractManagerRoleAsync(call, characterId, corporationId);
        var escrow = await store.GetMyContractEscrowAsync(characterId, corporationId, includeCorporateBids, call.Cancellation);
        return Eve.Services.Py.KeyVal(
            ("iskEscrow", Eve.Services.Py.Number((double)escrow.IskEscrow)),
            ("itemsEscrow", Eve.Services.Py.Number((double)escrow.ItemsEscrow)));
    }


    [Method("GetMyBids")]
    public async Task<PyValue> GetMyBids(ServiceCall call)
    {
        var store = readModel ?? throw new InvalidOperationException("contract read model is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract bid reads require a character session");
        var (corporationId, _) = await ReadCurrentOrganizationIdsAsync(call);
        var forCorporation = call.Arg(0) switch
        {
            PyBool value => value.Value,
            PyInt value => value.Value != 0,
            PyLong value => value.Value != 0,
            _ => false,
        };
        if (forCorporation && !await HasContractManagerRoleAsync(call, characterId, corporationId))
            throw MachoErrors.ThrowUserError("ConNotContractManager");

        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var bundle = await store.GetMyBidsAsync(characterId, corporationId, forCorporation, nowFileTime, call.Cancellation);
        return BuildContractBundle(bundle);
    }


    [Method("GetContractListForOwner")]
    public async Task<PyValue> GetContractListForOwner(ServiceCall call)
    {
        var store = readModel ?? throw new InvalidOperationException("contract read model is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract list reads require a character session");
        var (corporationId, _) = await ReadCurrentOrganizationIdsAsync(call);
        var ownerId = ContractLong(call.Arg(0));
        if (ownerId <= 0)
            throw MachoErrors.ThrowUserError("ConContractNotFound");
        if (ownerId == corporationId && !await HasContractManagerRoleAsync(call, characterId, corporationId))
            throw MachoErrors.ThrowUserError("ConNotContractManager");

        var status = ContractInt(call.Arg(1));
        var contractType = call.Args.Count > 2 ? ContractInt(call.Arg(2)) : 0;
        bool? issuedTo = call.Args.Count <= 3 ? null : call.Arg(3) switch
        {
            PyBool flag => flag.Value,
            PyNone or PyInt { Value: 0 } or PyLong { Value: 0 } => null,
            _ => throw MachoErrors.ThrowUserError("ConContractNotAvailable"),
        };
        var pageSize = call.Kwarg("num") is { } numValue ? ContractInt(numValue) : 100;
        var startContractId = call.Kwarg("startContractID") is { } startValue && startValue is not PyNone
            ? ContractLong(startValue)
            : (long?)null;
        if (status is not (-1 or 0 or 1 or 4) || contractType is < 0 or > 3 ||
            pageSize is < 1 or > 100 || startContractId is <= 0)
            throw MachoErrors.ThrowUserError("ConContractNotAvailable");

        // The client sends a page's last ID when moving forward and its first ID when going back.
        var pages = _ownerContractPages.GetOrCreateValue(call.Session).PagesFor(
            new OwnerContractQuery(characterId, corporationId, ownerId, status, contractType, issuedTo, pageSize),
            refresh: startContractId is null);
        if (startContractId is { } cursor && pages.TryGetValue(cursor, out var originalStart))
            startContractId = originalStart == 0 ? null : originalStart;

        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var bundle = await store.GetContractListForOwnerAsync(characterId, corporationId, ownerId,
            status, contractType, issuedTo, pageSize, startContractId, nowFileTime, call.Cancellation);
        if (bundle.Contracts.Count >= 2)
            pages[bundle.Contracts[0].ContractId] = startContractId ?? 0;
        return BuildContractBundle(bundle);
    }


    [Method("GetMyCurrentContractList")]
    public async Task<PyValue> GetMyCurrentContractList(ServiceCall call)
    {
        var store = readModel ?? throw new InvalidOperationException("contract read model is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract list reads require a character session");
        var (corporationId, _) = await ReadCurrentOrganizationIdsAsync(call);
        var isAccepted = call.Arg(0) switch
        {
            PyBool value => value.Value,
            PyInt value => value.Value != 0,
            PyLong value => value.Value != 0,
            _ => false,
        };
        var forCorporation = call.Arg(1) switch
        {
            PyBool value => value.Value,
            PyInt value => value.Value != 0,
            PyLong value => value.Value != 0,
            _ => false,
        };
        if (forCorporation && !await HasContractManagerRoleAsync(call, characterId, corporationId))
            throw MachoErrors.ThrowUserError("ConNotContractManager");

        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var bundle = await store.GetMyCurrentContractListAsync(
            characterId, corporationId, isAccepted, forCorporation, nowFileTime, call.Cancellation);
        return BuildContractBundle(bundle);
    }

    [Method("GetMyExpiredContractList")]
    public async Task<PyValue> GetMyExpiredContractList(ServiceCall call)
    {
        var store = readModel ?? throw new InvalidOperationException("contract read model is not wired");
        var characterId = call.Session.CharacterId
            ?? throw new InvalidOperationException("contract list reads require a character session");
        var (corporationId, _) = await ReadCurrentOrganizationIdsAsync(call);
        var forCorporation = call.Arg(0) switch
        {
            PyBool value => value.Value,
            PyInt value => value.Value != 0,
            PyLong value => value.Value != 0,
            _ => false,
        };
        if (forCorporation && !await HasContractManagerRoleAsync(call, characterId, corporationId))
            return BuildContractBundle(new ContractReadBundle([]));

        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var bundle = await store.GetMyExpiredContractListAsync(
            characterId, corporationId, forCorporation, nowFileTime, call.Cancellation);
        return BuildContractBundle(bundle);
    }

    private async ValueTask<(long CorporationId, long AllianceId)> ReadCurrentOrganizationIdsAsync(ServiceCall call)
    {
        var characterId = call.Session.CharacterId ?? call.Session.GetInt("charid") ?? 0;
        if (characterId > 0 && readCurrentOrganizationIds is not null)
        {
            var (corporationId, allianceId) = await readCurrentOrganizationIds(characterId, call.Cancellation);
            return (corporationId > 0 ? corporationId : (call.Session.GetInt("corpid") ?? 0), allianceId);
        }
        return (call.Session.GetInt("corpid") ?? 0, call.Session.GetInt("allianceid") ?? 0);
    }

    private async ValueTask<bool> HasContractManagerRoleAsync(ServiceCall call, long characterId, long corporationId)
    {
        if (corporationId <= 0 || ((call.Session.GetInt("corprole") ?? 0) & CorpRoleContractManager) == 0)
            return false;
        return hasContractManagerRole is null
            || await hasContractManagerRole(characterId, corporationId, call.Cancellation);
    }

    private static int ContractSearchInt(PyValue? value, int fallback)
    {
        if (value is null or PyNone)
            return fallback;
        var number = ContractLong(value);
        return number is >= int.MinValue and <= int.MaxValue
            ? (int)number
            : fallback;
    }

    private static int? ContractSearchOptionalInt(PyValue? value) =>
        value is null or PyNone ? null : ContractSearchInt(value, 0);

    private static long ContractSearchLong(PyValue? value) =>
        value is null or PyNone ? 0 : ContractLong(value);

    private static decimal? ContractSearchOptionalDecimal(PyValue? value) => value switch
    {
        null or PyNone => null,
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        PyReal real when double.IsFinite(real.Value) => (decimal)real.Value,
        _ => null,
    };

    private static bool ContractSearchBool(PyValue? value) => value switch
    {
        PyBool boolean => boolean.Value,
        PyInt integer => integer.Value != 0,
        PyLong integer => integer.Value != 0,
        PyReal real => real.Value != 0,
        _ => false,
    };

    private static string? ContractSearchText(PyValue? value) => value switch
    {
        null or PyNone => null,
        PyStr text => text.Value,
        PyBytes bytes => System.Text.Encoding.UTF8.GetString(bytes.Value.Span),
        _ => null,
    };

    private static IReadOnlyList<int> ContractSearchIntSet(PyValue? value, bool allowZero = false)
        => ContractIds(value).Where(id => id <= int.MaxValue && (id > 0 || allowZero && id == 0))
            .Select(id => (int)id).Distinct().Order().ToArray();

    private static IEnumerable<long> ContractIds(PyValue? value)
    {
        var values = value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            PyDict dictionary => dictionary.Entries.Select(entry => entry.Key).ToArray(),
            PyObjectEx { Kind: ObjectExKind.Ex1, Header: PyTuple { Items: [PyToken { Value: "__builtin__.set" }, PyTuple { Items: [PyList list] }] } } => list.Items,
            _ => [],
        };
        return values.Select(item => item switch
            {
                PyInt integer => integer.Value,
                PyLong integer => integer.Value,
                _ => 0,
            });
    }

    private static long ContractLong(PyValue value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        PyNone => 0,
        _ => throw MachoErrors.ThrowUserError("ConContractNotAvailable"),
    };

    private static int ContractInt(PyValue value)
    {
        var integer = ContractLong(value);
        return integer is >= int.MinValue and <= int.MaxValue
            ? (int)integer
            : throw MachoErrors.ThrowUserError("ConContractNotAvailable");
    }

    private static PyValue BuildContractSearchResult(ContractSearchResult result) =>
        Eve.Services.Py.KeyVal(
            ("contracts", Eve.Services.Py.List(result.Contracts.Select(entry => (PyValue)BuildContractSearchEntry(entry)).ToArray())),
            ("numFound", new PyInt(result.NumFound)),
            ("searchTime", new PyLong(result.SearchTimeFileTime)),
            ("maxResults", new PyInt(1000)));

    private static PyValue BuildContractSearchEntry(ContractSearchEntry entry)
    {
        var contract = entry.Contract;
        return Eve.Services.Py.KeyVal(
            ("startSolarSystemName", new PyStr(entry.StartSolarSystemName)),
            ("items", Eve.Services.Py.List(contract.Items.Select(BuildContractItemSearchRow).ToArray())),
            ("bids", entry.CurrentBid is { } bid
                ? Eve.Services.Py.List(Eve.Services.Py.KeyVal(("amount", Eve.Services.Py.Number((double)bid))))
                : Eve.Services.Py.List()),
            ("contract", Eve.Services.Py.KeyVal(
                ("contractID", new PyInt(contract.ContractId)),
                ("type", new PyInt(contract.Type)),
                ("issuerID", new PyInt(contract.IssuerId)),
                ("issuerCorpID", new PyInt(contract.IssuerCorporationId)),
                ("forCorp", contract.IsCorporationIssued ? PyBool.True : PyBool.False),
                ("availability", new PyInt(contract.Availability)),
                ("assigneeID", new PyInt(contract.AssigneeId)),
                ("acceptorID", new PyInt(contract.AcceptorId)),
                ("dateIssued", new PyLong(contract.DateIssuedFileTime)),
                ("dateExpired", new PyLong(contract.DateExpiredFileTime)),
                ("dateAccepted", new PyLong(contract.DateAcceptedFileTime)),
                ("numDays", new PyInt(contract.NumDays)),
                ("dateCompleted", new PyLong(contract.DateCompletedFileTime)),
                ("dateDeleted", new PyInt(0)),
                ("startStationID", new PyInt(contract.StartStationId)),
                ("startSolarSystemID", new PyInt(entry.StartSolarSystemId)),
                ("startRegionID", new PyInt(entry.StartRegionId)),
                ("endStationID", contract.EndStationId == 0 ? PyNone.Instance : new PyInt(contract.EndStationId)),
                ("endSolarSystemID", new PyInt(entry.EndSolarSystemId)),
                ("endRegionID", new PyInt(entry.EndRegionId)),
                ("price", Eve.Services.Py.Number((double)contract.Price)),
                ("reward", Eve.Services.Py.Number((double)contract.Reward)),
                ("collateral", Eve.Services.Py.Number((double)contract.Collateral)),
                ("title", new PyStr(contract.Title)),
                ("description", new PyStr(contract.Description)),
                ("status", new PyInt(contract.Status)),
                ("crateID", new PyLong(9_300_000_000L + contract.ContractId)),
                ("volume", Eve.Services.Py.Number(entry.Volume)),
                ("startStationDivision", new PyInt(entry.StartStationDivision)),
                ("issuerWalletKey", entry.IssuerWalletKey is { } issuerWalletKey ? new PyInt(issuerWalletKey) : PyNone.Instance),
                ("acceptorWalletKey", entry.AcceptorWalletKey is { } acceptorWalletKey ? new PyInt(acceptorWalletKey) : PyNone.Instance))),
            ("itemGroups", PyValue.PythonSet(entry.ItemGroupIds.Select(id => (PyValue)new PyInt(id)))),
            ("startSolarSystemID", new PyInt(entry.StartSolarSystemId)),
            ("startConstellationID", new PyInt(entry.StartConstellationId)),
            ("endConstellationID", new PyInt(entry.EndConstellationId)),
            ("itemCategories", PyValue.PythonSet(entry.ItemCategoryIds.Select(id => (PyValue)new PyInt(id)))),
            ("itemTypes", PyValue.PythonSet(entry.ItemTypeIds.Select(id => (PyValue)new PyInt(id)))),
            ("endSolarSystemID", new PyInt(entry.EndSolarSystemId)),
            ("numBids", new PyInt(entry.BidCount)));
    }

    private static PyValue BuildContractItemSearchRow(ContractReadItemSnapshot item) =>
        Eve.Services.Py.KeyVal(
            ("itemID", new PyInt(item.ItemId)),
            ("recordID", new PyInt(item.InCrate ? item.ItemId : item.TypeId)),
            ("itemTypeID", new PyInt(item.TypeId)),
            ("typeID", new PyInt(item.TypeId)),
            ("quantity", new PyInt(item.Quantity)),
            ("inCrate", item.InCrate ? PyBool.True : PyBool.False),
            ("isPackage", item.IsPackage ? PyBool.True : PyBool.False),
            ("copy", new PyInt(item.BlueprintCopy ? 1 : 0)),
            ("licensedProductionRunsRemaining", new PyInt(item.BlueprintRuns ?? 0)),
            ("materialLevel", new PyInt(item.MaterialEfficiency)),
            ("productivityLevel", new PyInt(item.TimeEfficiency)));

    private static readonly Descriptor ContractDetailRowDescriptor = Descriptor.FromHeader(new PyObjectEx(
        ObjectExKind.Ex1,
        Py.Tuple(new PyToken("blue.DBRowDescriptor"), Py.Tuple(Py.Tuple(
            Py.Tuple(new PyStr("contractID"), new PyInt(3)), Py.Tuple(new PyStr("type"), new PyInt(3)),
            Py.Tuple(new PyStr("issuerID"), new PyInt(3)), Py.Tuple(new PyStr("issuerCorpID"), new PyInt(3)),
            Py.Tuple(new PyStr("forCorp"), new PyInt(11)), Py.Tuple(new PyStr("availability"), new PyInt(3)),
            Py.Tuple(new PyStr("assigneeID"), new PyInt(3)), Py.Tuple(new PyStr("acceptorID"), new PyInt(3)),
            Py.Tuple(new PyStr("dateIssued"), new PyInt(64)), Py.Tuple(new PyStr("dateExpired"), new PyInt(64)),
            Py.Tuple(new PyStr("dateAccepted"), new PyInt(64)), Py.Tuple(new PyStr("numDays"), new PyInt(3)),
            Py.Tuple(new PyStr("dateCompleted"), new PyInt(64)), Py.Tuple(new PyStr("dateDeleted"), new PyInt(64)),
            Py.Tuple(new PyStr("startStationID"), new PyInt(20)), Py.Tuple(new PyStr("startSolarSystemID"), new PyInt(3)),
            Py.Tuple(new PyStr("startRegionID"), new PyInt(3)), Py.Tuple(new PyStr("endStationID"), new PyInt(20)),
            Py.Tuple(new PyStr("endSolarSystemID"), new PyInt(3)), Py.Tuple(new PyStr("endRegionID"), new PyInt(3)),
            Py.Tuple(new PyStr("price"), new PyInt(5)), Py.Tuple(new PyStr("reward"), new PyInt(5)),
            Py.Tuple(new PyStr("collateral"), new PyInt(5)), Py.Tuple(new PyStr("title"), new PyInt(130)),
            Py.Tuple(new PyStr("description"), new PyInt(130)), Py.Tuple(new PyStr("status"), new PyInt(3)),
            Py.Tuple(new PyStr("crateID"), new PyInt(20)), Py.Tuple(new PyStr("volume"), new PyInt(5)),
            Py.Tuple(new PyStr("startStationDivision"), new PyInt(3)), Py.Tuple(new PyStr("issuerWalletKey"), new PyInt(3)),
            Py.Tuple(new PyStr("acceptorWalletKey"), new PyInt(3))))),
        [], []));

    private static readonly Descriptor ContractDetailItemDescriptor = Descriptor.FromHeader(new PyObjectEx(
        ObjectExKind.Ex1,
        Py.Tuple(new PyToken("blue.DBRowDescriptor"), Py.Tuple(Py.Tuple(
            Py.Tuple(new PyStr("contractID"), new PyInt(3)), Py.Tuple(new PyStr("itemID"), new PyInt(20)),
            Py.Tuple(new PyStr("quantity"), new PyInt(20)), Py.Tuple(new PyStr("itemTypeID"), new PyInt(3)),
            Py.Tuple(new PyStr("inCrate"), new PyInt(11)), Py.Tuple(new PyStr("parentID"), new PyInt(20)),
            Py.Tuple(new PyStr("productivityLevel"), new PyInt(3)), Py.Tuple(new PyStr("materialLevel"), new PyInt(3)),
            Py.Tuple(new PyStr("copy"), new PyInt(11)), Py.Tuple(new PyStr("licensedProductionRunsRemaining"), new PyInt(3)),
            Py.Tuple(new PyStr("damage"), new PyInt(5)), Py.Tuple(new PyStr("flagID"), new PyInt(3)),
            Py.Tuple(new PyStr("recordID"), new PyInt(20))))),
        [], []));

    private static PyValue BuildContractRow(ContractReadSnapshot contract) => Eve.Services.Py.KeyVal(
        ("contractID", new PyInt(contract.ContractId)),
        ("type", new PyInt(contract.Type)),
        ("status", new PyInt(contract.Status)),
        ("availability", new PyInt(contract.Availability)),
        ("issuerID", new PyInt(contract.IssuerId)),
        ("issuerCorpID", new PyInt(contract.IssuerCorporationId)),
        ("forCorp", contract.IsCorporationIssued ? PyBool.True : PyBool.False),
        ("assigneeID", new PyInt(contract.AssigneeId)),
        ("acceptorID", new PyInt(contract.AcceptorId)),
        ("acceptorWalletKey", contract.AcceptorWalletKey is { } walletKey ? new PyInt(walletKey) : PyNone.Instance),
        ("dateIssued", new PyLong(contract.DateIssuedFileTime)),
        ("dateExpired", new PyLong(contract.DateExpiredFileTime)),
        ("dateAccepted", new PyLong(contract.DateAcceptedFileTime)),
        ("dateCompleted", new PyLong(contract.DateCompletedFileTime)),
        ("numDays", new PyInt(contract.NumDays)),
        ("startStationID", new PyLong(contract.StartStationId)),
        ("endStationID", new PyLong(contract.EndStationId)),
        ("startSolarSystemID", new PyInt(contract.StartSolarSystemId)),
        ("endSolarSystemID", new PyInt(contract.EndSolarSystemId)),
        ("startRegionID", new PyInt(contract.StartRegionId)),
        ("endRegionID", new PyInt(contract.EndRegionId)),
        ("price", Eve.Services.Py.Number((double)contract.Price)),
        ("reward", Eve.Services.Py.Number((double)contract.Reward)),
        ("collateral", Eve.Services.Py.Number((double)contract.Collateral)),
        ("volume", Eve.Services.Py.Number(contract.Volume)),
        ("title", new PyStr(contract.Title)),
        ("description", new PyStr(contract.Description)));

    private static PyObjectEx PythonSet(IEnumerable<PyValue> values) =>
        new(ObjectExKind.Ex1, Py.Tuple(new PyToken("__builtin__.set"), Py.Tuple(new PyList(values.ToArray()))), [], []);

    private static PyValue BuildContractDetail(ContractDetailRead detail)
    {
        var contract = detail.Contract;
        var row = new PyPackedRow(ContractDetailRowDescriptor, [
            new PyInt(contract.ContractId), new PyInt(contract.Type), new PyInt(contract.IssuerId),
            new PyInt(contract.IssuerCorporationId), contract.IsCorporationIssued ? PyBool.True : PyBool.False,
            new PyInt(contract.Availability), new PyInt(contract.AssigneeId), new PyInt(contract.AcceptorId),
            new PyLong(contract.DateIssuedFileTime), new PyLong(contract.DateExpiredFileTime),
            new PyLong(contract.DateAcceptedFileTime), new PyInt(contract.NumDays),
            new PyLong(contract.DateCompletedFileTime), new PyLong(0), new PyLong(contract.StartStationId),
            new PyInt(detail.StartSolarSystemId), new PyInt(detail.StartRegionId), new PyLong(contract.EndStationId),
            new PyInt(detail.EndSolarSystemId), new PyInt(detail.EndRegionId),
            Eve.Services.Py.Number((double)contract.Price), Eve.Services.Py.Number((double)contract.Reward),
            Eve.Services.Py.Number((double)contract.Collateral), new PyStr(contract.Title), new PyStr(contract.Description),
            new PyInt(contract.Status), new PyLong(9_300_000_000L + contract.ContractId),
            Eve.Services.Py.Number(contract.Volume), new PyInt(contract.StartStationDivision),
            new PyInt(contract.IssuerWalletKey),
            contract.AcceptorWalletKey is { } walletKey ? new PyInt(walletKey) : PyNone.Instance,
        ]);
        var items = new PyList(contract.Items.Select(item => (PyValue)new PyPackedRow(ContractDetailItemDescriptor, [
            new PyInt(contract.ContractId), new PyLong(item.ItemId), new PyLong(item.Quantity), new PyInt(item.TypeId),
            item.InCrate ? PyBool.True : PyBool.False, new PyLong(item.ParentId), new PyInt(item.TimeEfficiency),
            new PyInt(item.MaterialEfficiency), item.BlueprintCopy ? PyBool.True : PyBool.False,
            new PyInt(item.BlueprintRuns ?? 0), Eve.Services.Py.Number(0), new PyInt(item.InCrate ? item.Flag : HangarFlag),
            new PyLong(item.InCrate ? item.ItemId : item.TypeId),
        ])).ToArray());
        var bids = new PyList(contract.Bids.OrderByDescending(bid => bid.Amount)
            .ThenByDescending(bid => bid.CreatedAtFileTime)
            .Select(bid => (PyValue)Eve.Services.Py.KeyVal(
                ("bidderID", new PyInt(bid.BidderId)),
                ("amount", Eve.Services.Py.Number((double)bid.Amount)),
                ("dateBid", new PyLong(bid.CreatedAtFileTime)),
                ("forCorp", bid.IsCorporation ? PyBool.True : PyBool.False))).ToArray());
        return Eve.Services.Py.KeyVal(
            ("startSolarSystemName", new PyStr(detail.StartSolarSystemName)),
            ("items", items),
            ("bids", bids),
            ("contract", row),
            ("itemGroups", PythonSet(detail.ItemGroups.Select(id => (PyValue)new PyInt(id)))),
            ("startSolarSystemID", new PyInt(detail.StartSolarSystemId)),
            ("startConstellationID", new PyInt(detail.StartConstellationId)),
            ("endConstellationID", new PyInt(detail.EndConstellationId)),
            ("itemCategories", PythonSet(detail.ItemCategories.Select(id => (PyValue)new PyInt(id)))),
            ("itemTypes", PythonSet(detail.ItemTypes.Select(id => (PyValue)new PyInt(id)))),
            ("endSolarSystemID", new PyInt(detail.EndSolarSystemId)));
    }

    private static PyValue BuildContractBundle(ContractReadBundle bundle)
    {
        var rows = bundle.Contracts.Select(BuildContractRow).ToArray();
        var items = new PyDict(bundle.Contracts.Select(contract => new KeyValuePair<PyValue, PyValue>(
            new PyInt(contract.ContractId),
            Eve.Services.Py.List(contract.Items.Select(BuildContractItemSearchRow).ToArray()))).ToArray());
        return Eve.Services.Py.KeyVal(
            ("contracts", Eve.Services.Py.List(rows)),
            ("items", items));
    }
}

[Service("serviceGatewayMgr")]
public sealed partial class ServiceGatewayMgrService(
    Action<bool, PyValue, PyValue>? setHijackMode = null,
    Func<bool>? isHijackModeEnabled = null)
{
    private bool _enabled;

    [Method("qa_enable_hijack_mode")]
    public PyValue QaEnableHijackMode(ServiceCall call)
    {
        if (!CompatibilityRpc.IsStaff(call)) return PyNone.Instance;
        _enabled = true;
        setHijackMode?.Invoke(true, call.Arg(0), call.Arg(1));
        return PyNone.Instance;
    }

    [Method("qa_disable_hijack_mode")]
    public PyValue QaDisableHijackMode(ServiceCall call)
    {
        if (!CompatibilityRpc.IsStaff(call)) return PyNone.Instance;
        _enabled = false;
        setHijackMode?.Invoke(false, PyNone.Instance, PyNone.Instance);
        return PyNone.Instance;
    }

    [Method("qa_is_hijack_mode_enabled")]
    public PyValue QaIsHijackModeEnabled(ServiceCall call) =>
        !CompatibilityRpc.IsStaff(call) ? PyBool.False :
            (isHijackModeEnabled?.Invoke() ?? _enabled) ? PyBool.True : PyBool.False;
}

[Service("sharedSettingsMgr")]
public sealed partial class SharedSettingsMgrService(
    Func<JsonObject?>? readState = null,
    Func<JsonObject, CancellationToken, ValueTask<bool>>? writeStateAsync = null,
    Func<long>? nowUnixMs = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private JsonObject _memoryState = EmptyState();

    [Method("StoreSettingLinkAndGetID")]
    public async ValueTask<PyValue> StoreSettingLinkAndGetId(ServiceCall call)
    {
        var settingTypeId = SettingType(call.Arg(0));
        var payload = BuildPayload(call.Arg(1));
        if (settingTypeId is null || payload is null)
            return PyNone.Instance;

        await _gate.WaitAsync(call.Cancellation).ConfigureAwait(false);
        try
        {
            var state = ReadState();
            var entries = EnsureObject(state, "entries");
            var hash = Hash(payload);
            foreach (var entry in entries.Select(pair => pair.Value as JsonObject).Where(entry => entry is not null))
            {
                if (Integer(entry!["settingTypeID"]) == settingTypeId &&
                    Text(entry["hashvalue"]) == hash && Text(entry["payload"]) == payload &&
                    Integer(entry["sqID"]) is > 0 and var existingId)
                {
                    return SettingKey(hash, existingId, settingTypeId.Value);
                }
            }

            var sqId = Math.Max(1, Integer(state["nextSqID"], 1));
            var key = EntryKey(settingTypeId.Value, hash, sqId);
            entries[key] = new JsonObject
            {
                ["settingTypeID"] = settingTypeId.Value,
                ["hashvalue"] = hash,
                ["sqID"] = sqId,
                ["payload"] = payload,
                ["ownerID"] = Math.Max(0, call.Session.GetInt("charid") ?? call.Session.GetInt("userid") ?? 0),
                ["createdAt"] = nowUnixMs?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };

            var hashIndex = EnsureObject(state, "hashIndex");
            var hashKey = HashKey(settingTypeId.Value, hash);
            var ids = hashIndex[hashKey] as JsonArray ?? new JsonArray();
            var sortedIds = ids.Select(id => Integer(id)).Append(sqId).Distinct().Order().ToArray();
            hashIndex[hashKey] = new JsonArray(sortedIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
            state["nextSqID"] = JsonValue.Create(sqId + 1);

            if (!await WriteStateAsync(state, call.Cancellation).ConfigureAwait(false))
                return PyNone.Instance;
            return SettingKey(hash, sqId, settingTypeId.Value);
        }
        finally
        {
            _gate.Release();
        }
    }

    [Method("GetStoredSharedSetting")]
    public async ValueTask<PyValue> GetStoredSharedSetting(ServiceCall call)
    {
        var key = ParseSettingKey(call.Arg(0));
        if (key is null)
            return PyNone.Instance;

        await _gate.WaitAsync(call.Cancellation).ConfigureAwait(false);
        try
        {
            var entries = ReadState()["entries"] as JsonObject;
            var entry = entries?[EntryKey(key.Value.SettingTypeId, key.Value.Hash, key.Value.SqId)] as JsonObject;
            return entry is not null && Text(entry["hashvalue"]) == key.Value.Hash &&
                   !string.IsNullOrEmpty(Text(entry["payload"]))
                ? new PyStr(Text(entry["payload"]))
                : PyNone.Instance;
        }
        finally
        {
            _gate.Release();
        }
    }

    private JsonObject ReadState()
    {
        var state = readState is not null && writeStateAsync is not null
            ? readState()?.DeepClone() as JsonObject
            : _memoryState.DeepClone() as JsonObject;
        state ??= EmptyState();
        state["nextSqID"] = JsonValue.Create(Math.Max(1, Integer(state["nextSqID"], 1)));
        _ = EnsureObject(state, "entries");
        _ = EnsureObject(state, "hashIndex");
        return state;
    }

    private async ValueTask<bool> WriteStateAsync(JsonObject state, CancellationToken cancellationToken)
    {
        if (readState is not null && writeStateAsync is not null)
            return await writeStateAsync(state, cancellationToken).ConfigureAwait(false);
        _memoryState = state.DeepClone() as JsonObject ?? EmptyState();
        return true;
    }

    private static JsonObject EmptyState() => new()
    {
        ["nextSqID"] = 1,
        ["entries"] = new JsonObject(),
        ["hashIndex"] = new JsonObject(),
    };

    private static JsonObject EnsureObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject value)
            return value;
        value = new JsonObject();
        parent[key] = value;
        return value;
    }

    private static PyValue SettingKey(string hash, long sqId, int settingTypeId) =>
        Py.KeyVal(
            ("hashvalue", new PyStr(hash)),
            ("sqID", Py.Number(sqId)),
            ("settingTypeID", new PyInt(settingTypeId)));

    private static string EntryKey(int settingTypeId, string hash, long sqId) =>
        $"{settingTypeId}::{hash}::{sqId.ToString(CultureInfo.InvariantCulture)}";

    private static string HashKey(int settingTypeId, string hash) => $"{settingTypeId}::{hash}";

    private static string Hash(string payload) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();

    private static int? SettingType(PyValue? value)
    {
        var id = Integer(value);
        return id is 2 or 3 ? (int)id : null;
    }

    private static (string Hash, long SqId, int SettingTypeId)? ParseSettingKey(PyValue value)
    {
        if (value is PyObject { Args: PyDict objectArgs })        {
            var hash = Text(Field(objectArgs, "hashvalue"));
            var sqId = Integer(Field(objectArgs, "sqID"));
            var settingTypeId = SettingType(Field(objectArgs, "settingTypeID"));
            return !string.IsNullOrWhiteSpace(hash) && sqId > 0 && settingTypeId is { } type
                ? (hash.Trim(), sqId, type)
                : null;
        }

        var items = value switch { PyTuple tuple => tuple.Items, PyList list => list.Items, _ => [] };
        if (items.Count < 3)
            return null;
        var listHash = Text(items[0]).Trim();
        var listSqId = Integer(items[1]);
        var listTypeId = SettingType(items[2]);
        return !string.IsNullOrWhiteSpace(listHash) && listSqId > 0 && listTypeId is { } parsedType
            ? (listHash, listSqId, parsedType)
            : null;
    }

    private static PyValue? Field(PyDict dict, string name) => dict.Entries
        .FirstOrDefault(entry => Text(entry.Key) == name).Value;

    private static string? BuildPayload(PyValue value)
    {
        if (value is PyStr or PyWString or PyBytes)
        {
            var text = Text(value);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        var entries = DictionaryEntries(value);
        if (entries is null || entries.Count == 0)
            return null;
        MarshalCodec.ValidateTreeProjection(value);
        var payload = new JsonArray();
        foreach (var (key, entryValue) in entries.OrderBy(entry => Text(entry.Key), StringComparer.Ordinal))
            payload.Add(new JsonArray(JsonValue.Create(Text(key)), ToJson(entryValue)));
        return payload.ToJsonString(JsonOptions);
    }

    private static IReadOnlyList<KeyValuePair<PyValue, PyValue>>? DictionaryEntries(PyValue value) => value switch
    {
        PyDict dict => dict.Entries,
        PyObject { Args: PyDict dict } => dict.Entries,
        PyObjectEx objectEx => objectEx.Dict,
        _ => null,
    };

    private static JsonNode? ToJson(PyValue value) => value switch
    {
        PyNone => null,
        PyBool boolean => JsonValue.Create(boolean.Value),
        PyInt integer => JsonValue.Create(integer.Value),
        PyLong integer => JsonValue.Create(integer.Value),
        PyReal number when double.IsFinite(number.Value) => JsonValue.Create(number.Value),
        var text when Eve.Macho.JsSemantics.StringValue(text) is not null => JsonValue.Create(Eve.Macho.JsSemantics.StringValue(text)!),
        PyBytes bytes => JsonValue.Create(Encoding.UTF8.GetString(bytes.Value.Span)),
        PyTuple tuple => Array(tuple.Items),
        PyList list => Array(list.Items),
        PyDict dict => Object(dict.Entries),
        PyObject obj => ToJson(obj.Args),
        PyObjectEx objectEx => Object(objectEx.Dict),
        _ => null,
    };

    private static JsonArray Array(IReadOnlyList<PyValue> items)
    {
        var array = new JsonArray();
        foreach (var item in items)
            array.Add(ToJson(item));
        return array;
    }

    private static JsonObject Object(IReadOnlyList<KeyValuePair<PyValue, PyValue>> entries)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in entries.OrderBy(entry => Text(entry.Key), StringComparer.Ordinal))
            obj[Text(key)] = ToJson(value);
        return obj;
    }

    private static long Integer(JsonNode? value, long fallback = 0) =>
        long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : fallback;

    private static long Integer(PyValue? value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        PyReal number when double.IsFinite(number.Value) => (long)Math.Clamp(Math.Truncate(number.Value), long.MinValue, long.MaxValue),
        PyStr text when long.TryParse(text.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
        _ => 0,
    };

    private static string Text(JsonNode? value) => value is JsonValue json && json.TryGetValue<string>(out var text)
        ? text ?? string.Empty
        : value?.ToString() ?? string.Empty;

    private static string Text(PyValue? value) => value switch
    {
        var text when Eve.Macho.JsSemantics.StringValue(text) is not null => Eve.Macho.JsSemantics.StringValue(text)!,
        PyBytes bytes => Encoding.UTF8.GetString(bytes.Value.Span),
        PyToken token => token.Value,
        PyInt integer => integer.Value.ToString(CultureInfo.InvariantCulture),
        PyLong integer => integer.Value.ToString(CultureInfo.InvariantCulture),
        _ => string.Empty,
    };
}

[Service("shipStanceMgr")]
public sealed partial class ShipStanceMgrService(
    Func<long, int, long, CancellationToken, ValueTask<ShipStanceChange?>>? setShipStanceAsync = null,
    Func<ClientSession, CancellationToken, Task>? refreshShipInSpaceAsync = null,
    Func<ClientSession, bool>? isInSpace = null)
{
    private static readonly IReadOnlyDictionary<int, IReadOnlyDictionary<int, int>> ModifiersByShipType =
        new Dictionary<int, IReadOnlyDictionary<int, int>>
        {
            [34317] = new Dictionary<int, int> { [1] = 34319, [2] = 34323, [3] = 34321 },
            [34562] = new Dictionary<int, int> { [1] = 34564, [2] = 34566, [3] = 34570 },
            [34828] = new Dictionary<int, int> { [1] = 35676, [2] = 35677, [3] = 35678 },
            [35683] = new Dictionary<int, int> { [1] = 35686, [2] = 35687, [3] = 35688 },
            [89808] = new Dictionary<int, int> { [1] = 90060, [2] = 90062, [3] = 90064 },
            [89807] = new Dictionary<int, int> { [1] = 90061, [2] = 90065, [3] = 90063 },
        };

    [Method("SetShipStance")]
    public async ValueTask<PyValue> SetShipStance(ServiceCall call)
    {
        var characterId = call.Session.GetInt("charid") ?? 0;
        var shipId = Integer(call.Arg(0));
        var stanceId = Integer(call.Arg(1));
        if (characterId <= 0)
            throw Notify("CHARACTER_NOT_FOUND");
        if (shipId <= 0)
            throw Notify("SHIP_NOT_FOUND");
        if (setShipStanceAsync is null)
            throw Notify("ITEM_CREATE_FAILED");

        if (isInSpace is not null && !isInSpace(call.Session))
            throw Notify("SHIP_STANCE_NOT_IN_SPACE");

        var result = await setShipStanceAsync(shipId, (int)Math.Clamp(stanceId, int.MinValue, int.MaxValue), characterId, call.Cancellation)
            .ConfigureAwait(false);
        if (result is not { Success: true } success)
            throw Notify(result?.ErrorCode ?? "ITEM_CREATE_FAILED");
        success.SendFittingChanges?.Invoke(call.Session);
        if (success.Changed)
        {
            // after the commit, as the reference does: the client's stance button follows OnStanceActive (shipID, stanceID), and a ship in space is sent again
            call.Session.SendNotification("OnStanceActive", "charid", InventoryWire.Id(shipId), new PyInt(stanceId));
            if (refreshShipInSpaceAsync is not null)
                await refreshShipInSpaceAsync(call.Session, call.Cancellation).ConfigureAwait(false);
        }
        return new PyInt(success.OldStanceId);
    }

    public static IReadOnlyDictionary<int, IReadOnlyDictionary<int, int>> StanceModifiersByShipType => ModifiersByShipType;

    private static MachoWrappedException Notify(string errorCode)
    {
        var message = errorCode switch
        {
            "CHARACTER_NOT_FOUND" => "Select a character before changing ship stance.",
            "SHIP_NOT_FOUND" => "Ship stance can only be changed for a valid ship.",
            "SHIP_NOT_OWNED" => "You can only change stance on your own ship.",
            "SHIP_STANCE_UNSUPPORTED" => "That ship does not support tactical modes.",
            "SHIP_STANCE_INVALID" => "That tactical mode is not available for this ship.",
            "SHIP_STANCE_COOLDOWN" => "That tactical mode is still reconfiguring. Try again shortly.",
            "SHIP_STANCE_COOLDOWN_UNAVAILABLE" => "That ship's tactical mode cooldown could not be verified.",
            "SHIP_STANCE_NOT_IN_SPACE" => "Tactical modes can only be switched in space.",
            _ => "Could not update ship stance state.",
        };
        return new MachoWrappedException(MachoErrors.CustomNotify(message));
    }

    private static long Integer(PyValue value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        PyReal number when double.IsFinite(number.Value) => (long)Math.Clamp(Math.Truncate(number.Value), long.MinValue, long.MaxValue),
        _ => 0,
    };
}

[Service("solarsystemInterferenceMgr")]
public sealed partial class SolarSystemInterferenceMgrService(
    Func<CancellationToken, ValueTask<JsonObject?>>? readTableAsync = null,
    Func<long>? nowUnixMs = null)
{
    private const string StateClassName = "solarsysteminterference.solarsystemInterferenceState.SolarsystemInterferenceState";
    private const double DefaultDecrease = 2800;
    private const double DefaultPeriodSeconds = 25200;
    private const double DefaultMaximum = 10000;
    private const double NumberEpsilon = 2.2204460492503131e-16;
    private const double MediumThreshold = 0.33;
    private const double HighThreshold = 0.66;
    private const double FiletimeTicksPerSecond = 10_000_000;

    [Method("GetLocalInterferenceState")]
    public async ValueTask<PyValue> GetLocalInterferenceState(ServiceCall call)
    {
        var systemId = call.Session.GetInt("solarsystemid2") ?? call.Session.GetInt("solarsystemid") ?? 0;
        var table = await ReadTableAsync(call.Cancellation).ConfigureAwait(false);
        var raw = systemId > 0
            ? (table?["systems"] as JsonObject)?[systemId.ToString(CultureInfo.InvariantCulture)] as JsonObject
            : null;
        return ObjectState(Calculate(raw, CurrentFiletime()));
    }

    [Method("GetAllInterferenceBands")]
    public async ValueTask<PyValue> GetAllInterferenceBands(ServiceCall call)
    {
        var table = await ReadTableAsync(call.Cancellation).ConfigureAwait(false);
        var now = CurrentFiletime();
        var rows = new List<KeyValuePair<PyValue, PyValue>>();
        if (table?["systems"] is JsonObject systems)
        {
            foreach (var (key, value) in systems)
            {
                if (!long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var systemId) || systemId <= 0)
                    continue;
                var band = Band(Calculate(value as JsonObject, now));
                if (band != "N")
                    rows.Add(new(new PyInt(systemId), new PyStr(band)));
            }
        }
        return new PyDict(rows);
    }

    private ValueTask<JsonObject?> ReadTableAsync(CancellationToken cancellationToken) =>
        readTableAsync is null ? ValueTask.FromResult<JsonObject?>(null) : readTableAsync(cancellationToken);

    private long CurrentFiletime() => Py.FileTimeFromUnixMs(
        nowUnixMs?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static PyValue ObjectState(InterferenceState state) => new PyObjectEx(
        ObjectExKind.Ex1,
        Py.Tuple(new PyToken(StateClassName), Py.Tuple(
            Py.Number(state.Level),
            Py.FileTimeLong(state.LastDecayFiletime),
            Py.Number(state.DecreasePerTick),
            Py.Number(state.TickPeriodSeconds),
            Py.Number(state.Maximum),
            Py.Number(state.Quiescent))),
        [],
        []);

    private static InterferenceState Calculate(JsonObject? source, long now)
    {
        var quiescent = Number(source?["quiescentInterferenceLevel"] ?? source?["_quiescentInterferenceLevel"], 0);
        var maximum = Number(source?["maxInterferenceLevel"] ?? source?["_maxInterferenceLevel"], DefaultMaximum);
        if (maximum <= quiescent)
            maximum = quiescent + 1;
        var decrease = Math.Max(NumberEpsilon,
            Number(source?["interferenceDecreasePerDecayTick"] ?? source?["_interferenceDecreasePerDecayTick"], DefaultDecrease));
        var period = Math.Max(NumberEpsilon,
            Number(source?["decayTickPeriod"] ?? source?["_decayTickPeriod"], DefaultPeriodSeconds));
        var level = Math.Clamp(
            Number(source?["interferenceLevel"] ?? source?["_interferenceLevel"], quiescent),
            quiescent,
            maximum);
        var last = Long(source?["lastDecayTickTimestamp"] ?? source?["_lastDecayTickTimestamp"], now);
        if (level > quiescent && now >= last)
        {
            var elapsedSeconds = (now - last) / FiletimeTicksPerSecond;
            level = Math.Max(quiescent, level - (elapsedSeconds / period * decrease));
            last = now;
        }
        return new(level, last, decrease, period, maximum, quiescent);
    }

    private static string Band(InterferenceState state)
    {
        if (state.Level <= state.Quiescent)
            return "N";
        var ratio = (state.Level - state.Quiescent) / (state.Maximum - state.Quiescent);
        return ratio > HighThreshold ? "H" : ratio > MediumThreshold ? "M" : "L";
    }

    private static double Number(JsonNode? value, double fallback) =>
        double.TryParse(value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
        double.IsFinite(number) ? number : fallback;

    private static long Long(JsonNode? value, long fallback) =>
        long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : fallback;

    private sealed record InterferenceState(
        double Level, long LastDecayFiletime, double DecreasePerTick, double TickPeriodSeconds, double Maximum, double Quiescent);
}

[Service("survey")]
public sealed partial class SurveyService(
    Func<CancellationToken, ValueTask<int?>>? readActiveSurveyIdAsync = null,
    Func<string, ServiceCall, CancellationToken, ValueTask>? recordEventAsync = null)
{
    [Method("GetActiveSurveyID")]
    public async ValueTask<PyValue> GetActiveSurveyId(ServiceCall call)
    {
        await RecordAsync("get_active_survey_id", call).ConfigureAwait(false);
        var surveyId = readActiveSurveyIdAsync is null
            ? null
            : await readActiveSurveyIdAsync(call.Cancellation).ConfigureAwait(false);
        return surveyId is > 0 ? new PyInt(surveyId.Value) : PyNone.Instance;
    }

    [Method("PerformSurveyChecks")]
    public async ValueTask<PyValue> PerformSurveyChecks(ServiceCall call)
    {
        await RecordAsync("perform_checks", call).ConfigureAwait(false);
        return PyNone.Instance;
    }

    [Method("ClaimSurveyRewards")]
    public async ValueTask<PyValue> ClaimSurveyRewards(ServiceCall call)
    {
        await RecordAsync("claim_rewards", call).ConfigureAwait(false);
        return PyNone.Instance;
    }

    private ValueTask RecordAsync(string eventName, ServiceCall call) =>
        recordEventAsync is null
            ? ValueTask.CompletedTask
            : recordEventAsync(eventName, call, call.Cancellation);
}

[Service("warStatisticMgr")]
public sealed partial class WarStatisticMgrService(
    Func<long, CancellationToken, ValueTask<JsonObject?>>? readKillmailAsync = null,
    Func<long>? nowUnixMs = null, WarReportCallbacks? reports = null)
{
    [Method("GetKillMail")]
    public async ValueTask<PyValue> GetKillMail(ServiceCall call)
    {
        var killId = PositiveInteger(call.Arg(0));
        if (killId <= 0 || readKillmailAsync is null)
            return PyNone.Instance;

        var record = await readKillmailAsync(killId, call.Cancellation).ConfigureAwait(false);
        if (record is null)
            return PyNone.Instance;
        var hashValue = Text(call.Arg(1)).Trim();
        if (hashValue.Length > 0 && !string.Equals(hashValue, KillmailHash(record), StringComparison.Ordinal))
            return PyNone.Instance;
        return BuildKillmailPayload(record, CurrentFiletime());
    }

    private long CurrentFiletime() => Py.FileTimeFromUnixMs(
        nowUnixMs?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static PyValue BuildKillmailPayload(JsonObject record, long nowFiletime)
    {
        var rawTime = Long(record["killTime"], 0);
        return Py.KeyVal(
            ("killID", Py.Number(PositiveInteger(record["killID"]))),
            ("killTime", Py.FileTimeLong(rawTime > 0 ? rawTime : nowFiletime)),
            ("solarSystemID", NullablePositive(record["solarSystemID"])),
            ("moonID", NullablePositive(record["moonID"])),
            ("victimCharacterID", NullablePositive(record["victimCharacterID"])),
            ("victimCorporationID", NullablePositive(record["victimCorporationID"])),
            ("victimAllianceID", NullablePositive(record["victimAllianceID"])),
            ("victimFactionID", NullablePositive(record["victimFactionID"])),
            ("victimShipTypeID", NullablePositive(record["victimShipTypeID"])),
            ("victimDamageTaken", new PyInt(KillmailDamage.WirePoints(Number(record["victimDamageTaken"], 0)))),
            ("finalCharacterID", NullablePositive(record["finalCharacterID"])),
            ("finalCorporationID", NullablePositive(record["finalCorporationID"])),
            ("finalAllianceID", NullablePositive(record["finalAllianceID"])),
            ("finalFactionID", NullablePositive(record["finalFactionID"])),
            ("finalShipTypeID", NullablePositive(record["finalShipTypeID"])),
            ("finalWeaponTypeID", NullablePositive(record["finalWeaponTypeID"])),
            ("finalSecurityStatus", NullableNumber(record["finalSecurityStatus"])),
            ("finalDamageDone", new PyInt(KillmailDamage.WirePoints(Number(record["finalDamageDone"], 0)))),
            ("warID", NullablePositive(record["warID"])),
            ("iskLost", NullableNumber(record["iskLost"])),
            ("iskDestroyed", NullableNumber(record["iskDestroyed"])),
            ("bountyClaimed", NullableNumber(record["bountyClaimed"])),
            ("loyaltyPoints", NullableNumber(record["loyaltyPoints"])),
            ("killRightSupplied", NullablePositive(record["killRightSupplied"])),
            ("killBlob", new PyStr(Text(record["killBlob"]))));
    }

    private static string KillmailHash(JsonObject record)
    {
        var input = string.Concat(
            PythonString(record["victimCharacterID"]),
            PythonString(record["finalCharacterID"]),
            PythonString(record["victimShipTypeID"]),
            PythonString(record["killTime"]));
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    private static string PythonString(JsonNode? value)
    {
        if (value is null)
            return "None";
        if (value is JsonValue json && json.TryGetValue<bool>(out var boolean))
            return boolean ? "True" : "False";
        return Text(value);
    }

    private static long PositiveInteger(PyValue? value) => value switch
    {
        PyInt number when number.Value > 0 => number.Value,
        PyLong number when number.Value > 0 => number.Value,
        _ => 0,
    };

    private static long PositiveInteger(JsonNode? value) =>
        long.TryParse(Text(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : 0;

    private static PyValue NullablePositive(JsonNode? value)
    {
        var number = PositiveInteger(value);
        return number > 0 ? Py.Number(number) : PyNone.Instance;
    }

    private static double Number(JsonNode? value, double fallback)
    {
        if (value is JsonObject wrapper && wrapper["value"] is { } wrapped)
            return Number(wrapped, fallback);
        return double.TryParse(value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            double.IsFinite(number) ? number : fallback;
    }

    private static PyValue NullableNumber(JsonNode? value)
    {
        var number = Number(value, double.NaN);
        return double.IsFinite(number) ? Py.Number(number) : PyNone.Instance;
    }

    private static long Long(JsonNode? value, long fallback) =>
        long.TryParse(Text(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;

    private static string Text(PyValue? value) => value switch
    {
        PyStr text => text.Value,
        PyWString text => text.Value,
        PyBytes bytes => Encoding.UTF8.GetString(bytes.Value.Span),
        _ => "",
    };

    private static string Text(JsonNode? value) =>
        value is JsonObject wrapper && wrapper["value"] is { } wrapped ? Text(wrapped) : value?.ToString() ?? "";
}
