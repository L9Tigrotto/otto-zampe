using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OttoZampe;

public sealed partial class StateStore
{
    private const string SenderExistsSql = "SELECT 1 FROM messages WHERE sender_address = $sender_address LIMIT 1;";

    private const string UpsertVerdictSql = """
        INSERT INTO verdicts (sender_address, verdict, note, decided_at, source, approved_by, approved_at)
        VALUES ($sender_address, $verdict, $note, $decided_at, $source, $approved_by, $approved_at)
        ON CONFLICT(sender_address) DO UPDATE SET
            verdict = excluded.verdict,
            note = excluded.note,
            decided_at = excluded.decided_at,
            source = excluded.source,
            approved_by = excluded.approved_by,
            approved_at = excluded.approved_at;
        """;

    private static bool IsProtectedHumanVerdict(string? source, string? approvedBy) =>
        string.Equals(source, "cli", StringComparison.OrdinalIgnoreCase)
        || string.Equals(approvedBy, "human", StringComparison.OrdinalIgnoreCase);

    private static string? CleanVerdictNote(string? rawNote)
    {
        var sanitized = TerminalText.SanitizeForTerminal(rawNote);
        return sanitized.Length == 0
            ? null
            : TerminalText.Truncate(sanitized, MaxVerdictNoteLength);
    }

    private static (string NormalizedAddress, string NormalizedVerdict) NormalizeAndValidateVerdictArgs(
        string senderAddress,
        string verdict)
    {
        var normalizedAddress = NormalizeSenderAddress(senderAddress);
        if (normalizedAddress.Length == 0)
            throw new ArgumentException("Sender address cannot be empty.", nameof(senderAddress));

        var normalizedVerdict = verdict?.Trim().ToLowerInvariant() ?? "";
        if (!IsValidVerdict(normalizedVerdict))
            throw new ArgumentException($"Invalid verdict '{verdict}'. Use keep, junk, unsure, or mixed.", nameof(verdict));

        return (normalizedAddress, normalizedVerdict);
    }

    private void EnsureSenderExists(string normalizedAddress, bool allowForceHint, SqliteTransaction? transaction)
    {
        using var existsCmd = _connection.CreateCommand();
        existsCmd.Transaction = transaction;
        existsCmd.CommandText = SenderExistsSql;
        existsCmd.Parameters.AddWithValue("$sender_address", normalizedAddress);
        if (existsCmd.ExecuteScalar() is null)
        {
            var message = allowForceHint
                ? $"Sender '{normalizedAddress}' not found in messages. Pass --force to set a verdict anyway."
                : $"Sender '{normalizedAddress}' not found in messages.";
            throw new InvalidOperationException(message);
        }
    }

