# OttoZampe

Read-only IMAP inbox scanner in C# (.NET 10, MailKit, SQLite). Fetches headers and envelopes only (no message bodies, no mailbox changes), persists scanned message metadata (`messages`), per-folder UID markers (`folder_state`), and sender triage decisions (`verdicts`) in `state.db` next to the config file, and writes a markdown sender summary with folder progress to `reports/yyyy-MM-dd-HHmmss.md` next to the config file.

## Setup

1. Create `accounts.json` in this directory (gitignored, keep secrets out of this file):

```json
{
  "accounts": [
    {
      "name": "personal",
      "provider": "gmail",
      "username": "you@gmail.com",
      "folders": ["all"],
      "aliases": ["alias@example.com"]
    },
    {
      "name": "work",
      "provider": "custom",
      "username": "you@example.com",
      "host": "imap.example.com",
      "port": 993
    }
  ]
}
```

`folders` is optional and defaults to `["INBOX"]`. `aliases` is optional and lists extra sender addresses owned by that account (used for conversation exclusion).

Recommended Gmail config: `"folders": ["all"]` (add `"spam"` if you also want spam scanned).

### Folder keywords and Gmail localization

Entries in `folders` can be literal IMAP folder names or case-insensitive keywords resolved through IMAP `SPECIAL-USE` (falling back to folder attributes when the server does not advertise the capability):

- `inbox` (`INBOX`, stays as is)
- `all` (`\All`)
- `spam` (`\Junk`)
- `trash` (`\Trash`)
- `sent` (`\Sent`)
- `drafts` (`\Drafts`)
- `archive` (`\Archive`)
- `important` (`\Important`)
- `flagged` (`\Flagged`)

Gmail localizes system folder names to the account language (for example, Italian accounts use `[Gmail]/Tutti i messaggi` instead of `[Gmail]/All Mail`). Using `"all"` resolves to the real localized folder automatically. State in `state.db` is keyed by the resolved real folder name, so switching between a keyword and its literal name shares the same state row.

On Gmail, `all` already includes `INBOX`. If both `inbox` and `all` are configured for a Gmail account, OttoZampe prints a dim hint line and deduplicates messages seen in both folders. If a keyword cannot be resolved on a server, OttoZampe reports a per-folder error naming the keyword and continues scanning the remaining folders.

To inspect the real folder names, special-use roles, and message counts for your configured accounts (read-only, no state changes, no report written):

```powershell
dotnet run -- --list-folders
dotnet run -- --list-folders --account personal
```

### Cross-folder deduplication

When multiple folders of the same account are scanned in one run (for example `inbox` and `all`), each logical message is counted once in the summary table and report:

1. On Gmail hosts (when `X-GM-EXT-1` is supported), messages are keyed by `X-GM-MSGID`.
2. Otherwise, messages are keyed by the `Message-Id` header.
3. If neither is present, messages fall back to `(folder, uid)`.

Deduplication is strictly per account (identical messages in different accounts are never merged), and each folder still advances its own UID state normally.

### Conversation exclusion

By default, OttoZampe leaves personal conversations out of the sender summary table and report cleanup groups (still strictly read-only, and conversations still advance folder UID state normally). A message is treated as a conversation when any of the following holds:

- It has an `In-Reply-To` or `References` header.
- Its `From` address matches the account's `username` or any configured entry in `aliases` (case-insensitive).
- On Gmail, its thread (`X-GM-THRID`) contains another message from either rule above seen in the same run. (Threads with multiple messages but no replies or own-sent messages, such as recurring same-subject newsletters, are not excluded.)

Limit: conversation detection only inspects messages scanned in the same run, so thread siblings that live in an older, not-yet-backfilled range may be missed until scanned together. Pass `--include-conversations` to disable conversation exclusion and include every message.

### Provider presets

- `gmail`: `imap.gmail.com:993` (SSL)
- `outlook`: `outlook.office365.com:993` (SSL)
- `icloud`: `imap.mail.me.com:993` (SSL)
- `yahoo`: `imap.mail.yahoo.com:993` (SSL)
- `custom`: requires explicit `host` and `port` (optional `useSsl`, defaults to `true`)

### Provider notes

- **Gmail**: Enable IMAP in Gmail settings (`Settings` -> `See all settings` -> `Forwarding and POP/IMAP`), turn on 2-Step Verification on your Google account, and generate a 16-character App Password at https://myaccount.google.com/apppasswords.
- **Gmail bandwidth**: Gmail enforces daily IMAP download limits (~2.5 GB/day). OttoZampe fetches headers only, which keeps traffic low, but for large mailboxes you should still work through the backlog in batches using `--backfill --backfill-size 5000` (or smaller) across runs instead of scanning everything at once.
- **Outlook / Microsoft personal accounts**: Personal Microsoft accounts require OAuth2 for IMAP and are not supported in v1 (app passwords only).

