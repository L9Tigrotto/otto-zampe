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
      "folders": ["INBOX"]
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

`folders` is optional and defaults to `["INBOX"]`.

### Provider presets

- `gmail`: `imap.gmail.com:993` (SSL)
- `outlook`: `outlook.office365.com:993` (SSL)
- `icloud`: `imap.mail.me.com:993` (SSL)
- `yahoo`: `imap.mail.yahoo.com:993` (SSL)
- `custom`: requires explicit `host` and `port` (optional `useSsl`, defaults to `true`)

### Provider notes

- **Gmail**: Enable IMAP in Gmail settings, enable 2-Step Verification on your Google account, and generate an App Password to use as the password.
- **Gmail bandwidth**: Gmail enforces daily IMAP download limits (~2.5 GB/day). OttoZampe fetches headers only, which keeps traffic low, but for large mailboxes you should still work through the backlog in batches using `--backfill --backfill-size 5000` (or smaller) across runs instead of scanning everything at once.
- **Outlook / Microsoft personal accounts**: Personal Microsoft accounts require OAuth2 for IMAP and are not supported in v1 (app passwords only).

## Secrets

Set one environment variable per account named `OTTOZAMPE_PASS_<ACCOUNTNAME>` (uppercase). OttoZampe never logs or writes passwords to disk.

Windows PowerShell example:

```powershell
$env:OTTOZAMPE_PASS_PERSONAL = "your-app-password"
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
- `--limit <N>`: max most recent messages to scan per folder on the first run only (default `2000`); subsequent normal runs scan all new messages without truncation
- `--backfill`: scan older messages below `first_uid` (newest first) and do not scan new mail
- `--backfill-size <N>`: max older messages to scan per folder per `--backfill` run (default `5000`)

## Test

```powershell
dotnet test
```