    public VerdictImportResult ImportVerdicts(
        IReadOnlyList<VerdictCsvRow> rows,
        bool approve = false,
        bool overwriteHuman = false,
        bool force = false,
        bool dryRun = false,
        DateTimeOffset? decidedAt = null,
        IReadOnlyCollection<string>? confirmedJunkSenders = null)
    {
        var decidedAtUtc = Iso.Utc(decidedAt ?? DateTimeOffset.UtcNow);
        var source = approve ? "cli" : "agent";
        var approvedBy = approve ? "human" : null;
        var approvedAt = approve ? decidedAtUtc : null;

        int importedCount = 0;
        int keepCount = 0;
        int junkCount = 0;
        int mixedCount = 0;
        int unsureCount = 0;
        int skippedHumanApproved = 0;
        int duplicateCount = 0;
        var rejected = new List<VerdictImportRejection>();
        var approvedJunkSenders = new List<string>();
        var approvedJunkSet = new HashSet<string>(StringComparer.Ordinal);

        InTransaction(tx =>
        {
            var humanApprovedSenders = overwriteHuman
                ? new HashSet<string>(StringComparer.Ordinal)
                : LoadProtectedSenders(tx);

            var effectiveRows = ValidateRows(rows, force, tx, rejected, out duplicateCount);

            using var upsertCmd = _connection.CreateCommand();
            upsertCmd.Transaction = tx;
            upsertCmd.CommandText = UpsertVerdictSql;
            var pSender = upsertCmd.Parameters.Add("$sender_address", SqliteType.Text);
            var pVerdict = upsertCmd.Parameters.Add("$verdict", SqliteType.Text);
            var pNote = upsertCmd.Parameters.Add("$note", SqliteType.Text);
            var pDecidedAt = upsertCmd.Parameters.Add("$decided_at", SqliteType.Text);
            var pSource = upsertCmd.Parameters.Add("$source", SqliteType.Text);
            var pApprovedBy = upsertCmd.Parameters.Add("$approved_by", SqliteType.Text);
            var pApprovedAt = upsertCmd.Parameters.Add("$approved_at", SqliteType.Text);

            pDecidedAt.Value = decidedAtUtc;
            pSource.Value = source;
            pApprovedBy.Value = (object?)approvedBy ?? DBNull.Value;
            pApprovedAt.Value = (object?)approvedAt ?? DBNull.Value;

            foreach (var (normalizedAddress, normalizedVerdict, normalizedNote) in effectiveRows)
            {
                if (!overwriteHuman && humanApprovedSenders.Contains(normalizedAddress))
                {
                    skippedHumanApproved++;
                    continue;
                }

                if (!dryRun)
                {
                    pSender.Value = normalizedAddress;
                    pVerdict.Value = normalizedVerdict;
                    pNote.Value = (object?)normalizedNote ?? DBNull.Value;
                    upsertCmd.ExecuteNonQuery();
                }

                importedCount++;
                switch (normalizedVerdict)
                {
                    case "keep": keepCount++; break;
                    case "junk":
                        junkCount++;
                        if (approve && approvedJunkSet.Add(normalizedAddress))
                            approvedJunkSenders.Add(normalizedAddress);
                        break;
                    case "mixed": mixedCount++; break;
                    case "unsure": unsureCount++; break;
                }
            }

            // The human typed APPROVE <n> for a previewed set; refuse if the database changed so a different set would be approved.
            if (!dryRun && confirmedJunkSenders is not null && !approvedJunkSet.SetEquals(confirmedJunkSenders))
            {
                throw new InvalidOperationException(
                    "The junk senders to approve changed since the confirmation preview; no changes made. Run the import again.");
            }
        }, commit: !dryRun);

        return new VerdictImportResult(
            ImportedCount: importedCount,
            KeepCount: keepCount,
            JunkCount: junkCount,
            MixedCount: mixedCount,
            UnsureCount: unsureCount,
            SkippedHumanApprovedCount: skippedHumanApproved,
            Rejected: rejected,
            Approved: approve,
            DryRun: dryRun,
            OverwriteHuman: overwriteHuman,
            DuplicateCount: duplicateCount,
            ApprovedJunkSenders: approvedJunkSenders);
    }

    private HashSet<string> LoadProtectedSenders(SqliteTransaction tx)
    {
        var protectedSenders = new HashSet<string>(StringComparer.Ordinal);
        using var existingCmd = _connection.CreateCommand();
        existingCmd.Transaction = tx;
        existingCmd.CommandText = "SELECT sender_address, source, approved_by FROM verdicts;";
        using var reader = existingCmd.ExecuteReader();
        while (reader.Read())
        {
            var existingSource = reader.IsDBNull(1) ? null : reader.GetString(1);
            var existingApprovedBy = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (IsProtectedHumanVerdict(existingSource, existingApprovedBy))
                protectedSenders.Add(NormalizeSenderAddress(reader.GetString(0)));
        }

        return protectedSenders;
    }

