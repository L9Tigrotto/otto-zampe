namespace OttoZampe;

public static partial class DatabaseQuery
{
    public static string RenderSchema() =>
        """
        OttoZampe SQLite schema (state.db)

        VIEW messages_unique (USE THIS FOR COUNTING AND DEDUPLICATED QUERIES)
          One row per (account COLLATE NOCASE, COALESCE(message_key, folder || ':' || uid)), picking the
          earliest folder deterministically so cross-folder copies are never double-counted.
          Exposes the same columns as TABLE messages.

        TABLE messages (PRIMARY KEY: account, folder, uidvalidity, uid)
          Stores every folder copy; use VIEW messages_unique for counting.
          account              TEXT NOT NULL     Account name from accounts.json
          folder               TEXT NOT NULL     Resolved real IMAP folder name
          uidvalidity          INTEGER NOT NULL  IMAP folder UIDVALIDITY
          uid                  INTEGER NOT NULL  IMAP message UID within the folder
          message_key          TEXT              X-GM-MSGID (Gmail) or mid:<sender>:<lowercased-message-id>, nullable
          sender_address       TEXT NOT NULL     Normalized sender email address (lowercased, sanitized, max 254 chars, indexed)
          sender_display       TEXT              Sender display name, nullable
          subject              TEXT NOT NULL     Message subject
          date                 TEXT              ISO-8601 UTC timestamp (yyyy-MM-ddTHH:mm:ssZ), nullable
          has_list_unsubscribe INTEGER NOT NULL  1 if List-Unsubscribe header present, else 0
          list_id              TEXT              List-Id header value, nullable
          has_in_reply_to      INTEGER NOT NULL  1 if In-Reply-To or References header present, else 0
          gm_thread_id         TEXT              X-GM-THRID (Gmail) as decimal string, nullable
          is_conversation      INTEGER NOT NULL  1 if non-list reply, trusted own-sent, or Gmail thread, else 0
          labels               TEXT              JSON array of decoded Gmail labels, or NULL for non-Gmail
          INDEXES: idx_messages_sender_address (sender_address), idx_messages_account_thread (account, gm_thread_id)

        TABLE verdicts (PRIMARY KEY: sender_address)
          sender_address       TEXT PRIMARY KEY  Normalized sender email address (lowercased, sanitized, max 254 chars)
          verdict              TEXT NOT NULL     One of: keep, junk, unsure, mixed
          note                 TEXT              Optional sanitized rationale (max 200 chars), nullable
          decided_at           TEXT NOT NULL     ISO-8601 UTC timestamp when recorded
          source               TEXT NOT NULL     Origin of verdict: 'cli' (human decision) or 'agent' (imported assistant proposal)
          approved_by          TEXT              'human' when set via --set-verdict or --import-verdicts --approve, else NULL
          approved_at          TEXT              ISO-8601 UTC timestamp when human-approved, else NULL

        TABLE folder_state (PRIMARY KEY: account, folder)
          account              TEXT NOT NULL     Account name
          folder               TEXT NOT NULL     Resolved real IMAP folder name
          uid_validity         INTEGER NOT NULL  Last seen IMAP UIDVALIDITY
          first_uid            INTEGER NOT NULL  Oldest scanned UID in this folder
          last_uid             INTEGER NOT NULL  Newest scanned UID in this folder
          scanned_count        INTEGER NOT NULL  Approximate scanned message count
          special_use          TEXT              Resolved IMAP SPECIAL-USE role(s), nullable

        TABLE plans (PRIMARY KEY: plan_id)
          plan_id              TEXT PRIMARY KEY  Immutable cleanup plan identifier
          created_at           TEXT NOT NULL     ISO-8601 UTC timestamp when plan was created (expires after 7 days)
          params               TEXT NOT NULL     JSON of plan CLI parameters (account, min_age_days, top)
          policy               TEXT NOT NULL     JSON of effective cleanup policy snapshot
          account_totals       TEXT NOT NULL     JSON of per-account plan summary totals

        TABLE plan_messages (PRIMARY KEY: plan_id, account, folder, uidvalidity, uid)
          plan_id              TEXT NOT NULL     Foreign key to plans.plan_id
          account              TEXT NOT NULL     Account name
          folder               TEXT NOT NULL     Resolved Gmail all-mail IMAP folder name
          uidvalidity          INTEGER NOT NULL  IMAP folder UIDVALIDITY at plan time
          uid                  INTEGER NOT NULL  IMAP message UID within the folder
          message_key          TEXT NOT NULL     Gmail message key (gm:<X-GM-MSGID>)
          sender_address       TEXT NOT NULL     Normalized sender address
          subject_hash         TEXT NOT NULL     SHA-256 hex digest of stored subject
          gm_thread_id         TEXT              X-GM-THRID (Gmail) as decimal string
          snapshot_last_uid    INTEGER           folder_state.last_uid of the all-mail folder at plan time when coverage was
                                                 contiguous from UID 1 under the same UIDVALIDITY; apply searches only UIDs above
                                                 it for new thread members. NULL (older plans, incomplete backfill) = per-thread search
          INDEXES: idx_plan_messages_plan_account_sender (plan_id, account, sender_address)

        TABLE actions (PRIMARY KEY: run_id, account, folder, uidvalidity, uid)
          run_id               TEXT NOT NULL     Cleanup apply run identifier
          plan_id              TEXT NOT NULL     Source plan_id
          account              TEXT NOT NULL     Account name
          folder               TEXT NOT NULL     Resolved Gmail all-mail IMAP folder name
          uidvalidity          INTEGER NOT NULL  IMAP folder UIDVALIDITY verified live
          uid                  INTEGER NOT NULL  IMAP message UID
          message_key          TEXT NOT NULL     Verified live Gmail message key (gm:<X-GM-MSGID>)
          label                TEXT NOT NULL     Gmail label added (OttoZampe/junk-YYYYMMDD-HHmm)
          applied_at           TEXT NOT NULL     ISO-8601 UTC timestamp when labelled
          status               TEXT NOT NULL     One of: pending, applied, undone
          INDEXES: idx_actions_plan_account (plan_id, account, status), idx_actions_run_account (run_id, account, status)

        Per-sender evidence report (--evidence):
          Read-only report over messages_unique ranked by message count descending (stable tie-break by address).
          Computes message count, account count, date range, distinct normalized subjects, unsubscribe %, conversation count,
          \Important label %, transactional/promotional subject counts, sample subjects (up to 3 transactional, 2 other),
          and current verdict. Supports --account, --top (default 30, max 200), --offset (default 0), --min-count (default 3),
          --unverdicted, --verdict keep|junk|unsure|mixed|none, and --format compact|json|table (default compact).
          Example: dotnet run --project src/OttoZampe -- --evidence --unverdicted --top 30 --offset 0 --format compact

        Example queries (--query "..." --format compact):

        1. Top senders (excluding conversations, with current verdict):
           SELECT m.sender_address, COUNT(*) AS cnt, MAX(m.has_list_unsubscribe) AS unsub, COALESCE(v.verdict, '-') AS verdict
           FROM messages_unique m
           LEFT JOIN verdicts v ON v.sender_address = m.sender_address
           WHERE m.is_conversation = 0
           GROUP BY m.sender_address
           ORDER BY cnt DESC
           LIMIT 30

        2. Unsub-only senders not yet triaged:
           SELECT m.sender_address, COUNT(*) AS cnt, MIN(m.date) AS first_dt, MAX(m.date) AS last_dt
           FROM messages_unique m
           LEFT JOIN verdicts v ON v.sender_address = m.sender_address
           WHERE m.is_conversation = 0 AND m.has_list_unsubscribe = 1 AND v.verdict IS NULL
           GROUP BY m.sender_address
           ORDER BY cnt DESC
           LIMIT 50

        3. Per-label message counts (Gmail JSON labels):
           SELECT j.value AS label, COUNT(*) AS cnt
           FROM messages_unique m, json_each(m.labels) j
           WHERE m.labels IS NOT NULL
           GROUP BY j.value
           ORDER BY cnt DESC

        4. Recent messages from one sender:
           SELECT account, folder, date, subject, labels
           FROM messages_unique
           WHERE sender_address = 'newsletter@example.com'
           ORDER BY date DESC
           LIMIT 20

        5. Per-account volume summary:
           SELECT account, COUNT(*) AS total, SUM(CASE WHEN is_conversation = 0 THEN 1 ELSE 0 END) AS non_conv
           FROM messages_unique
           GROUP BY account
           ORDER BY total DESC
        """;
}
