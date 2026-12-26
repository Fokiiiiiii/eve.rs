using Eve.Content;
using Eve.Data;
using Eve.Events;
using Eve.Scheduler;
using Eve.Sde;
using Eve.Services;
using Npgsql;

namespace Eve.Modding;

/// <summary>Everything the server gives a mod. The same object serves the mod from its initialization until the server stops.</summary>
public interface IModContext
{
    ModManifest Manifest { get; }

    /// <summary>The folder the mod was loaded from, for files it ships with.</summary>
    string Directory { get; }

    /// <summary>The server's clock in milliseconds since the Unix epoch. Use it for game time, never <see cref="DateTime.UtcNow"/>.</summary>
    long NowMs { get; }

    IModLog Log { get; }
    IModConfig Config { get; }

    /// <summary>What happened in the game, delivered exactly once per subscriber, also after a restart.</summary>
    IModEvents Events { get; }

    /// <summary>Work for later and periodic work; both survive a restart.</summary>
    IModJobs Jobs { get; }

    IModCommands Commands { get; }
    IModChat Chat { get; }
    IModWebhooks Webhooks { get; }
    IModRules Rules { get; }
    IModPlayers Players { get; }
    IModWindows Windows { get; }
    IModWallet Wallet { get; }
    IModItems Items { get; }
    IModSkills Skills { get; }
    IModStandings Standings { get; }
    IModMail Mail { get; }
    IModSpace Space { get; }

    /// <summary>Missions, events and achievements with objectives and a deadline.</summary>
    IModContent Content { get; }

    /// <summary>The mod's own data in PostgreSQL.</summary>
    IModStorage Storage { get; }

    /// <summary>The official static data (item types, solar systems, and every other table).</summary>
    IModStaticData StaticData { get; }

    /// <summary>The calls of the client.</summary>
    IModRpc Rpc { get; }

    /// <summary>Does several things in one transaction: when <paramref name="work"/> throws, none of them happened.</summary>
    Task<T> InTransactionAsync<T>(Func<ModWork, Task<T>> work, CancellationToken cancellationToken = default);

    /// <summary>The same without a result.</summary>
    Task InTransactionAsync(Func<ModWork, Task> work, CancellationToken cancellationToken = default);
}

public interface IModLog
{
    void Info(string message);
    void Warning(string message);
    void Error(string message, Exception? error = null);
}

/// <summary>The settings of the mod: <c>config.json</c> in its folder.</summary>
public interface IModConfig
{
    /// <summary>The whole file as <typeparamref name="T"/> (property names are not case sensitive). A missing file gives a new <typeparamref name="T"/>, so its initial values are the defaults.</summary>
    T Get<T>() where T : class, new();
}

/// <summary>A game event with its payload read; see <see cref="GameTopics"/> for the topics and their payloads.</summary>
/// <param name="Payload">The event's data.</param>
/// <param name="Context">The transaction the event is handled in; it can be given as a <see cref="ModWork"/>. What is written through it is committed together with "this event is handled".</param>
public sealed record ModEvent<T>(T Payload, EventContext Context);

public interface IModEvents
{
    /// <summary>
    /// Handles the events of a topic: an exact name, or a prefix with a star (<c>content.mission.*</c>). <paramref name="name"/> identifies this subscriber for good: the server remembers
    /// under it how far the mod has read. A handler that throws is tried again later.
    /// </summary>
    void On(string name, string topic, DomainEventHandler handler, StartAt startAt = StartAt.Now);

    /// <summary>The same with the payload read as <typeparamref name="T"/>.</summary>
    void On<T>(string name, string topic, Func<ModEvent<T>, CancellationToken, Task> handler, StartAt startAt = StartAt.Now) where T : class;

    /// <summary>The full topic of one of the mod's own events: <c>mod.&lt;mod id&gt;.&lt;name&gt;</c>. Other mods subscribe to that.</summary>
    string TopicOf(string name);

