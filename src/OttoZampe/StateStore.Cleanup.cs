using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OttoZampe;

public sealed partial class StateStore
{
    public bool PlanExists(string planId)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM plans WHERE plan_id = $plan_id LIMIT 1;";
            cmd.Parameters.AddWithValue("$plan_id", planId);
            return cmd.ExecuteScalar() is not null;
        }
    }

    public void SavePlan(StoredPlanRecord plan)
    {
        lock (_sync)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                using (var planCmd = _connection.CreateCommand())
                {
                    planCmd.Transaction = tx;
                    planCmd.CommandText = """
                        INSERT INTO plans (plan_id, created_at, params, policy, account_totals)
                        VALUES ($plan_id, $created_at, $params, $policy, $account_totals);
                        """;
                    planCmd.Parameters.AddWithValue("$plan_id", plan.PlanId);
                    planCmd.Parameters.AddWithValue("$created_at", plan.CreatedAt);
                    planCmd.Parameters.AddWithValue("$params", plan.ParamsJson);
                    planCmd.Parameters.AddWithValue("$policy", plan.PolicyJson);
                    planCmd.Parameters.AddWithValue("$account_totals", plan.AccountTotalsJson);
                    planCmd.ExecuteNonQuery();
                }

                if (plan.Messages.Count > 0)
                {
                    using var msgCmd = _connection.CreateCommand();
                    msgCmd.Transaction = tx;
                    msgCmd.CommandText = """
                        INSERT INTO plan_messages (
                            plan_id, account, folder, uidvalidity, uid,
                            message_key, sender_address, subject_hash, gm_thread_id, snapshot_last_uid
                        )
                        VALUES (
                            $plan_id, $account, $folder, $uidvalidity, $uid,
                            $message_key, $sender_address, $subject_hash, $gm_thread_id, $snapshot_last_uid
                        );
                        """;
                    var pPlanId = msgCmd.Parameters.Add("$plan_id", SqliteType.Text);
                    var pAccount = msgCmd.Parameters.Add("$account", SqliteType.Text);
                    var pFolder = msgCmd.Parameters.Add("$folder", SqliteType.Text);
                    var pUidVal = msgCmd.Parameters.Add("$uidvalidity", SqliteType.Integer);
                    var pUid = msgCmd.Parameters.Add("$uid", SqliteType.Integer);
                    var pMsgKey = msgCmd.Parameters.Add("$message_key", SqliteType.Text);
                    var pSender = msgCmd.Parameters.Add("$sender_address", SqliteType.Text);
                    var pSubjHash = msgCmd.Parameters.Add("$subject_hash", SqliteType.Text);
                    var pThread = msgCmd.Parameters.Add("$gm_thread_id", SqliteType.Text);
                    var pSnapshot = msgCmd.Parameters.Add("$snapshot_last_uid", SqliteType.Integer);

                    pPlanId.Value = plan.PlanId;
                    foreach (var m in plan.Messages)
                    {
                        pAccount.Value = m.Account;
                        pFolder.Value = m.Folder;
                        pUidVal.Value = (long)m.UidValidity;
                        pUid.Value = (long)m.Uid;
                        pMsgKey.Value = m.MessageKey;
                        pSender.Value = m.SenderAddress;
                        pSubjHash.Value = m.SubjectHash;
                        pThread.Value = (object?)m.GmThreadId ?? DBNull.Value;
                        pSnapshot.Value = m.SnapshotLastUid is uint snap ? (long)snap : DBNull.Value;
                        msgCmd.ExecuteNonQuery();
                    }
                }

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    public StoredPlanRecord? GetPlan(string planId)
    {
        lock (_sync)
        {
            string createdAt;
            string paramsJson;
            string policyJson;
            string accountTotalsJson;

            using (var planCmd = _connection.CreateCommand())
            {
                planCmd.CommandText = """
                    SELECT created_at, params, policy, account_totals
                    FROM plans
                    WHERE plan_id = $plan_id;
                    """;
                planCmd.Parameters.AddWithValue("$plan_id", planId);
                using var reader = planCmd.ExecuteReader();
                if (!reader.Read())
                    return null;

                createdAt = reader.GetString(0);
                paramsJson = reader.GetString(1);
                policyJson = reader.GetString(2);
                accountTotalsJson = reader.GetString(3);
            }

            var messages = new List<PlanMessageRecord>();
            using (var msgCmd = _connection.CreateCommand())
            {
                msgCmd.CommandText = """
                    SELECT account, folder, uidvalidity, uid, message_key, sender_address, subject_hash, gm_thread_id, snapshot_last_uid
                    FROM plan_messages
                    WHERE plan_id = $plan_id
                    ORDER BY account ASC, folder ASC, uidvalidity ASC, uid ASC;
                    """;
                msgCmd.Parameters.AddWithValue("$plan_id", planId);
                using var reader = msgCmd.ExecuteReader();
                while (reader.Read())
                {
                    messages.Add(new PlanMessageRecord(
                        PlanId: planId,
                        Account: reader.GetString(0),
                        Folder: reader.GetString(1),
                        UidValidity: (uint)reader.GetInt64(2),
                        Uid: (uint)reader.GetInt64(3),
                        MessageKey: reader.GetString(4),
                        SenderAddress: reader.GetString(5),
                        SubjectHash: reader.GetString(6),
                        GmThreadId: reader.IsDBNull(7) ? null : reader.GetString(7),
                        SnapshotLastUid: reader.IsDBNull(8) ? null : (uint)reader.GetInt64(8)));
                }
            }

            return new StoredPlanRecord(planId, createdAt, paramsJson, policyJson, accountTotalsJson, messages);
        }
    }

    public HashSet<string> GetAppliedMessageKeysForPlan(string planId, string account)
    {
        lock (_sync)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT message_key
                FROM actions
                WHERE plan_id = $plan_id
                  AND LOWER(account) = LOWER($account)
                  AND status IN ('pending', 'applied');
                """;
            cmd.Parameters.AddWithValue("$plan_id", planId);
            cmd.Parameters.AddWithValue("$account", account);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                result.Add(reader.GetString(0));
            return result;
        }
    }

    public void RecordAppliedActions(IReadOnlyList<CleanupActionRecord> actions)
    {
        if (actions.Count == 0)
            return;

        lock (_sync)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR REPLACE INTO actions (
                        run_id, plan_id, account, folder, uidvalidity, uid,
                        message_key, label, applied_at, status
                    )
                    VALUES (
                        $run_id, $plan_id, $account, $folder, $uidvalidity, $uid,
                        $message_key, $label, $applied_at, $status
                    );
                    """;
                var pRunId = cmd.Parameters.Add("$run_id", SqliteType.Text);
                var pPlanId = cmd.Parameters.Add("$plan_id", SqliteType.Text);
                var pAccount = cmd.Parameters.Add("$account", SqliteType.Text);
                var pFolder = cmd.Parameters.Add("$folder", SqliteType.Text);
                var pUidVal = cmd.Parameters.Add("$uidvalidity", SqliteType.Integer);
                var pUid = cmd.Parameters.Add("$uid", SqliteType.Integer);
                var pMsgKey = cmd.Parameters.Add("$message_key", SqliteType.Text);
                var pLabel = cmd.Parameters.Add("$label", SqliteType.Text);
                var pAppliedAt = cmd.Parameters.Add("$applied_at", SqliteType.Text);
                var pStatus = cmd.Parameters.Add("$status", SqliteType.Text);

                foreach (var action in actions)
                {
                    pRunId.Value = action.RunId;
                    pPlanId.Value = action.PlanId;
                    pAccount.Value = action.Account;
                    pFolder.Value = action.Folder;
                    pUidVal.Value = (long)action.UidValidity;
                    pUid.Value = (long)action.Uid;
                    pMsgKey.Value = action.MessageKey;
                    pLabel.Value = action.Label;
                    pAppliedAt.Value = action.AppliedAt;
                    pStatus.Value = action.Status;
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    public IReadOnlyList<CleanupActionRecord> GetRunActions(string runId, string? accountFilter = null)
    {
        lock (_sync)
        {
            var result = new List<CleanupActionRecord>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = accountFilter is null
                ? """
                  SELECT run_id, plan_id, account, folder, uidvalidity, uid, message_key, label, applied_at, status
                  FROM actions
                  WHERE run_id = $run_id
                  ORDER BY account ASC, folder ASC, uidvalidity ASC, uid ASC;
                  """
                : """
                  SELECT run_id, plan_id, account, folder, uidvalidity, uid, message_key, label, applied_at, status
                  FROM actions
                  WHERE run_id = $run_id AND LOWER(account) = LOWER($account)
                  ORDER BY account ASC, folder ASC, uidvalidity ASC, uid ASC;
                  """;
            cmd.Parameters.AddWithValue("$run_id", runId);
            if (accountFilter is not null)
                cmd.Parameters.AddWithValue("$account", accountFilter.Trim());

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new CleanupActionRecord(
                    RunId: reader.GetString(0),
                    PlanId: reader.GetString(1),
                    Account: reader.GetString(2),
                    Folder: reader.GetString(3),
                    UidValidity: (uint)reader.GetInt64(4),
                    Uid: (uint)reader.GetInt64(5),
                    MessageKey: reader.GetString(6),
                    Label: reader.GetString(7),
                    AppliedAt: reader.GetString(8),
                    Status: reader.GetString(9)));
            }

            return result;
        }
    }

    public void MarkActionsApplied(
        string runId,
        string account,
        string folder,
        uint uidValidity,
        IReadOnlyList<uint> uids)
    {
        if (uids.Count == 0)
            return;

        lock (_sync)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE actions
                    SET status = 'applied'
                    WHERE run_id = $run_id
                      AND LOWER(account) = LOWER($account)
                      AND folder = $folder
                      AND uidvalidity = $uidvalidity
                      AND uid = $uid
                      AND status = 'pending';
                    """;
                cmd.Parameters.AddWithValue("$run_id", runId);
                cmd.Parameters.AddWithValue("$account", account);
                cmd.Parameters.AddWithValue("$folder", folder);
                cmd.Parameters.AddWithValue("$uidvalidity", (long)uidValidity);
                var pUid = cmd.Parameters.Add("$uid", SqliteType.Integer);

                foreach (var uid in uids)
                {
                    pUid.Value = (long)uid;
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    public void MarkActionsUndone(
        string runId,
        string account,
        string folder,
        uint uidValidity,
        IReadOnlyList<uint> uids)
    {
        if (uids.Count == 0)
            return;

        lock (_sync)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE actions
                    SET status = 'undone'
                    WHERE run_id = $run_id
                      AND LOWER(account) = LOWER($account)
                      AND folder = $folder
                      AND uidvalidity = $uidvalidity
                      AND uid = $uid
                      AND status IN ('applied', 'pending');
                    """;
                cmd.Parameters.AddWithValue("$run_id", runId);
                cmd.Parameters.AddWithValue("$account", account);
                cmd.Parameters.AddWithValue("$folder", folder);
                cmd.Parameters.AddWithValue("$uidvalidity", (long)uidValidity);
                var pUid = cmd.Parameters.Add("$uid", SqliteType.Integer);

                foreach (var uid in uids)
                {
                    pUid.Value = (long)uid;
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }
}
