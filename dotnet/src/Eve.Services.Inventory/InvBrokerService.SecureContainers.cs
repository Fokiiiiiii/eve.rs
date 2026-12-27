using System.Security.Cryptography;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;
using Npgsql;

namespace Eve.Services.Inventory;

public sealed partial class InvBrokerService
{
    private const int SecureCargoGroup = 340;
    private const int AuditContainerGroup = 448;
    private const int GeneralPassword = 1;
    private const int ConfigurationPassword = 2;
    private const int PasswordToOpen = 1;
    private const int PasswordToLock = 2;
    private const int PasswordToUnlock = 4;
    private const int PasswordToReadAuditLog = 8;
    private const long EquipmentConfigRoles = (1L << 41) | 1L;

    private static int PasswordType(PyValue value) => IdOf(value) switch
    {
        GeneralPassword => GeneralPassword,
        ConfigurationPassword => ConfigurationPassword,
        _ => throw MachoErrors.ThrowUserError("FakeItemNotFound"),
    };

    private static byte[] CreatePasswordVerifier(string password)
    {
        var verifier = new byte[48];
        RandomNumberGenerator.Fill(verifier.AsSpan(0, 16));
        Rfc2898DeriveBytes.Pbkdf2(password, verifier.AsSpan(0, 16), verifier.AsSpan(16), 600_000, HashAlgorithmName.SHA256);
        return verifier;
    }

    private static bool VerifyPassword(string? password, byte[] verifier)
    {
        if (password is not { Length: >= 3 and <= 16 })
            return false;
        Span<byte> derived = stackalloc byte[32];
        Rfc2898DeriveBytes.Pbkdf2(password, verifier.AsSpan(0, 16), derived, 600_000, HashAlgorithmName.SHA256);
        return CryptographicOperations.FixedTimeEquals(derived, verifier.AsSpan(16));
    }

    private static MachoWrappedException SecurePasswordError(int type) => MachoErrors.ThrowUserError(
        type == GeneralPassword ? "SCGeneralPasswordRequired" : "SCConfigPasswordRequired");