    /// <summary>Announces one of the mod's own events.</summary>
    Task<long> PublishAsync(string name, object? payload, string? key = null, CancellationToken cancellationToken = default);

    /// <summary>Announces it in the transaction of the change it is about: the event exists exactly when the change does.</summary>
    Task<long> PublishAsync(ModWork work, string name, object? payload, string? key = null, CancellationToken cancellationToken = default);
}

public interface IModJobs
{
    /// <summary>Names the handler of a kind of job. Register it at every start, also for the jobs scheduled before a restart.</summary>
    void Handle(string name, JobHandler handler);

    /// <summary>Runs the handler periodically. Runs missed while the server was down are made up by a single one. A changed interval takes effect at the next start.</summary>
    void Every(string name, TimeSpan interval, JobHandler handler);

    /// <summary>Runs a job once after a delay. A waiting job of the same name and key is replaced.</summary>
    Task<long> ScheduleAsync(string name, TimeSpan delay, object? payload = null, string? key = null, CancellationToken cancellationToken = default);

    /// <summary>The same in the transaction of the change it belongs to.</summary>
    Task<long> ScheduleAsync(ModWork work, string name, TimeSpan delay, object? payload = null, string? key = null, CancellationToken cancellationToken = default);

    /// <summary>Cancels a waiting job. False when there was none.</summary>
    Task<bool> CancelAsync(string name, string key, CancellationToken cancellationToken = default);
}

/// <summary>Who may use a command.</summary>
public enum ModCommandAccess
{
    /// <summary>Everybody, by writing <c>!name</c> in any chat channel. Game masters may also write <c>/name</c>.</summary>
    Player,

    /// <summary>Only accounts with a game master role.</summary>
    GameMaster,
}

/// <summary>One use of a command.</summary>
/// <param name="Player">Who used it.</param>
/// <param name="Argument">What follows the name, trimmed.</param>
public sealed record ModCommandCall(ModPlayer Player, string Argument)
{
    /// <summary>The argument's words; a quoted part is one word.</summary>
    public IReadOnlyList<string> Words { get; } = ModWords.Split(Argument);
}

/// <summary>Runs a command and gives the text the player is shown; null or an empty text shows nothing.</summary>
public delegate Task<string?> ModCommandHandler(ModCommandCall call, CancellationToken cancellationToken);

public sealed record ModCommand(string Name, string Description, ModCommandHandler Handler)
{
    public ModCommandAccess Access { get; init; } = ModCommandAccess.Player;
}

public interface IModCommands
{
    /// <summary>Adds a command. Its name has 2 to 32 lower-case letters, digits or underscores and is not that of a command of the server or of another mod.</summary>
    void Add(ModCommand command);
}

/// <summary>The players in the game now. The handlers here are live signals: they are not repeated and are lost when the server stops. Use <see cref="IModEvents"/> for what must not be missed.</summary>
public interface IModPlayers
{
    IReadOnlyList<ModPlayer> Online { get; }

    /// <summary>The player if the character is in the game.</summary>
    ModPlayer? Find(long characterId);

    IReadOnlyList<ModPlayer> InSolarSystem(long solarSystemId);
    IReadOnlyList<ModPlayer> InStation(long stationId);

    /// <summary>The id of the character with exactly this name, in the game or not.</summary>
    Task<long?> FindIdByNameAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>The name of a character, in the game or not.</summary>
    Task<string?> NameOfAsync(long characterId, CancellationToken cancellationToken = default);

    /// <summary>Shows every player a message. Returns how many it was sent to.</summary>
    int Broadcast(string text);

    void OnEntered(Func<ModPlayer, CancellationToken, Task> handler);
    void OnLeft(Func<ModPlayer, CancellationToken, Task> handler);
    void OnDocked(Func<ModPlayer, CancellationToken, Task> handler);
    void OnUndocked(Func<ModPlayer, CancellationToken, Task> handler);
    void OnSolarSystemChanged(Func<ModPlayer, CancellationToken, Task> handler);
}

