# Writing a server mod

A mod is a .NET class library the host loads at its start. It reacts to what happens in the game, adds commands, pays players, runs events with
objectives, keeps its own data and can change what the server answers the client. It needs no change of the server and no change of the client.

The public API is the project [`Eve.Modding`](../../dotnet/src/Eve.Modding). A complete example is
[`Eve.SampleMod`](../../dotnet/samples/Eve.SampleMod); the tests run it in the real host.

> **A mod is trusted code.** It runs in the process of the server with all of its rights: files, network and database. The manifest and the
> separate load contexts keep mods from disturbing each other by accident; they are no protection against a hostile one. Load only mods you trust.

## Try the example

```sh
cd dotnet
dotnet build samples/Eve.SampleMod -c Release
mkdir -p ../mods/hunting
cp samples/Eve.SampleMod/bin/Release/net10.0/* ../mods/hunting/
```

Set `EVE_MODS_DIR` to the full path of the `mods` folder and start the server. The log says `mod hunting 1.0.0 loaded`.

| Setting | Meaning |
|---|---|
| `EVE_MODS_DIR` | The folder with one sub-folder per mod. Without it no mod is loaded. |
| `EVE_MODS_STRICT=1` | A mod that cannot be loaded stops the start. By default it is left out and the log says why. |
| `EVE_MOD_RENDERER=0` | Disable Carbon window delivery on the Rust network front. Enabled by default. Restart the front and reconnect. |
| `EVE_MODS_SCHEMA` | The PostgreSQL schema of the values the mods store (default `mods`). |

Players write commands in a chat channel (`!hunt`), so those need the server's chat (`EVE_XMPP_ENABLED`). A game master can also use `/hunt`, which
works without it: the client sends slash commands to the server only for accounts with a game master role.

## The parts of a mod

```
mods/
  hunting/
    mod.json            the manifest
    config.json         the settings (optional)
    Eve.SampleMod.dll   the assembly, with the libraries it needs beside it
```

`mod.json`:

| Member | Meaning |
|---|---|
| `id` | The identity: 2 to 40 lower-case letters, digits or underscores. It names the mod's events, jobs and tables, so **it never changes**. |
| `name`, `version`, `description` | For people. |
| `apiVersion` | The `ModApi.Version` the mod was written for, now `1`. The server refuses a version it does not serve. |
| `assembly`, `entry` | The file with the mod and the full name of its class. |
| `dependencies` | Ids of mods that must load first. A mod is left out when one of them is. |
| `enabled` | `false` keeps the folder without loading it. |

The project file refers to `Eve.Modding` without copying what the server has already:

```xml
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
  <EnableDynamicLoading>true</EnableDynamicLoading>
</PropertyGroup>
<ItemDefinitionGroup>
  <ProjectReference><Private>false</Private></ProjectReference>
</ItemDefinitionGroup>
<ItemGroup>
  <ProjectReference Include="path/to/dotnet/src/Eve.Modding/Eve.Modding.csproj" ExcludeAssets="runtime" />
  <None Include="mod.json;config.json" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

Libraries the server has too always come from the server. Any other library comes from the mod's folder, and two mods may use different versions of it.

## A first mod

```csharp
public sealed class GreeterMod : IMod
{
    public sealed record Settings { public string Text { get; init; } = "Welcome!"; }