## Secrets

Password lookup order per account:
1. Windows Credential Manager entry (`otto-zampe:<accountname>`, lowercased)
2. Environment variable `OTTOZAMPE_PASS_<ACCOUNTNAME>` (uppercase) as fallback

OttoZampe logs which source was used (`credential manager` or `env var`) and never prints, logs, or writes passwords to disk.

### Windows Credential Manager (recommended, one-time setup)

Store an account password once (prompts without echo and strips spaces automatically, so Gmail App Passwords can be pasted directly):

```powershell
dotnet run -- --set-password leo
```

Check which configured accounts have a stored credential (`yes`/`no`, never prints secrets):

```powershell
dotnet run -- --list-passwords
```

Remove a stored credential:

```powershell
dotnet run -- --delete-password leo
```

Security note: credentials are stored encrypted by Windows Credential Manager for the current user (`CRED_PERSIST_LOCAL_MACHINE`, user-scoped on this machine). Any process running as that Windows user can read them. You can revoke Gmail App Passwords at any time at https://myaccount.google.com/apppasswords.

### Environment variable fallback (Windows or non-Windows)

Set one environment variable per account named `OTTOZAMPE_PASS_<ACCOUNTNAME>` (uppercase). On non-Windows OSes, the Credential Manager store is unavailable and this path is used automatically.

Windows PowerShell example:

```powershell
$env:OTTOZAMPE_PASS_PERSONAL = "your-app-password"
```

### Manual smoke test for Windows Credential Manager

Unit tests use an in-memory fake and never touch the real Windows Credential Manager. To smoke-test the Win32 integration on Windows with a throwaway account in a temporary config file:

```powershell
dotnet run -- --set-password selftest --config temp-accounts.json
dotnet run -- --list-passwords --config temp-accounts.json
cmdkey /list:otto-zampe:selftest
dotnet run -- --delete-password selftest
```

## Run

