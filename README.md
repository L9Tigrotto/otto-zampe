# OttoZampe

Read-only IMAP inbox scanner in C# (.NET 10, MailKit, SQLite). Fetches headers and envelopes only (no message bodies, no mailbox changes), tracks both `first_uid` (oldest scanned) and `last_uid` (newest scanned) per account and folder in `state.db` next to the config file, and writes a markdown sender summary with folder progress to `reports/yyyy-MM-dd-HHmmss.md` next to the config file.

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
- `--account <name>`: limit scan or `--list-folders` to one named account from config
- `--limit <N>`: max most recent messages to scan per folder on the first run only (default `2000`); subsequent normal runs scan all new messages without truncation
- `--backfill`: scan older messages below `first_uid` (newest first) and do not scan new mail
- `--backfill-size <N>`: max older messages to scan per folder per `--backfill` run (default `5000`)
- `--parallel <N>`: max accounts to scan concurrently (default: account count capped at `6`, minimum `1`; use `--parallel 1` for sequential scanning). Folders within one account always scan sequentially on a single IMAP connection.
- `--include-conversations`: disable conversation exclusion and include replies, own-sent mail, and Gmail conversation threads in the summary and report
- `--list-folders`: connect read-only and print each account's folders, special-use role, and message count (no state changes, no report written; honours `--config`, `--account`, `--parallel`, `--plain`, `--verbose`)
- `--plain`: disable live progress widgets, borders, and ANSI color
- `--verbose`: include full exception stack traces on errors
- `--set-password <account>`: prompt without echo and store the account password in Windows Credential Manager
- `--delete-password <account>`: delete the account password from Windows Credential Manager
- `--list-passwords`: list configured accounts and whether a credential is stored (`yes`/`no`)

## Output

In an interactive terminal, OttoZampe renders a header panel, live per-folder progress bars, a top-15 sender summary table, per-folder backfill progress lines, and a red error panel if any account or folder fails. Borders fall back to ASCII automatically when the console is not UTF-8 capable.

Output automatically degrades to plain text (no ANSI codes or live widgets) when stdout is redirected, the terminal is non-interactive (`TERM=dumb`), `--plain` is passed, or the `NO_COLOR` environment variable is set.

## Test

```powershell
dotnet test
```
