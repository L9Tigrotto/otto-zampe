# Label-Only Gmail Cleanup

OttoZampe never deletes, moves, copies, flags, expunges, or sends mail, and never reads message bodies. The cleanup workflow only adds or removes a Gmail label (`OttoZampe/junk-YYYYMMDD-HHmm`) on messages that pass an offline eligibility plan and live IMAP re-checks. You review the labelled messages in Gmail and delete them yourself.

All cleanup commands (`--plan`, `--apply`, `--undo`) are human-terminal only and are refused in agent mode (exit code `2`). `--apply` (including `--dry-run`), `--undo`, `--set-verdict`, and `--import-verdicts --approve` also require an interactive TTY (neither stdin nor stdout may be redirected). Approving junk verdicts (`--set-verdict <sender> junk` or `--import-verdicts --approve`), `--apply`, and `--undo` all require an exact typed confirmation token (`APPROVE <n>`, `LABEL <count>`, or `UNDO <count>`).

**Guardrail, not a security boundary**: Interactive TTY checks and typed tokens (`APPROVE <n>`, `LABEL <count>`, `UNDO <count>`) protect humans against mistakes and accidental automation. They are **not** a security boundary against a shell-capable AI agent, which could drive a pseudo-terminal or write `state.db` directly. The real boundary is the agent's permission allowlist (allowing only `scripts\ottozampe-agent.cmd`) and OS/credential isolation.

## Recommended first real run

Start with one account, one sender, a dry run, and `--limit 20` (`--apply --dry-run` still needs an interactive terminal and stored password because it connects to Gmail and fetches live metadata):

```powershell
dotnet run --project src/OttoZampe -- --plan --account personal
dotnet run --project src/OttoZampe -- --apply <plan_id> --account personal --sender promo@example.com --limit 20 --dry-run
dotnet run --project src/OttoZampe -- --apply <plan_id> --account personal --sender promo@example.com --limit 20
```

Verify the label and messages in Gmail before removing `--limit` or expanding to more senders.

## Full workflow

1. **Scan and backfill until fully covered**: scan your Gmail account using `"folders": ["all"]` in `accounts.json`, then run `--backfill` repeatedly until the All Mail folder reports fully covered (`first_uid = 1`). An account without a scanned Gmail All Mail folder (`gm_thread_id` present on its rows, preferring the IMAP `SPECIAL-USE` `All` role stored in `folder_state.special_use`) is refused by `--plan` (`no_all_folder`). If the All Mail folder has no `folder_state` row or its `first_uid` is not `1`, `--plan` refuses the account (`incomplete_backfill`) until backfill finishes. When backfill reaches the oldest message it records `first_uid = 1` even if the lowest UIDs were deleted on the server; a database scanned by an older build may need one more `--backfill` run to record this. `--allow-incomplete-backfill` is not needed in normal use; it plans from incomplete local data (apply-time live thread checks still run).
2. **Classify** senders with `--evidence`, `--set-verdict`, or `--import-verdicts` (`keep`, `junk`, `mixed`, `unsure`). Human-approved junk verdicts (`--set-verdict <sender> junk` or `--import-verdicts <file.csv> --approve`) list up to 40 affected senders and require typing `APPROVE <n>` (`--force` never skips confirmation).
3. **Plan** offline (reads `verdicts`, `folder_state`, `messages`, and `messages_unique` inside one read-only SQLite transaction plus optional `cleanup-policy.json`; no IMAP connection, no password; persists an immutable snapshot to `plans` and `plan_messages` that expires after 7 days; empty plans with no matching accounts or 0 eligible messages are not persisted):
   ```powershell
   dotnet run --project src/OttoZampe -- --plan [--account personal] [--min-age-days 30] [--top N] [--allow-incomplete-backfill] [--format table|compact|json] [--plain]
   ```
