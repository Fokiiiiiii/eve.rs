# Server operations

Run one PostgreSQL-backed Host per scheduler schema. Set `EVE_OPS_PIPE` to a unique local pipe name in both the Host and operator environments before startup. Leaving it unset disables the pipe. Only processes running as the Host OS user should have access to that account. They have full operator rights.

Use `dotnet eve-host.dll --ops COMMAND ARGUMENTS` from the binary directory. In the game use `/COMMAND ARGUMENTS` with the account roles below. IDs are decimal. Times are UTC in `yyyy-MM-ddTHH:mm:ssZ` format. Replace the uppercase placeholders.

| Access | Commands |
| --- | --- |
| CLI only | `createaccount NAME`, `passwd NAME` |
| ADMIN or ACCOUNTMANAGEMENT | `accounts`, `account ID` |
| ADMIN | `grant ID ROLE+ROLE`, `revoke ID ROLE+ROLE` |
| ADMIN or BANNING | `ban ID [until UTC] REASON`, `unban ID`, `bans` |
| ADMIN | `stop UTC REASON`, `restart UTC REASON`, `cancelstop`, `maintenance on\|off` |
| ADMIN | `audit [actor=ID] [character=ID] [command=NAME] [target=TEXT] [since=UTC] [before=ROW_ID]` |
| ADMIN or GMH | `announce all MESSAGE`, `announce system ID MESSAGE`, `announce corp ID MESSAGE`, `reports [open\|done]`, `report ID open\|done` |
| Staff | `pilots`, `status` |
| PETITIONEE | `petitions`, `petition ID`, `answer ID TEXT`, `closepetition ID` |

Enter one password line on standard input when creating an account or changing its password. Interactive input is hidden. Do not include a password in arguments. Leave `EVE_DEV_SKIP_PASSWORD` off. Use the role names accepted by `EVE_GM_ACCOUNTS` without the `ROLE_` prefix. Startup grants are reapplied on every start. Role changes disconnect the account to refresh session permissions. Bans disconnect immediately and expire at the specified instant, or remain until lifted.

The audit records the command, target, result and actor. Actor 0 denotes the local CLI (`cli.ban`, for example) or startup (`startup.grant`). Game commands include the leading slash. Filters combine with AND. Use the last row ID as `before` for the next 100 records.

Maintenance gates new logins for this process. Existing sessions stay connected. Staff means ADMIN, CONTENT, GML, GMH, QA or EXT_GM1 through EXT_GM4. Status counts outbox events still needed by at least one matching subscriber and reports due, running and failed jobs.

A planned stop survives a Host restart. Cancel it before scheduling a replacement. Pilots receive the reason and deadline on scheduling and character entry, then reminders at the remaining one-hour, fifteen-minute and five-minute marks. The client runs the final countdown. Exit 0 stops the stack. Exit 75 requests a restart from `tools/server/start-server.sh` or `tools/windows/start-server.ps1`.

Select a character and open My Petitions to submit a General request. Staff can use the Support queue or the commands above. Private comments are staff-only. Public replies remain in the thread after closure. CLI replies have no character sender.

## Compatibility

The client contract comes from `machobase.py` (PasswordHash), `machoNet.py` (connection refusal and shutdown), `gameui.py` (OnServerMessage and shutdown timer), and `petition.py` and `petitionWindow.py` (lists, replies and creation). The supplied client sources identify V24.02. The local inbox replaces the disabled creation path in EveJS `services/support/petitionerService.js`. Announcements use the client server-message dialog instead of EveJS chat broadcasts. Validate localization and the full flow on the target V24.01 client before deployment.
