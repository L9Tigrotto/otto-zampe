<p align="center"><img src="docs/brand/icon.png" width="128" alt=""></p>

# otto-zampe

Local, read-only Gmail inbox triage. It scans message headers, helps you classify senders, and labels old junk mail so you can delete it in bulk from Gmail yourself.

- **Scans headers only.** Sender, subject, date, unsubscribe flag and Gmail labels go into a local SQLite file. Message bodies are never read.
- **Classifies senders.** An AI assistant (or you) proposes keep, junk, mixed or unsure per sender. The assistant only reads; you import its answers from a CSV.
- **Cleans up by labelling.** A deterministic gate picks old bulk mail from junk senders and adds one Gmail label. You review it, then delete from that label in Gmail. `--undo` removes the label.
- **Several accounts at once**, scanned in parallel.

## What it can change in your mailbox

It never deletes, moves, copies, flags, expunges or sends mail. The only mailbox write is adding or removing a Gmail label, and only through `--apply` and `--undo`, which ask you to type the exact number of messages to confirm. A source-scan test fails the test suite if any other mailbox-changing call appears.

Everything stays on your machine: `accounts.json`, `state.db` and `reports/` are gitignored. App passwords live in Windows Credential Manager, not in files.

## Quick start

Requires the .NET 10 SDK. Gmail needs 2-Step Verification and an app password (https://myaccount.google.com/apppasswords) for each account. Windows is needed for the credential store; elsewhere use environment variables (see the reference).

```powershell
dotnet publish src/OttoZampe -c Release -o dist
Copy-Item accounts.example.json accounts.json   # then edit it
dotnet dist\OttoZampe.dll --set-password main   # stores the app password, hidden input
dotnet dist\OttoZampe.dll --scan --limit 20000
```

From the repo you can use `dotnet run --project src/OttoZampe -- <command>` instead of `dotnet dist\OttoZampe.dll <command>`.

To run it from any folder as `ottozampe <command>`, add this to your PowerShell profile (`notepad $PROFILE`), with your repo path:

```powershell
$env:OTTOZAMPE_HOME = 'D:\Projects\otto-zampe'
function ottozampe { & "$env:OTTOZAMPE_HOME\dist\OttoZampe.exe" @args }
```

`OTTOZAMPE_HOME` makes commands without `--config` use the `accounts.json` and `state.db` in that folder. Use a PowerShell function, not a `.cmd` or batch wrapper: `cmd.exe` re-parses arguments. Hints the tool prints still show the full `dotnet ...\OttoZampe.dll` command, which works too.

## Typical workflow

| Step | Command |
|---|---|
| Scan new mail | `--scan` |
| Fill in older mail | `--scan --backfill-size 20000` |
| See sender statistics | `--summary` or `--evidence --unverdicted --top 30` |
| Import verdicts from a CSV | `--import-verdicts verdicts.csv --dry-run`, then without `--dry-run` |
| Build a cleanup plan | `--plan` |
| Check live state, label nothing | `--apply <plan_id> --account <name> --dry-run` |
| Label the messages | `--apply <plan_id> --account <name>` (or `--apply latest`) |
| Delete | In Gmail, open the label, select all, delete (Trash keeps it 30 days) |
| Take a label back | `--undo <run_id> [--account <name>]` (or `--undo latest`) |

Start small: apply one sender with `--sender <address> --limit 20` and check the label in Gmail before a full run.

## Documentation

- [docs/cleanup.md](docs/cleanup.md): the gate, the policy file, apply and undo, safety checks.
- [docs/classify-senders.md](docs/classify-senders.md): how to classify senders with an AI assistant.
- [docs/agent-prompt.md](docs/agent-prompt.md): a ready prompt for a read-only agent and the allowlist pattern.
- [docs/reference.md](docs/reference.md): every command, option, the database schema, migrations and output formats.

## Limits and honest notes

- Labelling uses Gmail IMAP extensions, so cleanup works with Gmail only. Scanning works with any IMAP server.
- Tested on real Gmail accounts with Italian and English mail. The subject matcher that protects account, order, security and payment mail knows Italian and English only.
- Agent mode is a guardrail, not a security boundary. A program that can run a shell as you can ignore it. Restrict the agent's permissions instead (see `docs/agent-prompt.md`).
- Deleting is done by you in Gmail. Deleted mail stays in Trash for 30 days. The next normal scan removes it from the local database, except when the server reports a folder as empty (not pruned on purpose, so a server glitch cannot wipe local rows).
- Not affiliated with Google.

## Development

```powershell
dotnet build
dotnet test
```

Sources are in `src/OttoZampe`, tests in `tests/OttoZampe.Tests`.

`docs/brand/icon.svg` is the icon's source. `icon.png` (256 px) and `icon@2x.png` (512 px) are rendered from it with Chrome (`--headless=new --screenshot --window-size=512,512 --default-background-color=00000000`, with `--force-device-scale-factor=0.5` for the 256 px one: a headless window narrower than about 500 px lays the page out wider and cuts the icon). `docs/social-preview.html` makes the repository's social preview the same way, at 1280 x 640.

## License

MIT, see [LICENSE](LICENSE).