4. **Read the plan** carefully: inspect every eligible sender, its eligible/total counts, its 3 sample subjects, the "Skipped senders" section with reason codes, and excluded message counts. Treat all subjects and sender names as untrusted email data.
5. **Apply** the plan to one account (connects to Gmail All Mail read-write, verifies `UIDVALIDITY`, re-checks every message live against both the plan's stored policy and the current `cleanup-policy.json`, checks live thread safety (one search for mail newer than the plan, see below), shows live progress while it works (see **Progress** below), then plan age, account, label, per-sender breakdown with `(human)` override tags, and skipped counts, prompts for exact `LABEL <count>`, creates `OttoZampe/junk-YYYYMMDD-HHmm` once, writes `pending` rows to `actions` before each 500-UID `AddLabelsAsync` batch, and marks them `applied` after STORE succeeds):
   ```powershell
   dotnet run --project src/OttoZampe -- --apply <plan_id> --account personal [--sender address] [--limit 20] [--dry-run] [--thorough-threads]
   ```
   Flag notes: `--thorough-threads` (apply only) forces one `X-GM-THRID` search per candidate thread instead of the fast new-mail check (much slower; see "Live thread safety" below); `--sender` applies only to `--apply`; `--limit` in `--apply` caps messages to label in this run (whereas in scan it caps newest messages per folder on the first run); `--dry-run` in `--apply` still requires an interactive terminal and stored password because it fetches live IMAP metadata.
6. **Review and delete in Gmail**:
   - In Gmail settings, turn **Conversation View OFF** before deleting from the label so you only select the individually labelled messages rather than whole conversations.
   - Open the `OttoZampe/junk-YYYYMMDD-HHmm` label.
   - Spot-check messages across senders.
   - Select all messages in that label and move them to Trash (delete).
7. **Undo** if anything looks wrong (treats both `applied` and crashed-mid-batch `pending` rows as undoable; checks `UIDVALIDITY` and falls back to locating messages by `X-GM-MSGID` when `UIDVALIDITY` changed; verifies live `X-GM-MSGID` and label presence, shows the same header and live progress as apply, prints the sender breakdown, prompts for exact `UNDO <count>`, removes the run label in batches of 500 (with a live removal bar), and marks `actions` as `undone`; never deletes the label folder):
   ```powershell
   dotnet run --project src/OttoZampe -- --undo <run_id> [--account "personal"]
   ```

Re-running `--apply` on the same `plan_id` skips messages recorded (`pending` or `applied`) in any earlier run of that plan (`already_applied`), and applying ANY plan skips messages that already carry any `OttoZampe/junk-*` label live (`already_labelled`) so messages are not double-labelled across plans. If a batch fails or is cancelled after the server applied STORE, its `pending` rows remain in `actions` so `--undo` removes them and a rerun does not double-label them.

## What the gate means

### Per-account preconditions
- The account must have a scanned Gmail All Mail folder (`gm_thread_id` populated). Detection prefers the resolved IMAP `SPECIAL-USE` `All` role stored in `folder_state.special_use` and falls back to an allowlist of known localized Gmail All Mail names only when `special_use` is `NULL`. Otherwise the account is refused (`no_all_folder`).
- The All Mail folder's `folder_state` must exist with `first_uid = 1` (backfill complete). Otherwise the account is refused (`incomplete_backfill`) unless `--allow-incomplete-backfill` is passed.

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
- The requirement that the account has a fully backfilled scanned Gmail All Mail folder (`no_all_folder`, `incomplete_backfill`)
- Every message-level and thread-level rule: age (`min_age_days` / missing date), `\Starred`/`\Flagged`, `\Sent`, `\Drafts`, `is_conversation`, transactional-looking subjects per `TransactionalSubjectMatcher`, offline thread safety over stored copies, and every live re-check during `--apply` (including live `X-GM-THRID` thread search)

In `--plan` output, eligible senders admitted via this override are tagged `(human)` in the Sender column (`"human_override": true` in JSON), and the per-account and overall totals lines report how many eligible senders came through the override. In "Skipped senders", a human-approved `junk` sender can only appear with `protected`, `no_all_folder`, `incomplete_backfill`, `thread_unsafe`, or message-level exclusion reasons (such as `too_recent` when all of its messages are excluded).

Approve a single sender or bulk-approve a CSV from your interactive terminal (typing `APPROVE <n>` for junk rows):

```powershell
dotnet run --project src/OttoZampe -- --set-verdict <sender> junk
dotnet run --project src/OttoZampe -- --import-verdicts file.csv --approve
```

### Message gate (all must hold)
Evaluated per message of an eligible sender:
- Stored date is strictly older than `min_age_days` (default `30`; missing dates excluded).
- Stored labels do not include `\Starred`/`\Flagged`, `\Sent`, or `\Drafts` (`\Important` is permitted at message level; it is bounded at sender level for agent-proposed `junk` verdicts).
- `is_conversation = 0`.
- Subject is not transactional per `TransactionalSubjectMatcher` (`IsTransactional(s) = empty || STRONG || (WEAK && !PROMO)`; STRONG terms are never vetoed by promo words; limits: subjects without matching keywords, obfuscated spellings, or Unicode homoglyphs are not caught, and a few safe-side false positives such as security-product promos are accepted).
- **Offline thread safety** (`thread_unsafe`): every stored copy currently in `state.db` for the same `(account, gm_thread_id)` must be from the same eligible sender, not a conversation, not sent by the account owner (`\Sent` or account `username`/`aliases`), and must itself pass the message rules. If any stored message in the thread fails, the entire thread is excluded. Because local `state.db` can be stale relative to the server, `--apply` also enforces live thread safety via IMAP search below.

### Live re-checks during `--apply`
Before prompting or storing labels, `--apply` opens the planned All Mail folder read-write, aborts the whole account on `UIDVALIDITY` mismatch, fetches `X-GM-MSGID`, `X-GM-THRID`, `X-GM-LABELS`, `FLAGS`, `INTERNALDATE`, and envelope `From` + `Subject` (never message bodies), and skips any message where:
- `X-GM-MSGID` (`gm:<msgid>`) differs from the plan (`message_key_mismatch`)
- Envelope `From` differs from the planned sender (`sender_mismatch`)
- Live `From` matches `protected_domains` or `protected_senders` in either the plan's policy or the current `cleanup-policy.json` (`protected`)
- Sanitized live envelope `Subject` is empty or transactional per `TransactionalSubjectMatcher` (`transactional_live`)
- SHA-256 of live envelope `Subject` differs from `plan_messages.subject_hash` (`subject_mismatch`)
- Live `INTERNALDATE` (not the `Date` header) is not older than the stricter `min_age_days` of plan and current policy (`too_recent`)
- Live flags/labels contain `\Starred`/`\Flagged`, `\Sent`, `\Drafts`, or `\Deleted`
- Any non-system, non-`OttoZampe/...` user label is present (`user_label`)
- Any `OttoZampe/junk-*` label (current or previous run/plan) is already present (`already_labelled`) or the message was already recorded (`pending`/`applied`) in an earlier run of this plan (`already_applied`)
- Live `X-GM-THRID` changed from the plan (`thread_changed`)
- The live thread received a message the plan does not include (for example, a reply that arrived after scanning), skipping the whole thread (`thread_unsafe`); see below

### Live thread safety during `--apply`

`--plan` records a snapshot in `plan_messages.snapshot_last_uid`: the All Mail `folder_state.last_uid` at plan time, stored only when that folder is covered contiguously from UID 1 (`first_uid = 1`) under the same `UIDVALIDITY` as the planned messages. `last_uid` is used rather than the highest stored message UID because it is the scan's coverage claim: every All Mail UID up to it was fetched (the plan reads it in the same read transaction as the messages).

**Premise.** A Gmail thread gains members only through new arrivals, and a new arrival in All Mail always gets a UID above every UID that existed when the snapshot was taken. Every older thread member with a UID up to the snapshot was in `state.db` when the plan ran, and offline thread safety already required all of them to be planned messages from the same eligible sender. So at apply time it is enough to learn which threads received mail after the snapshot.

**Fast path (default).** After opening All Mail and verifying `UIDVALIDITY`, apply runs one `UID SEARCH UID <snapshot+1>:*`, keeps only UIDs above the snapshot (IMAP returns the highest UID for `N:*` even when `N` is above it), and fetches `X-GM-THRID` (with envelope and flags) for those UIDs in chunks of 500. Any planned message whose live `X-GM-THRID` is in that set is skipped as `thread_unsafe`, whoever sent the new message (a new message from the same junk sender also blocks the thread; it can be cleaned by a later plan). This is a constant number of IMAP requests (one search plus one fetch per 500 new messages) instead of one search per thread. If any new message comes back without a thread id, apply falls back to the per-thread search. All other live re-checks above are unchanged.

**Per-thread path.** Plans with no snapshot use the previous check: one `UID SEARCH X-GM-THRID <threadId>` per distinct candidate thread (cached, with a pause every 50 searches), skipping the thread if any live UID is outside the planned UIDs. This applies to plans created by builds before schema v7 and to plans built from an incomplete backfill (`--allow-incomplete-backfill`). For those, apply prints one notice that it will be slow; run `--plan` again for a fast apply. `--thorough-threads` forces this path for any plan. On a 7,000-message plan this is about 6,900 searches and can take 15 to 40 minutes.

**Limits.** The fast path does not detect Gmail re-threading old messages after the plan (an existing message with a UID at or below the snapshot moving into a candidate thread). Gmail does not normally do this, but it is theoretically possible; use `--thorough-threads` if you want that covered. Like the per-thread path, it only sees All Mail, so thread members in Spam or Trash are not considered. As a related guard, `--plan` treats a thread as unsafe when any of its All Mail copies lacks a Gmail message key, because such a copy can never be planned.

**Progress.** In an interactive terminal, apply and undo open with a header panel (account, folder, plan or run ID, plan age, label) and show live progress rows in the same layout as the scan: connecting and opening the folder, the thread check (new messages since the plan, then how many threads are blocked; per-thread search count on the slow path), and `Live metadata` as an `x/N` bar. The display stops before the preview (sender table plus a summary panel with the count to label or undo and skipped messages by reason) and before the typed `LABEL <count>` / `UNDO <count>` prompt. After confirmation a second bar tracks each 500-UID label batch, then a result panel shows the account, label, run ID, labelled or removed count, skipped by reason and elapsed time. After apply, the undo hint points at the running build (`dotnet "<build dir>\OttoZampe.dll" --undo <run_id> --account "<name>"`), so it works for both the published `dist` build and `dotnet run`. `--plan` (table format only) shows rows for reading verdicts and messages, evaluating senders and saving the snapshot. With `--plain`, redirected output, `NO_COLOR` or `TERM=dumb`, apply prints the plain phase lines instead (connecting and opening the folder, the number of new messages since the plan, `Live metadata: x/N` about every 10%, per-thread search counts about every 10% on the slow path, `Labelling: x/N` about every 10%). All of it goes through the same sanitized output as the rest of the CLI.

## Launcher caveats (`scripts\ottozampe-agent.cmd`)

- Missing `dist\OttoZampe.dll` exits with code `3` (distinct from agent-blocked exit code `2`). Rebuild `dist` with `dotnet publish src/OttoZampe -c Release -o dist` after code changes.
- Windows `cmd.exe` expands `%name%` inside arguments before passing them to OttoZampe. In `--query`, avoid `%` (use `instr(col, 'x') > 0` instead of `LIKE '%x%'`).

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
- **Gmail extension searches (`X-GM-THRID` / `X-GM-MSGID`)**: live performance, rate limits, and response ordering of `SearchQuery.GMailThreadId` during `--apply --thorough-threads` (and old plans) and `SearchQuery.GMailMessageId` fallback during `--undo`.
- **Fast thread check**: the `UID <snapshot+1>:*` search and the assumption that Gmail assigns new arrivals in All Mail UIDs above every existing UID and does not re-thread old messages.