    public Task InitializeAsync(IModContext mod, CancellationToken cancellationToken)
    {
        var settings = mod.Config.Get<Settings>();
        mod.Players.OnEntered((player, _) => { player.Notify(settings.Text); return Task.CompletedTask; });
        mod.Commands.Add(new ModCommand("where", "Names your solar system.", async (call, token) =>
            call.Player.SolarSystemId is { } system ? await mod.StaticData.SolarSystemNameAsync(system, token) : "Nowhere."));
        return Task.CompletedTask;
    }
}
```

1. **`InitializeAsync` registers** event handlers, jobs, commands, content, services and filters. Registering later is an error. Nothing of it is active
   before the method has returned; when it throws, nothing is kept and the server starts without the mod.
2. **`StartedAsync`** runs when the server is built. From here on start content, schedule jobs, publish events and act on characters.
3. **`StoppingAsync`** has ten seconds, while the database is still open.

## What the context offers

| `mod.` | Use it to |
|---|---|
| `Events` | Handle game events and announce the mod's own. Each is delivered exactly once per handler, also after a restart. |
| `Jobs` | Do something later or periodically. Jobs survive a restart. |
| `Commands` | Add `!name` for players or, with `Access = GameMaster`, for game masters. `!help` lists them, `/mods` lists the mods. |
| `Players` | See who is online and where, show a message, react to entering, leaving, docking, undocking and jumping. |
| `Windows` | Open, update and close a form for a player and handle its answers. |
| `Wallet` | Read, pay and take ISK. |
| `Items` | Give to, count in and take from the station hangar of a docked character; send a gift to anybody's redeeming queue. |
| `Skills` | Read and set skill levels, give free skill points. |
| `Standings` | Read and change what NPC corporations, factions and agents think of a character; read the security status. |
| `Mail` | Send a mail of the game, also to a character that is not in the game. |
| `Space` | Make NPCs around a player's ship. |
| `Content` | Run missions, events and achievements with objectives and a deadline. |
| `Storage` | Keep values as JSON by key, or own tables in the schema `mod_<id>`. |
| `StaticData` | Look up item types and solar systems; `Reader` reads every table of the official static data. |
| `Rpc` | Add a service for the client, or run around a call the client makes. |
| `Config`, `Log`, `NowMs`, `Directory` | Settings, the server log, the server's clock, the mod's folder. |

Methods that refuse for a reason a player can understand throw `ModRefusedException`. A command shows its message to the player; any other exception goes
to the log and the player reads only that the command failed.

### Windows

API version 1 includes `mod.Windows`. Try `!huntwindow` with the sample loaded. To add a form, register a command in `InitializeAsync`:

```csharp
mod.Commands.Add(new ModCommand("survey", "Pick a destination.", (call, _) =>
{
    var form = new ModWindow("survey", "Next trip", [
        new("status", ModElementKind.Header, "Choose one"),
        new("where", ModElementKind.Choice, "Destination") { Options = ["Station", "Gate"] },
        new("notes", ModElementKind.TextInput, "Notes") { MaxLength = 80 },
        new("save", ModElementKind.Button, "Confirm"),
        new("close", ModElementKind.Button, "Close")
    ]);
    mod.Windows.Show(call.Player, form, (answer, ct) =>
    {
        if (answer.ElementId == "close")
            mod.Windows.Close(answer.Player, answer.WindowId);
        else
            mod.Windows.Update(answer.Player, answer.WindowId,
                new("status", ModElementKind.Header, "Selected option " + answer.Values["where"]));
        return Task.CompletedTask;
    });
    return Task.FromResult<string?>(null);
}));
```

A window belongs to this mod and one character session. `Show` takes a snapshot and replaces any window of the same id.
`Update` replaces the element with the supplied id and its subtree. Other fields retain their drafts. A new revision retires the old answers.
`Close` retires the window. These operations return false for a disconnected player or a missing target window. Invalid descriptions throw
`ArgumentException`. Leaving the character or stopping the mod cancels the handler token and forgets the windows. Honor cancellation and
recheck gameplay permissions in the handler. A player can submit an open form more than once.

* Use unique element ids within a window. Ids use 1–48 ASCII letters, digits, underscores or hyphens. Titles allow 120 characters.
  Width is 300–1600 and height 200–1200. Allow up to 96 elements, six levels including the top level, and 64 KiB of serialized JSON.
* Use `Text` or `Header` for plain text (up to 2048 characters). Markup and links are escaped. `Icon` takes a positive item `TypeId`
  and uses packaged client art. `Progress` takes a whole percentage in `Value`. Put elements in the `Children` of a `Row` or `Column`.
* `Button` submits all enabled fields as strings keyed by id. `Enabled = false` also disables descendants. With no enabled button,
  each field has an Apply action and submits under its own id. `TextInput` is a single line (default 128, maximum 512).
  `Number` accepts integers from `Min` to `Max` inclusive (defaults 0 and 100). `Checkbox` uses `true` or `false`.
  `Choice` and `List` use one-based row numbers into `Options` (1–64 labels, up to 256 characters each).
  Set `Value` for an initial selection. Defaults are empty text, the minimum number, false, the first option and zero progress.

**Without the renderer.** The host uses the stock information dialog for forms and docked messages, and an incoming transmission for
in-space notices. If transmissions are suppressed, use `!modui` to see open codes and `!modui CODE` to reopen one as a dialog.
Controls are numbered in reading order. In the example, enter `!modui CODE 1 2` to choose Gate, `!modui CODE 2 bring supplies` to set
notes and `!modui CODE 3` to confirm. Use the code shown in the latest dialog. Number 0 closes the server form.
These private commands require the server's XMPP chat. Without it the stock view is read-only for ordinary players.
Layout, custom sizing and icons become text, type ids and percentages. An update displays another message. Dismissing a stock message
does not close the server form, and the server cannot take a displayed dialog back.

**Delivery.** The Rust front embeds the fixed ASCII renderer from `crates/eve-net/src/mod_windows.py` after TiDi in the GPS login
callback. Only JSON data travels in `OnModWindow`. On character entry the host sends a greeting. The handler replies with
`modWindows.Ready(1)`. Windows opened before that reply use the stock view for their lifetime. A failed draw falls back to a dialog.
A second login unregisters the previous handler, including when delivery is disabled. No mod supplies Python or a service name.

The client contracts are `carbon/common/script/net/GPS.py` (`__Execute`), `eve/client/script/parklife/gameui.py` (`OnRemoteMessage`)
and `transmissionMgr.py` (`OnIncomingTransmission`, `Telecom`). Neither stock notification returns the user's selection.
Agent dialogs require an agent and mail actions refer to stored messages. The mod form creates neither. The delivery reference is
EveJS `network/tcp/handshake.js` and `services/serverHealth/serverHealthClientDelivery.js`. Here the fixed handler accepts a closed
set of controls and calls only the window service.

### Events

`GameTopics` has the topics a mod can rely on with their payloads: NPC kills, ship losses, agent missions, industry jobs, structures, standings, security
status, wars and content. The bus carries more, but those may change without a new API version. A topic may end in a star (`content.hunting.*`).

```csharp
mod.Events.On<NpcKilledEvent>("bonus", GameTopics.NpcKilled, async (kill, token) =>
{
    if (kill.Payload.CharacterId <= 0) return;
    await mod.Wallet.AdjustAsync(kill.Context, kill.Payload.CharacterId, 10_000, "Bonus", $"kill:{kill.Context.Event.Id}", token);
    kill.Context.AfterCommit(_ => { mod.Players.Find(kill.Payload.CharacterId)?.Notify("Bonus paid."); return Task.CompletedTask; });
});
```

- The first argument names the handler for good: the server remembers under it how far the mod has read. Renaming it starts a new one.
- A handler that throws is tried again later, and the next events wait for it. After the last try the server sets the event aside as a dead letter
  (table `dead_letters` of the events schema) and goes on. When you can never handle an event, return instead of throwing.
- A handler, like a job, has 30 seconds. Then its token is cancelled and it counts as failed. The handlers of one mod run one after another; they never hold up the game's.
- A new handler sees the events from now on; `StartAt.Beginning` also gives it the old ones that are still kept.
- Events are kept while a handler has not read them. After a mod is removed or disabled the server forgets its handlers at the next start. When the mod
  fails to load they keep their place, so nothing is lost while it is repaired.
- The mod's own event `completed` has the topic `mod.<id>.completed`; other mods subscribe to that.

### Exactly once

A handler and a job each run in a database transaction, a `ModWork`. Give `kill.Context` or the job's context to the methods that accept a work, and what
they do is committed together with "this event is handled". For anything else open one:

```csharp
await mod.InTransactionAsync(async work =>
{
    await mod.Wallet.AdjustAsync(work, buyer, -price, "Ticket", $"ticket:{id}", token);
    await mod.Storage.UpdateAsync<int>(work, $"tickets:{buyer}", count => count + 1, token);
}, token);
```

`Items`, `Mail` and `Skills.SetLevelAsync` have transactions of their own. `SendGiftAsync` and `SendAsync` take an **operation key**, and a repeated one does
nothing, so a retried handler sends one gift. Build the key from what the reward is for (the event id, the content instance), never from the time or a random
number. `GiveAsync`, `TakeAsync` and `SetLevelAsync` have none: use them in commands, and prefer a gift in a handler.

Do not call a method without a work inside a transaction that has already changed the same character: the two wait for each other.

### Content

```csharp
mod.Content.Define(new ContentDefinition("hunting", "hunting.hunt",
    [new ObjectiveDef("kills", "counter", new { topic = GameTopics.NpcKilled, where = new { characterId = "$owner" } }, Target: 10)])
{
    DurationMs = 3_600_000,
});
mod.Events.On<ContentEvent>("done", GameTopics.Content("hunting", "completed"), RewardAsync);
```

The first argument is the kind (it is in the topic), the second the id, which begins with the mod's id. Objectives are `counter` (matching events),
`forbid` (fails on a matching event), `timer` and `manual` (`ProgressAsync`). The owner is any number, usually a character. The running content is in the
database: it goes on after a restart, and rewards belong in the handler of `completed`. See [the foundations](FOUNDATIONS.md) for the runtime itself.

### Calls of the client

`Rpc.Filter("service", "Method", (call, next) => …)` runs around a call. Return something else, change the arguments with `call.WithArgs(...)`, change the
result of `next(call)`, or throw `ModRefusedException` to refuse it with a message on the player's screen. The client expects exact shapes: look at the
service in `dotnet/src` before you change a result. A filter does not see calls the client nests in a bind (`MachoBindObject`), nor calls between services.

A service of the server cannot be replaced, and `Rpc.Register` refuses a name that exists.

## Rules

- Write only to your own tables. Those of the server change without notice.
- Use `mod.NowMs`, not the system clock.
- `Players` signals are live and not repeated; `ModPlayer` shows the present state, not the one at the signal. Use `Events` for what must not be missed.
- Do not start timers or threads: use `Jobs`. Do not block: every method that waits has an `Async` form.
- Log what an operator needs. Never log chat, mail or account data.

## Versions

`ModApi.Version` grows with every breaking change of a public type of `Eve.Modding`; an addition does not change it. The types a mod sees from the projects
behind it (`Eve.Content`, `Eve.Events`, `Eve.Marshal`, `Eve.Services`, `Eve.Sde`) are part of the server: build a mod again for each version of the server.