Normal run (scans newest `--limit` messages on a folder's first run, then scans all new messages above `last_uid` without truncation on subsequent runs):

```powershell
dotnet run -- --config accounts.json
```

Backfill run (scans older messages below `first_uid`, newest first, without scanning new mail; repeat until each folder reports fully covered):

```powershell
dotnet run -- --config accounts.json --backfill
dotnet run -- --config accounts.json --backfill --backfill-size 5000
```

Options:
- `--config <path>`: path to accounts config file (default `accounts.json`)
- `--account <name>`: limit scan, `--list-folders`, or `--summary` to one named account
- `--limit <N>`: max most recent messages to scan per folder on the first run only (default `2000`); subsequent normal runs scan all new messages without truncation
- `--backfill`: scan older messages below `first_uid` (newest first) and do not scan new mail
- `--backfill-size <N>`: max older messages to scan per folder per `--backfill` run (default `5000`)
- `--parallel <N>`: max accounts to scan concurrently (default: account count capped at `6`, minimum `1`; use `--parallel 1` for sequential scanning). Folders within one account always scan sequentially on a single IMAP connection.
- `--include-conversations`: disable conversation exclusion and include replies, own-sent mail, and Gmail conversation threads in the summary and report
- `--list-folders`: connect read-only and print each account's folders, special-use role, and message count (no state changes, no report written; honours `--config`, `--account`, `--parallel`, `--plain`, `--verbose`)
- `--summary`: read-only all-time sender summary from `state.db` (never connects to IMAP, never needs a password; supports `--config`, `--account`, `--top N=30`, `--min-count N=1`, `--unsub-only`, `--sort count|recent`, `--verdict keep|junk|unsure|none`, `--format table|md|json|compact`, `--include-conversations`, `--plain`)
- `--schema`: print the `state.db` schema, column meanings, and example `SELECT` queries as plain text
- `--query "SELECT ..."`: run a single read-only `SELECT` or `WITH` query against `state.db` (`--config`, `--rows N=200` max `2000`, `--format compact|json|table`, `--plain`)
- `--set-verdict <sender_address> <keep|junk|unsure> [--note "text"]`: record or update a sender triage verdict in `state.db` (`--config`, `--plain`)
- `--plain`: disable live progress widgets, borders, and ANSI color
- `--verbose`: include full exception stack traces on errors
- `--set-password <account>`: prompt without echo and store the account password in Windows Credential Manager
- `--delete-password <account>`: delete the account password from Windows Credential Manager
- `--list-passwords`: list configured accounts and whether a credential is stored (`yes`/`no`)

## Persistent message store (`state.db`)

Every scan persists deduplicated message headers in the `messages` table inside `state.db` in the same single SQLite transaction as `folder_state`, after the markdown report is written. If a run fails or is cancelled, neither `folder_state` nor `messages` is updated.

Tables in `state.db`:
- `messages`: `account`, `folder` (resolved real name), `uidvalidity`, `uid`, `message_key` (`X-GM-MSGID` or `Message-Id`), `sender_address` (lowercased), `sender_display`, `subject`, `date` (ISO UTC), `has_list_unsubscribe` (0/1), `list_id`, `is_conversation` (0/1), `labels` (JSON array of decoded Gmail labels, or `NULL` for non-Gmail). Primary key `(account, folder, uidvalidity, uid)`, indexed on `sender_address` and `account`.
- `verdicts`: `sender_address` (primary key, lowercased), `verdict` (`keep`, `junk`, or `unsure`), `note`, `decided_at` (ISO UTC), `source` (default `'cli'`).
- `folder_state`: per-account, per-folder UID markers (`uid_validity`, `first_uid`, `last_uid`, `scanned_count`).

Reruns use `INSERT OR REPLACE` so messages are never double-counted. A `UIDVALIDITY` change deletes old rows for that `(account, folder)` first. Deduplicated copies across folders in the same run are stored once under the folder where they were first seen.

### Gmail labels

On Gmail accounts (when `X-GM-EXT-1` is advertised), OttoZampe requests `X-GM-LABELS` in the same header fetch (no extra round trips, no message bodies), decodes IMAP modified UTF-7 names, and stores them as a JSON array in `messages.labels` (preserving system labels like `\Inbox`, `\Important`, `\Sent`). Non-Gmail providers store `NULL`. `--summary` prints a "Labels Seen" table (`label`, `messages`) so you can inspect which labels your server actually returns.

### Migrating an existing `state.db`

Existing `folder_state` rows are preserved automatically when `messages` and `verdicts` are created. Because earlier scans did not store per-message rows, delete `state.db` once and rescan to populate `messages`:

```powershell
Remove-Item state.db
dotnet run -- --config accounts.json
dotnet run -- --config accounts.json --backfill --backfill-size 20000
```

Repeat the `--backfill` command until all folders report fully covered.

## All-time summary, schema, queries, and verdicts

All commands below read only local `state.db` (never connect to IMAP, never ask for passwords).

All-time sender summary:

```powershell
dotnet run -- --summary
dotnet run -- --summary --account personal --top 50 --min-count 3 --unsub-only --sort count
dotnet run -- --summary --verdict none --format compact
dotnet run -- --summary --format json
dotnet run -- --summary --format md
```

Print database schema and example queries:

```powershell
dotnet run -- --schema
```

Run a safe read-only SQL query (`SELECT` or `WITH` only, opened with `Mode=ReadOnly` and `PRAGMA query_only=ON`, 10 s timeout, 200-char cell cap, default 200 rows / max 2000 rows):

```powershell
dotnet run -- --query "SELECT sender_address, COUNT(*) AS cnt FROM messages WHERE is_conversation = 0 GROUP BY sender_address ORDER BY cnt DESC LIMIT 20" --format compact
dotnet run -- --query "SELECT j.value AS label, COUNT(*) AS cnt FROM messages m, json_each(m.labels) j GROUP BY j.value ORDER BY cnt DESC" --format table
```

Record a triage verdict (the only write command outside scanning):

```powershell
dotnet run -- --set-verdict news@example.com junk --note "marketing newsletter"
dotnet run -- --set-verdict billing@bank.example keep --note "monthly statements"
```

## Using it with an AI agent

OttoZampe contains no AI or LLM calls. To triage senders with an external AI agent over the CLI:

1. Have the agent run `dotnet run -- --schema` once to learn the tables, columns, and example queries.
2. Have the agent run narrow aggregate queries with `dotnet run -- --query "..." --format compact` (or `dotnet run -- --summary --verdict none --format compact`) to inspect senders with minimal token overhead.
3. Have the agent record each decision via `dotnet run -- --set-verdict <sender_address> <keep|junk|unsure> --note "..."`.

Privacy note: `state.db` contains email subjects and sender addresses. It is gitignored and stays strictly local on your machine, but any query results returned to an AI agent are sent to that agent's model provider. Keep queries aggregated and narrow when minimizing data exposure.

## Output

In an interactive terminal, OttoZampe renders a header panel, live per-folder progress bars, a top-15 sender summary table, per-folder backfill progress lines, and a red error panel if any account or folder fails. Borders fall back to ASCII automatically when the console is not UTF-8 capable.

Output automatically degrades to plain text (no ANSI codes or live widgets) when stdout is redirected, the terminal is non-interactive (`TERM=dumb`), `--plain` is passed, or the `NO_COLOR` environment variable is set.

## Test

```powershell
dotnet test
```
