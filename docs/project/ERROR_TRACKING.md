# Error tracking

The Host and the game client can both report their errors to a Sentry-compatible server (Sentry itself, or a self-hosted one such as Rustrak). Give each
its own project. A DSN is configuration: it is read from the environment and is never committed.

## Host

| Variable | Meaning |
|---|---|
| `SENTRY_DSN` | The DSN of the Host's project. Nothing is reported when it is empty. |
| `SENTRY_ENVIRONMENT` | The environment name of the events (default `development`). |

The Host reports unhandled exceptions, every RPC that fails with an unexpected exception (the RPC's name and text are in the `problem` extra), and, as warnings,
the dispatcher's problems that have no exception. Every line of its error log that tells of a failure is reported too (tag `source: log`), at most once a
minute for lines that differ in numbers only; traces, client statistics and audit lines are not. The release is `eve-rs@<version>+<commit>`. Refusals the client expects (`UserError`) are not problems.
`eve-sim` and `eve-net` do not report; the Host's log names a lost link to them.

The process inherits a `SENTRY_DSN` of the user's environment, so set it explicitly where the Host is started if another application uses that variable.

## Client

The client has its own Sentry SDK (`monolithsentry`). It takes its DSN from `EVE_CLIENT_SENTRY_DSN`, and **reports to the game's publisher when the variable is not
set**, so set it in the environment the client is started from:

```powershell
$env:EVE_CLIENT_SENTRY_DSN = 'https://<key>@<host>/<project>'
```

The events carry the local variables of the stack frames and the ids of the account, the character and the machine. Send them only to a server you trust.
