# ADR 0018: Server mods are trusted assemblies behind a small public API

- Status: accepted
- Date: 2026-12-24
- Relates to: ADR 0003 (modules own their data), ADR 0010 (shared foundations)

## Context

People who run a server want rules of their own: rewards, events, commands, limits. Without an extension point each of them edits the server and carries the
change through every update. The shared foundations already give a feature everything it needs, but their types are internal contracts that change freely, and a
feature is wired by hand in the host.

## Decision

1. **A mod is a .NET assembly in the server's process**, named by a manifest and loaded from `EVE_MODS_DIR` in a load context of its own. Assemblies the server
   has come from the server, so both sides mean the same types. There is no sandbox: .NET has none that would hold, and the guide says so. A script language or a
   separate process would need a second copy of the API and could not join a transaction of the server.
2. **`Eve.Modding` is the only project a mod refers to.** It wraps the foundations and the character services in facets (`Events`, `Jobs`, `Wallet`, …). It has
   no logic of its own; the host implements it with the same stores the game's features use. `ModApi.Version` guards breaking changes.
3. **Names are prefixed by the host** (`mod.<id>.` on the bus and in the scheduler, `<id>.` for content, the schema `mod_<id>`), so a mod cannot take a name of the
   server or of another mod.
4. **What a mod registers is applied only after its initialization succeeded.** A failing mod leaves nothing behind, and by default the server starts without it.
5. **A mod adds only content the server can run without the mod**: built-in objective types and the `emit` action. Running content outlives the mod.
6. **`ModWork` is one transaction.** Event and job contexts convert to it, so a reward and "this event is handled" commit together. Mail and gifts are kept in the
   legacy game store, which has transactions of its own; they take an operation key instead.
7. **Subscribers of a mod that is gone are forgotten at the next start**, because the bus keeps events for every known subscriber. A mod that failed to load keeps
   its place.
8. **The handlers of a mod have a lane of their own on the bus** (one delivery loop per mod) and a limit of 30 seconds, as its jobs do. The bus serves the subscribers of
   a lane one after another, so in the game's lane a slow mod would have held up the game's own handlers.
9. **Players write `!name` in chat.** The client sends slash commands to the server only for game master accounts. The line goes to the player alone, and the
   answer is shown as a line of the EVE System in the same channel.

## Consequences

- A slow handler delays only the events of its own mod. A mod can still exhaust the process or hold a row the game needs, as any code of the server can.
- Every mod with events adds a loop that looks at the database when an event is published and at each poll.
- Renaming a topic or changing a payload named in `GameTopics` is a breaking change; `ModHostTests` compares them with what the server publishes.