/// <summary>A balance after a change.</summary>
/// <param name="Repeated">True when the operation key had been used already: nothing was changed now.</param>
public sealed record ModWalletChange(long CharacterId, decimal Balance, bool Repeated);

/// <summary>The ISK of characters. Every change is an entry of the wallet journal with the reason. An operation key belongs to one payment: using it again changes nothing.</summary>
public interface IModWallet
{
    /// <summary>The balance; null when the character has no wallet.</summary>
    Task<decimal?> BalanceAsync(long characterId, CancellationToken cancellationToken = default);

    /// <summary>Gives ISK (a negative amount takes it) in a transaction of its own and tells the client.</summary>
    /// <exception cref="ModRefusedException">The wallet does not exist, does not hold enough or cannot hold more.</exception>
    Task<ModWalletChange> AdjustAsync(long characterId, decimal amount, string reason, string operationKey, CancellationToken cancellationToken = default);

    /// <summary>The same as a part of a work. The client is told after the commit.</summary>
    Task<ModWalletChange> AdjustAsync(ModWork work, long characterId, decimal amount, string reason, string operationKey, CancellationToken cancellationToken = default);
}

/// <summary>The server refused what the mod asked for; the message can be shown to a player.</summary>
public sealed class ModRefusedException(string message, Exception? inner = null) : Exception(message, inner);

public interface IModItems
{
    /// <summary>Puts new items in the hangar of a character that is docked in a station. Ships and blueprints are made one by one, at most 64 at a time.</summary>
    /// <exception cref="ModRefusedException">The type does not exist, the quantity is not allowed or the character is not docked in a station.</exception>
    Task GiveAsync(long characterId, int typeId, long quantity = 1, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts items in the redeeming queue of the character's account, where a player finds gifts and collects them at any station. The character need not be in the game. False: the
    /// operation key was used for this account already and nothing was sent.
    /// </summary>
    /// <param name="label">What the queue shows as the reason for the gift.</param>
    /// <exception cref="ModRefusedException">The type or the character does not exist, or the quantity is not allowed.</exception>
    Task<bool> SendGiftAsync(long characterId, int typeId, long quantity, string label, string operationKey, CancellationToken cancellationToken = default);

    /// <summary>How many units of a type the character has in the hangar of the station it is docked in. Assembled ships and other single items do not count.</summary>
    /// <exception cref="ModRefusedException">The character is not docked in a station.</exception>
    Task<long> CountAsync(long characterId, int typeId, CancellationToken cancellationToken = default);

    /// <summary>Takes items out of the same hangar: all of them or, when there are not enough, none.</summary>
    /// <exception cref="ModRefusedException">There are not enough, or the character is not docked in a station.</exception>
    Task TakeAsync(long characterId, int typeId, long quantity = 1, CancellationToken cancellationToken = default);
}

public interface IModSkills
{
    /// <summary>The trained level of a skill, 0 to 5.</summary>
    Task<int> LevelAsync(long characterId, int skillTypeId, CancellationToken cancellationToken = default);

    /// <summary>Sets the trained level of a skill, up or down, and corrects the training queue.</summary>
    /// <exception cref="ModRefusedException">The skill or the character does not exist, or the level is not 0 to 5.</exception>
    Task SetLevelAsync(long characterId, int skillTypeId, int level, CancellationToken cancellationToken = default);

    /// <summary>Gives skill points the player can put into any skill. Returns how many such points there are now.</summary>
    Task<long> GivePointsAsync(long characterId, long points, CancellationToken cancellationToken = default);

    /// <summary>The same as a part of a work.</summary>
    Task<long> GivePointsAsync(ModWork work, long characterId, long points, CancellationToken cancellationToken = default);
}

/// <summary>What NPC corporations, factions and agents think of a character, from -10 to 10. The values are the base standings, without the effect of the character's social skills.</summary>
public interface IModStandings
{
    /// <summary>The standing of an owner (a corporation, a faction or an agent) toward the character; 0 when there is none.</summary>
    Task<double> GetAsync(long characterId, long ownerId, CancellationToken cancellationToken = default);