    private List<(string Address, string Verdict, string? Note)> ValidateRows(
        IReadOnlyList<VerdictCsvRow> rows,
        bool force,
        SqliteTransaction tx,
        List<VerdictImportRejection> rejected,
        out int duplicateCount)
    {
        using var existsCmd = _connection.CreateCommand();
        existsCmd.Transaction = tx;
        existsCmd.CommandText = SenderExistsSql;
        var pExistsSender = existsCmd.Parameters.Add("$sender_address", SqliteType.Text);

        // Validate rows first and deduplicate duplicate senders in one file (keep the last valid row).
        var effectiveRows = new List<(string Address, string Verdict, string? Note)>();
        var senderIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        duplicateCount = 0;

        foreach (var row in rows)
        {
            if (row.ParseError is not null)
            {
                rejected.Add(new VerdictImportRejection(row.LineNumber, row.ParseError));
                continue;
            }

            var normalizedAddress = NormalizeSenderAddress(row.RawSender);
            if (normalizedAddress.Length == 0)
            {
                rejected.Add(new VerdictImportRejection(row.LineNumber, "empty sender_address"));
                continue;
            }

            var normalizedVerdict = row.RawVerdict.Trim().ToLowerInvariant();
            if (!IsValidVerdict(normalizedVerdict))
            {
                var cleanRaw = TerminalText.SanitizeForTerminal(row.RawVerdict);
                rejected.Add(new VerdictImportRejection(
                    row.LineNumber,
                    $"invalid verdict '{cleanRaw}' (use keep, junk, mixed, or unsure)"));
                continue;
            }

            if (!force)
            {
                pExistsSender.Value = normalizedAddress;
                if (existsCmd.ExecuteScalar() is null)
                {
                    rejected.Add(new VerdictImportRejection(
                        row.LineNumber,
                        $"sender '{normalizedAddress}' not found in messages (pass --force to import anyway)"));
                    continue;
                }
            }

            var normalizedNote = CleanVerdictNote(row.RawNote);

            if (senderIndex.TryGetValue(normalizedAddress, out var prevIdx))
            {
                effectiveRows[prevIdx] = (normalizedAddress, normalizedVerdict, normalizedNote);
                duplicateCount++;
            }
            else
            {
                senderIndex[normalizedAddress] = effectiveRows.Count;
                effectiveRows.Add((normalizedAddress, normalizedVerdict, normalizedNote));
            }
        }

        return effectiveRows;
    }

    public (string NormalizedAddress, string NormalizedVerdict) ValidateSetVerdict(
        string senderAddress,
        string verdict,
        bool force = false,
        bool allowForceHint = true)
    {
        var (normalizedAddress, normalizedVerdict) = NormalizeAndValidateVerdictArgs(senderAddress, verdict);

        if (!force)
        {
            lock (_sync)
                EnsureSenderExists(normalizedAddress, allowForceHint, transaction: null);
        }

        return (normalizedAddress, normalizedVerdict);
    }

    public VerdictRecord SetVerdict(
        string senderAddress,
        string verdict,
        string? note = null,
        string source = "cli",
        DateTimeOffset? decidedAt = null,
        bool force = false,
        bool allowForceHint = true)
    {
        var (normalizedAddress, normalizedVerdict) = NormalizeAndValidateVerdictArgs(senderAddress, verdict);
        var normalizedNote = CleanVerdictNote(note);

        var rawSource = string.IsNullOrWhiteSpace(source) ? "cli" : source.Trim().ToLowerInvariant();
        var isAgent = string.Equals(rawSource, "agent", StringComparison.OrdinalIgnoreCase);
        var normalizedSource = isAgent ? "agent" : rawSource;
        var decidedAtUtc = Iso.Utc(decidedAt ?? DateTimeOffset.UtcNow);
        var approvedBy = isAgent ? null : "human";
        var approvedAt = isAgent ? null : decidedAtUtc;

        InTransaction(tx =>
        {
            if (!force)
                EnsureSenderExists(normalizedAddress, allowForceHint, tx);

            if (isAgent)
            {
                using var existingCmd = _connection.CreateCommand();
                existingCmd.Transaction = tx;
                existingCmd.CommandText = "SELECT source, approved_by FROM verdicts WHERE sender_address = $sender_address;";
                existingCmd.Parameters.AddWithValue("$sender_address", normalizedAddress);
                using var reader = existingCmd.ExecuteReader();
                if (reader.Read())
                {
                    var existingSource = reader.IsDBNull(0) ? null : reader.GetString(0);
                    var existingApprovedBy = reader.IsDBNull(1) ? null : reader.GetString(1);
                    if (IsProtectedHumanVerdict(existingSource, existingApprovedBy))
                    {
                        throw new InvalidOperationException(
                            $"Cannot overwrite human-approved verdict for '{normalizedAddress}' in agent mode.");
                    }
                }
            }

            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = UpsertVerdictSql;
            cmd.Parameters.AddWithValue("$sender_address", normalizedAddress);
            cmd.Parameters.AddWithValue("$verdict", normalizedVerdict);
            cmd.Parameters.AddWithValue("$note", (object?)normalizedNote ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$decided_at", decidedAtUtc);
            cmd.Parameters.AddWithValue("$source", normalizedSource);
            cmd.Parameters.AddWithValue("$approved_by", (object?)approvedBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$approved_at", (object?)approvedAt ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        });

        return new VerdictRecord(normalizedAddress, normalizedVerdict, normalizedNote, decidedAtUtc, normalizedSource, approvedBy, approvedAt);
    }
}
