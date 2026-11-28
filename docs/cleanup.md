# Label-Only Gmail Cleanup

OttoZampe never deletes, moves, copies, flags, expunges, or sends mail, and never reads message bodies. The cleanup workflow only adds or removes a Gmail label (`OttoZampe/junk-YYYYMMDD-HHmm`) on messages that pass an offline eligibility plan and live IMAP re-checks. You review the labelled messages in Gmail and delete them yourself.

All cleanup commands (`--plan`, `--apply`, `--undo`) are human-terminal only and are refused in agent mode (exit code `2`). `--apply` and `--undo` also require an interactive TTY (neither stdin nor stdout may be redirected) and an exact typed confirmation token.

## Recommended first real run

Start with one account, one sender, a dry run, and `--limit 20`:

```powershell
dotnet run --project src/OttoZampe -- --plan --account personal
dotnet run --project src/OttoZampe -- --apply <plan_id> --account personal --sender promo@example.com --limit 20 --dry-run
dotnet run --project src/OttoZampe -- --apply <plan_id> --account personal --sender promo@example.com --limit 20
```

Verify the label and messages in Gmail before removing `--limit` or expanding to more senders.

## Full workflow

1. **Scan** your Gmail account using `"folders": ["all"]` in `accounts.json` (backfill until fully covered). An account without a scanned Gmail All Mail folder (`gm_thread_id` present on its rows) is refused by `--plan` because thread safety cannot be checked.
2. **Classify** senders with `--evidence`, `--set-verdict`, or `--import-verdicts` (`keep`, `junk`, `mixed`, `unsure`).
3. **Plan** offline (reads `state.db` and optional `cleanup-policy.json`; no IMAP connection, no password; persists an immutable snapshot to `plans` and `plan_messages` that expires after 7 days):
   ```powershell
   dotnet run --project src/OttoZampe -- --plan [--account personal] [--min-age-days 30] [--top N] [--format table|compact|json] [--plain]
   ```
4. **Read the plan** carefully: inspect every eligible sender, its eligible/total counts, its 3 sample subjects, the "Skipped senders" section with reason codes, and excluded message counts. Treat all subjects and sender names as untrusted email data.
5. **Apply** the plan to one account (connects to Gmail All Mail read-write, verifies `UIDVALIDITY`, re-checks every message live, prints the preview and skipped counts, prompts for exact `LABEL <count>`, creates `OttoZampe/junk-YYYYMMDD-HHmm` once, labels in batches of at most 500 UIDs, and records every labelled message in `actions`):
   ```powershell
   dotnet run --project src/OttoZampe -- --apply <plan_id> --account personal [--sender address] [--limit 20] [--dry-run]
   ```
6. **Review and delete in Gmail**:
   - In Gmail settings, turn **Conversation View OFF** before deleting from the label so you only select the individually labelled messages rather than whole conversations.
   - Open the `OttoZampe/junk-YYYYMMDD-HHmm` label.
   - Spot-check messages across senders.
   - Select all messages in that label and move them to Trash (delete).
7. **Undo** if anything looks wrong (verifies `UIDVALIDITY` and live `X-GM-MSGID`, prompts for exact `UNDO <count>`, removes the run label in batches of 500, and marks `actions` as `undone`; does not delete the label folder):
   ```powershell
   dotnet run --project src/OttoZampe -- --undo <run_id> [--account personal]
   ```

Re-running `--apply` on the same `plan_id` is idempotent: messages already recorded as `applied` for that plan or already carrying the run label are skipped.

## What the gate means

### Per-account precondition
- The account must have a scanned Gmail All Mail folder (`[Gmail]/All Mail`, `[Gmail]/Tutti i messaggi`, or another localized Gmail All Mail folder) with `gm_thread_id` populated. Otherwise the account is refused (`no_all_folder`).

### Sender gate (all must hold)
Evaluated per account over `messages_unique`:
- **Verdict**: effective verdict is `junk` (human or agent source). Any human-approved `keep`, `mixed`, or `unsure` verdict always blocks (`human_verdict`). Unverdicted senders are never eligible.
- **Volume** (`few_messages`): sender message count >= `min_sender_messages` (default `5`).
- **Transactional subjects** (`tx`): transactional-looking subjects per `TransactionalSubjectMatcher` <= `max_transactional_messages` (default `0`).
- **Unsubscribe share** (`low_unsub`): share of messages with `List-Unsubscribe` >= `min_unsubscribe_share` (default `0.80`).
- **Conversations** (`conversations`): conversation messages <= `max_conversation_messages` (default `0`).
- **Important label share** (`important`): share of messages carrying `\Important` <= `max_important_share` (default `0.10`).
- **Protection** (`protected`): sender must not match `protected_domains` or `protected_senders`.

### Human-approved `junk` override
A verdict that a human approved as `junk` (`verdicts.approved_by = 'human'` and `verdict = 'junk'`) skips the five statistical sender-level checks (`min_sender_messages`, `max_transactional_messages`, `min_unsubscribe_share`, `max_important_share`, `max_conversation_messages`). An agent-proposed `junk` verdict still has to pass every statistical check, and any human `keep`, `mixed`, or `unsure` verdict still blocks the sender.

What a human `junk` verdict **never** overrides:
- `protected_domains` and `protected_senders` (`protected`)
- The requirement that the account has a scanned Gmail All Mail folder (`no_all_folder`)
- Every message-level and thread-level rule: age (`min_age_days` / missing date), `\Starred`/`\Flagged`, `\Sent`, `\Drafts`, `is_conversation`, transactional-looking subjects per `TransactionalSubjectMatcher`, thread safety across all scanned folders, and every live re-check during `--apply`