    /// <summary>Adds to the standing of an owner toward the character and gives the new value. The reason is in the character's standing history.</summary>
    Task<double> AdjustAsync(long characterId, long ownerId, double change, string reason, CancellationToken cancellationToken = default);

    /// <summary>The same as a part of a work.</summary>
    Task<double> AdjustAsync(ModWork work, long characterId, long ownerId, double change, string reason, CancellationToken cancellationToken = default);

    /// <summary>The security status of the character, -10 to 10.</summary>
    Task<double> SecurityStatusAsync(long characterId, CancellationToken cancellationToken = default);
}

public interface IModMail
{
    /// <summary>
    /// Sends a mail of the game to a character, in the game or not. The body may use the client's mail markup (<c>&lt;br&gt;</c>, <c>&lt;b&gt;</c>, <c>&lt;url=...&gt;</c>).
    /// False: a mail with this operation key was sent already.
    /// </summary>
    /// <param name="subject">At most 150 characters.</param>
    /// <param name="body">At most 8000 characters.</param>
    /// <param name="senderId">Who the client shows as the sender: an NPC corporation or a character. The default is CONCORD.</param>
    /// <exception cref="ModRefusedException">The character does not exist.</exception>
    Task<bool> SendAsync(long characterId, string subject, string body, string operationKey, long senderId = 1000125, CancellationToken cancellationToken = default);
}

/// <summary>NPCs that were made.</summary>
/// <param name="Name">The name of the profile or pool they came from.</param>
public sealed record ModNpcSpawn(string Name, int Spawned);

public sealed record ModPosition(double X, double Y, double Z);
public sealed record ModSite(long InstanceId, string Code, string Name, long ExpiresMs);

public sealed record ModSiteDefinition(string Name, Eve.Dungeons.DungeonDesign Design);
public sealed record ModSiteEvent(long InstanceId, int SolarSystemId, string Code, string Name, string State);

public interface IModSpace
{
    /// <summary>Places one existing NPC profile at the given coordinates in metres. Returns its ship id.</summary>
    Task<long> PlaceNpcAsync(int systemId, string profile, ModPosition position, CancellationToken cancellationToken = default);
    Task<long> PlaceNearAsync(int systemId, string profile, long celestialId, CancellationToken cancellationToken = default);
    Task<bool> RemoveNpcAsync(long shipId, CancellationToken cancellationToken = default);

    /// <summary>Places a private definition on the system scanner. Events arrive on Events.TopicOf("site").</summary>
    Task<ModSite> PlaceSiteAsync(int systemId, ModSiteDefinition definition, long expiresMs, CancellationToken cancellationToken = default);

    Task<bool> RemoveSiteAsync(long instanceId, CancellationToken cancellationToken = default);

    /// <summary>Publishes a dungeon from the scanner site catalog. Expiry is absolute Unix time in milliseconds.</summary>
    Task<ModSite> PublishSiteAsync(int systemId, int dungeonId, string name, long expiresMs, CancellationToken cancellationToken = default);

    /// <summary>Makes NPCs around the ship of a player in space, armed and hostile as in a site. They are named as in the game master's <c>/npc</c>: a profile or a pool, by its name or a part of it.</summary>
    /// <param name="amount">1 to 50.</param>
    /// <exception cref="ModRefusedException">There is no such NPC, or the character is not in space.</exception>
    Task<ModNpcSpawn> SpawnNpcsAsync(long characterId, string npc, int amount = 1, CancellationToken cancellationToken = default);
}

public interface IModContent
{
    /// <summary>
    /// Adds a template of content. Its id begins with the mod's id and a dot. A mod uses the built-in objective types (<c>counter</c>, <c>forbid</c>, <c>manual</c>, <c>timer</c>) and the
    /// built-in action <c>emit</c>: running content is kept in the database, and the server must be able to go on with it after the mod is removed.
    /// </summary>
    void Define(ContentDefinition definition);