    private static MachoWrappedException WrongSecurePassword() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("The container password is incorrect.")));

    private bool CanManageSecureContainer(ClientSession session, Item item) =>
        item.OwnerId == session.CharacterId ||
        item.OwnerId == CorporationIdOf(session) && ((session.GetInt("corprole") ?? 0) & EquipmentConfigRoles) != 0;

    private async Task<IReadOnlyList<Item>> VisibleOwnedItemsAsync(ClientSession session, long character, CancellationToken token)
    {
        var owned = await items.OwnedByAsync(character, token);
        var hidden = await items.SecureLocationsWithoutAccessAsync(owned.Select(item => item.LocationId).Distinct().ToArray(),
            session.SecureContainerGrants(), token);
        return owned.Where(item => !hidden.Contains(item.LocationId)).ToArray();
    }

    public Task<bool> CanReadSecureLocationAsync(ClientSession session, long id, CancellationToken token) =>
        items.CanReadSecureContainerAsync(id, session.SecureContainerGrants(), token);

    private async Task RequireSecureVisibilityAsync(ClientSession session, long id, CancellationToken token)
    {
        if (!await items.CanReadSecureContainerAsync(id, session.SecureContainerGrants(), token))
            throw SecurePasswordError(GeneralPassword);
    }

    private async Task<T> SecureContainerCallAsync<T>(ServiceCall call, bool auditOnly, bool manage,
        Func<NpgsqlConnection, NpgsqlTransaction, Item, int, Task<T>> perform)
    {
        var token = call.Cancellation;
        if (ContextOf(call) is not { Kind: Kind.Container } context
            || await ContainerContentsContextAsync(call.Session, context.ItemId, token) is not { Kind: Kind.Container }
            || await items.GetAsync(context.ItemId, token) is not { Singleton: true } target
            || await types.GetAsync(target.TypeId, token) is not { } type
            || type.GroupId != AuditContainerGroup && (auditOnly || type.GroupId != SecureCargoGroup))
            throw MachoErrors.ThrowUserError("FakeItemNotFound");

        await RequireSecureVisibilityAsync(call.Session, target.LocationId, token);
        using var access = PgItemStore.AuthorizeSecureContainerItems(call.Session.SecureContainerGrants());
        return await items.WithSecureContainerAsync(context.ItemId, token, async (connection, transaction, item) =>
        {
            if (item.TypeId != target.TypeId || item.OwnerId != target.OwnerId || item.LocationId != target.LocationId)
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            if (manage && !CanManageSecureContainer(call.Session, item))
                throw MachoErrors.ThrowUserError("PermissionDeniedNeedEquipRole", ("corp", Py.Tuple(new PyInt(1), InventoryWire.Id(item.OwnerId))));
            return await perform(connection, transaction, item, type.GroupId);
        });
    }

    private async Task RequireSecurePasswordAsync(ServiceCall call, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item item, int type, bool requireEntry = false)
    {
        if (await items.ReadSecurePasswordAsync(connection, transaction, item.Id, type, call.Cancellation) is not { } password)
            return;
        var authorized = requireEntry
            ? call.Session.ConsumeSecureContainerPasswordEntry(item.Id, type, password.Revision)
            : call.Session.HasSecureContainerGrant(item.Id, type, password.Revision);
        if (!authorized)
            throw SecurePasswordError(type);
    }

    private Task LogSecureActionAsync(ServiceCall call, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item item, int action, long arg1, long arg2, bool success = true) =>
        items.AppendSecureLogAsync(connection, transaction, item.Id, new(
            0, nowUnixMs(), DockedLocationOf(call.Session) ?? call.Session.GetInt("solarsystemid") ?? item.LocationId,
            item.LocationId, item.Flag, call.Session.CharacterId!.Value, action, arg1, arg2, success), call.Cancellation);

    [Method("ALSCConfigGet")]
    public async ValueTask<PyValue> AlscConfigGet(ServiceCall call) =>
        new PyInt(await SecureContainerCallAsync(call, auditOnly: true, manage: false,
            (connection, transaction, item, _) => items.ReadSecureConfigurationAsync(connection, transaction, item.Id, call.Cancellation)));

    [Method("ALSCConfigSet")]
    public async ValueTask<PyValue> AlscConfigSet(ServiceCall call)
    {
        if (IdOf(call.Arg(0)) is not { } value || value is < 0 or > 31)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        return await SecureContainerCallAsync(call, auditOnly: true, manage: true, async (connection, transaction, item, _) =>
        {
            await RequireSecurePasswordAsync(call, connection, transaction, item, ConfigurationPassword, requireEntry: true);
            var previous = await items.ReadSecureConfigurationAsync(connection, transaction, item.Id, call.Cancellation);
            if (previous != value)
            {
                await items.SetSecureConfigurationAsync(connection, transaction, item.Id, (int)value, call.Cancellation);
                await LogSecureActionAsync(call, connection, transaction, item, 10, previous, value);
            }
            return None;
        });
    }

    [Method("ALSCLockItems")]
    public ValueTask<PyValue> AlscLockItems(ServiceCall call) => ChangeSecureLocksAsync(call, locked: true);

    [Method("ALSCUnlockItems")]
    public ValueTask<PyValue> AlscUnlockItems(ServiceCall call) => ChangeSecureLocksAsync(call, locked: false);

    private async ValueTask<PyValue> ChangeSecureLocksAsync(ServiceCall call, bool locked)
    {
        var arguments = call.Arg(0) switch { PyList list => list.Items, PyTuple tuple => tuple.Items, _ => [] };
        var ids = arguments.Select(IdOf).OfType<long>().Distinct().Order().ToArray();
        if (ids.Length == 0 || arguments.Any(argument => IdOf(argument) is not > 0))
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        var token = call.Cancellation;
        var changed = await SecureContainerCallAsync(call, auditOnly: true, manage: true, async (connection, transaction, container, _) =>
        {
            var configuration = await items.ReadSecureConfigurationAsync(connection, transaction, container.Id, token);
            var requireEntry = (configuration & (locked ? PasswordToLock : PasswordToUnlock)) != 0;
            if (requireEntry || (configuration & PasswordToOpen) != 0)
                await RequireSecurePasswordAsync(call, connection, transaction, container, GeneralPassword, requireEntry);

            await items.SetSecureConfigurationAsync(connection, transaction, container.Id, configuration, token);
            var changes = new List<ItemChanged>();
            var newFlag = locked ? PgItemStore.SecureLockedFlag : PgItemStore.SecureUnlockedFlag;
            foreach (var id in ids)
            {
                if (await items.LockAndGetAsync(connection, transaction, id, token) is not { } item || item.LocationId != container.Id)
                    throw MachoErrors.ThrowUserError("FakeItemNotFound");
                if (item.Flag == newFlag || !locked && item.Flag != PgItemStore.SecureLockedFlag)
                    continue;
                await items.SetSecureItemFlagAsync(connection, transaction, item, newFlag, token);
                await LogSecureActionAsync(call, connection, transaction, container, locked ? 7 : 8, item.TypeId, item.Quantity);
                changes.Add(new(item with { Flag = newFlag }, item.LocationId, item.Flag, item.Quantity));
            }
            return changes;
        });
        await statics.EnsureTypesAsync(changed.Select(change => change.After.TypeId), token);
        foreach (var change in changed)
            ShipNotifications.SendItemChange(call.Session, change, DogmaRow);
        return None;
    }

    [Method("ALSCLogGet")]
    public async ValueTask<PyValue> AlscLogGet(ServiceCall call)
    {
        var date = IdOf(call.Arg(0));
        var fromId = IdOf(call.Arg(1));
        var forward = call.Arg(2) is not PyBool { Value: false } && IdOf(call.Arg(2)) != 0;
        var fromMs = date is > 0 ? (date - Py.FileTimeFromUnixMs(0)) / TimeSpan.TicksPerMillisecond : null;
        var logs = await SecureContainerCallAsync(call, auditOnly: true, manage: false, async (connection, transaction, item, _) =>
        {
            var configuration = await items.ReadSecureConfigurationAsync(connection, transaction, item.Id, call.Cancellation);
            if ((configuration & PasswordToReadAuditLog) != 0)
                await RequireSecurePasswordAsync(call, connection, transaction, item, GeneralPassword);
            return await items.ReadSecureLogAsync(connection, transaction, item.Id, fromMs, fromId, forward, call.Cancellation);
        });
        return Py.Rowset(
            ["logID", "logDate", "inventoryMgrLocationID", "locationID", "flagID", "actorID", "actionID", "arg1", "arg2", "status"],
            logs.Select(log => Py.Tuple(
                InventoryWire.Id(log.Id), new PyLong(Py.FileTimeFromUnixMs(log.TimeMs)), InventoryWire.Id(log.InventoryLocationId),
                InventoryWire.Id(log.LocationId), new PyInt(log.Flag), InventoryWire.Id(log.ActorId), new PyInt(log.Action),
                InventoryWire.Id(log.Arg1), InventoryWire.Id(log.Arg2), new PyInt(log.Success ? 1 : 0))));
    }

    [Method("HasExistingPasswordSet")]
    public async ValueTask<PyValue> HasExistingPasswordSet(ServiceCall call)
    {
        var type = PasswordType(call.Arg(0));
        var exists = await SecureContainerCallAsync(call, auditOnly: false, manage: true,
            async (connection, transaction, item, _) =>
                await items.ReadSecurePasswordAsync(connection, transaction, item.Id, type, call.Cancellation) is not null);
        return exists ? PyBool.True : PyBool.False;
    }

    [Method("SetPassword")]
    public async ValueTask<PyValue> SetPassword(ServiceCall call)
    {
        var type = PasswordType(call.Arg(0));
        if (JsSemantics.StringValue(call.Arg(2)) is not { Length: >= 3 and <= 16 } password)
            throw MachoErrors.ThrowUserError("MinThreeLetters");
        var revision = Guid.NewGuid();
        var accepted = await SecureContainerCallAsync(call, auditOnly: false, manage: true, async (connection, transaction, item, group) =>
        {
            var old = await items.ReadSecurePasswordAsync(connection, transaction, item.Id, type, call.Cancellation);
            var valid = old is null || VerifyPassword(JsSemantics.StringValue(call.Arg(1)), old.Value.Verifier);
            if (valid)
                await items.SetSecurePasswordAsync(connection, transaction, item.Id, type, CreatePasswordVerifier(password), revision, group == AuditContainerGroup, call.Cancellation);
            if (group == AuditContainerGroup)
                await LogSecureActionAsync(call, connection, transaction, item, 5, type, 0, valid);
            return valid;
        });
        if (!accepted)
            throw WrongSecurePassword();
        call.Session.GrantSecureContainerAccess(ContextOf(call)!.ItemId, type, revision);
        return None;
    }

    [Method("EnterPassword")]
    public async ValueTask<PyValue> EnterPassword(ServiceCall call)
    {
        var type = PasswordType(call.Arg(0));
        var accepted = await SecureContainerCallAsync(call, auditOnly: false, manage: false, async (connection, transaction, item, group) =>
        {
            var state = await items.ReadSecurePasswordAsync(connection, transaction, item.Id, type, call.Cancellation);
            var valid = state is null || VerifyPassword(JsSemantics.StringValue(call.Arg(1)), state.Value.Verifier);
            if (group == AuditContainerGroup)
                await LogSecureActionAsync(call, connection, transaction, item, 9, type, 0, valid);
            return (valid, state?.Revision);
        });
        if (!accepted.valid)
            throw WrongSecurePassword();
        if (accepted.Revision is { } revision)
            call.Session.GrantSecureContainerAccess(ContextOf(call)!.ItemId, type, revision, entered: true);
        return PyBool.True;
    }

    [Method("RetrievePassword")]
    public async ValueTask<PyValue> RetrievePassword(ServiceCall call)
    {
        var type = PasswordType(call.Arg(0));
        var exists = await SecureContainerCallAsync(call, auditOnly: false, manage: true,
            async (connection, transaction, item, _) =>
                await items.ReadSecurePasswordAsync(connection, transaction, item.Id, type, call.Cancellation) is not null);
        throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(exists
            ? "This password cannot be retrieved. Use Set Password to change it with the current password."
            : "No password of that kind is set.")));
    }

    private async ValueTask<PyValue> WithSecureMoveAsync(ServiceCall call, Func<ServiceCall, ValueTask<PyValue>> move)
    {
        using var access = PgItemStore.AuthorizeSecureContainerItems(call.Session.SecureContainerGrants(),
            call.Session.CharacterId ?? 0, DockedLocationOf(call.Session) ?? call.Session.GetInt("solarsystemid") ?? 0, nowUnixMs());
        try
        {
            if (space is not null)
                await space.FlushModuleStateAsync(call.Session).WaitAsync(call.Cancellation);
            return await move(call);
        }
        catch (PostgresException error) when (error.SqlState == PgItemStore.SecurePasswordRequired)
        {
            throw SecurePasswordError(GeneralPassword);
        }
        catch (PostgresException error) when (error.SqlState == PgItemStore.SecureItemLocked)
        {
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Unlock the item in the secure container first.")));
        }
    }
}