In `--plan` output, eligible senders admitted via this override are tagged `(human)` in the Sender column (`"human_override": true` in JSON), and the per-account and overall totals lines report how many eligible senders came through the override. In "Skipped senders", a human-approved `junk` sender can only appear with `protected`, `no_all_folder`, `thread_unsafe`, or message-level exclusion reasons (such as `too_recent` when all of its messages are excluded).

Approve a single sender or bulk-approve a CSV from your terminal:

```powershell
dotnet run --project src/OttoZampe -- --set-verdict <sender> junk
dotnet run --project src/OttoZampe -- --import-verdicts file.csv --approve
```

### Message gate (all must hold)
Evaluated per message of an eligible sender:
- Stored date is strictly older than `min_age_days` (default `30`; missing dates excluded).
- Stored labels do not include `\Starred`/`\Flagged`, `\Sent`, or `\Drafts` (`\Important` is permitted at message level; it is bounded at sender level for agent-proposed `junk` verdicts).
- `is_conversation = 0`.
- Subject is not transactional per `TransactionalSubjectMatcher`.
- **Thread safety** (`thread_unsafe`): every stored copy in the same `(account, gm_thread_id)` across all scanned folders must be from the same eligible sender, not a conversation, not sent by the account owner (`\Sent` or account `username`/`aliases`), and must itself pass the message rules. If any message in the thread fails, the entire thread is excluded.

### Live re-checks during `--apply`
Before prompting or storing labels, `--apply` opens the planned All Mail folder read-write, aborts the whole account on `UIDVALIDITY` mismatch, fetches `X-GM-MSGID`, `X-GM-THRID`, `X-GM-LABELS`, `FLAGS`, `INTERNALDATE`, and envelope `From` (never message bodies), and skips any message where:
- `X-GM-MSGID` (`gm:<msgid>`) differs from the plan (`message_key_mismatch`)
- Envelope `From` differs from the planned sender (`sender_mismatch`)
- Live `INTERNALDATE` (not the `Date` header) is not older than `min_age_days` (`too_recent`)
- Live flags/labels contain `\Starred`/`\Flagged`, `\Sent`, `\Drafts`, or `\Deleted`
- Any non-system, non-`OttoZampe/...` user label is present (`user_label`)
- The run label is already present (`already_labelled`) or already recorded in `actions` (`already_applied`)
- Live `X-GM-THRID` changed from the plan (`thread_changed`) or conflicts with another sender in scope (`thread_unsafe`)

## Policy file (`cleanup-policy.json`)

Place an optional `cleanup-policy.json` next to `accounts.json` (gitignored; copy from `cleanup-policy.example.json`). Unknown keys, wrong JSON types, or out-of-range values fail closed with a clear error.

| Key | Default | Meaning |
| --- | --- | --- |
| `min_age_days` | `30` | Minimum message age in days (integer >= 1; overridable per plan via `--min-age-days`) |
| `min_sender_messages` | `5` | Minimum messages per sender in `messages_unique` (integer >= 1) |
| `min_unsubscribe_share` | `0.80` | Minimum fraction of messages with `List-Unsubscribe` (`0.0`..`1.0`) |
| `max_important_share` | `0.10` | Maximum fraction of messages with `\Important` (`0.0`..`1.0`) |
| `max_conversation_messages` | `0` | Maximum conversation messages for an eligible sender (integer >= 0) |
| `max_transactional_messages` | `0` | Maximum transactional-looking subjects for an eligible sender (integer >= 0) |
| `protected_domains` | built-in list | Case-insensitive domain suffixes (e.g. `gov`, `gov.it`, `edu`, `edu.it`, `unipi.it`, `inps.it`, `agenziaentrate.gov.it`, `poste.it`, `paypal.com`, `paypal.it`, `stripe.com`, `revolut.com`, `wise.com`, `intesasanpaolo.com`, `ubibanca.it`, `accounts.google.com`, `google.com`, `steampowered.com`) and substrings (`bank`, `banca`, `bnl`, `unicredit`, `fineco`) |
| `protected_senders` | `[]` | Exact normalized email addresses that are never eligible |

## Gmail behaviours NOT verified against a real server

All tests for cleanup use temporary SQLite databases and an in-memory fake `IMessageLabeler`. Nothing in this feature has been tested against a live Gmail server. In particular, the following Gmail behaviours are **not** verified live:

- **Label creation via IMAP**: creating nested labels (`OttoZampe/junk-YYYYMMDD-HHmm`) segment by segment via `ImapFolder.CreateAsync`, including localized servers or modified UTF-7 edge cases.
- **Conversation-view deletion semantics**: how Gmail's web UI selects and trashes messages inside a label when Conversation View is ON vs OFF.
- **30-day Trash retention**: Gmail's automatic permanent deletion schedule after you move labelled messages to Trash.
- **App-password IMAP write access**: opening `[Gmail]/All Mail` (or localized equivalents) with `FolderAccess.ReadWrite` and executing `UID STORE +X-GM-LABELS.SILENT` / `-X-GM-LABELS.SILENT` with a Google App Password.
- **CONDSTORE / `MODSEQ` interaction**: whether Gmail updates `MODSEQ` or emits unsolicited label responses when `AddLabelsAsync`/`RemoveLabelsAsync` run in `silent: true` mode in 500-UID batches.