    /// <summary>Starts content for an owner (a character, a corporation, a solar system). With a <paramref name="uniqueKey"/> only one of them runs at a time.</summary>
    Task<StartResult> StartAsync(string definitionId, long owner, object? data = null, string? uniqueKey = null, CancellationToken cancellationToken = default);

    /// <summary>The same as a part of a work.</summary>
    Task<StartResult> StartAsync(ModWork work, string definitionId, long owner, object? data = null, string? uniqueKey = null, CancellationToken cancellationToken = default);

    /// <summary>Advances a <c>manual</c> objective.</summary>
    Task<bool> ProgressAsync(long instanceId, string objectiveId, double delta = 1, CancellationToken cancellationToken = default);

    /// <summary>The same as a part of a work.</summary>
    Task<bool> ProgressAsync(ModWork work, long instanceId, string objectiveId, double delta = 1, CancellationToken cancellationToken = default);

    Task<bool> AbandonAsync(long instanceId, string? reason = null, CancellationToken cancellationToken = default);
}

/// <summary>Named values as JSON, for the settings and counters of a mod, and a schema of its own for tables.</summary>
public interface IModStorage
{
    /// <summary>The PostgreSQL schema that belongs to the mod (<c>mod_&lt;mod id&gt;</c>).</summary>
    string Schema { get; }

    /// <summary>The connections of the server. Write only to <see cref="Schema"/>: the tables of the server change without notice.</summary>
    NpgsqlDataSource Source { get; }

    /// <summary>Applies the mod's own SQL migrations that have not been applied, in the order of their names. A released migration never changes.</summary>
    Task<IReadOnlyList<string>> MigrateAsync(IEnumerable<Migration> migrations, CancellationToken cancellationToken = default);

    Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default);
    Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default);

    /// <summary>Changes a value without losing a change made at the same time. The function gets the present value, or the default when there is none.</summary>
    Task<T> UpdateAsync<T>(string key, Func<T?, T> change, CancellationToken cancellationToken = default);

    /// <summary>The same as a part of a work, for example that of an event.</summary>
    Task<T> UpdateAsync<T>(ModWork work, string key, Func<T?, T> change, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>The values whose key begins with the prefix, in the order of their keys.</summary>
    Task<IReadOnlyList<KeyValuePair<string, T>>> ListAsync<T>(string prefix, int limit = 1000, CancellationToken cancellationToken = default);
}

/// <summary>An item type of the static data.</summary>
public sealed record ModItemType(int TypeId, string Name, int GroupId, int CategoryId, bool Published);

public interface IModStaticData
{
    Task<ModItemType?> TypeAsync(int typeId, CancellationToken cancellationToken = default);

    /// <summary>The one item type a name or a type id stands for; null when none or several do.</summary>
    Task<ModItemType?> FindTypeAsync(string nameOrId, CancellationToken cancellationToken = default);

    /// <summary>The English name of a solar system.</summary>
    Task<string?> SolarSystemNameAsync(long solarSystemId, CancellationToken cancellationToken = default);

    /// <summary>Every table of the static data, by its official name.</summary>
    SdeReader Reader { get; }
}

/// <summary>Answers a call of the client, or passes it on with <paramref name="next"/> and may change the arguments or the result.</summary>
public delegate ValueTask<Eve.Marshal.PyValue> ModRpcFilter(ServiceCall call, Func<ServiceCall, ValueTask<Eve.Marshal.PyValue>> next);

public interface IModRpc
{
    /// <summary>Adds a service under a new name. The services of the server cannot be replaced; use <see cref="Filter"/> to change what one of them answers.</summary>
    void Register(IService service);

    /// <summary>
    /// Runs around every call of a method the client makes to a service or to an object bound from it. The first mod loaded is the outermost. A call the client nests in a bind
    /// (<c>MachoBindObject</c>) does not pass here. Throw <see cref="MachoErrors.ThrowUserError"/> to refuse a call with a message.
    /// </summary>
    void Filter(string service, string method, ModRpcFilter filter);
}
