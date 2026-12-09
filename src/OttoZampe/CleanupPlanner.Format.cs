using System.Text;
using System.Text.Json;

namespace OttoZampe;

public static partial class CleanupPlanner
{
    public static string DescribeNotPersistedReason(CleanupPlanResult plan)
    {
        if (plan.AllAccountsRefused)
            return "all accounts refused";
        if (plan.Accounts.Count == 0)
            return "no matching accounts";
        return "0 eligible messages";
    }

    public static string FormatPlanCompact(CleanupPlanResult plan)
    {
        var sb = new StringBuilder();
        sb.AppendLine(TerminalText.UntrustedCompactHeader);
        sb.AppendLine(plan.PlanId is not null
            ? $"plan_id: {plan.PlanId} | created_at: {plan.CreatedAt} | expires_at: {plan.ExpiresAt}"
            : $"plan_id: (none - {DescribeNotPersistedReason(plan)}) | created_at: {plan.CreatedAt}");

        if (plan.Accounts.Count == 0)
        {
            sb.AppendLine("No matching accounts in database.");
            return sb.ToString();
        }

        foreach (var acc in plan.Accounts)
        {
            sb.AppendLine();
            sb.AppendLine($"Account: {TerminalText.SanitizeCompactCell(acc.Account)}");
            if (acc.Refused)
            {
                var refusalCode = acc.RefusalCode ?? CleanupReasons.NoAllFolder;
                sb.AppendLine($"REFUSED ({refusalCode}): {TerminalText.SanitizeCompactCell(acc.RefusalReason)}");
            }
            else
            {
                sb.AppendLine($"Folder: {TerminalText.SanitizeCompactCell(acc.AllFolder)}");
                sb.AppendLine("sender | eligible | total | sample_subjects");
                if (acc.EligibleSenders.Count == 0)
                {
                    sb.AppendLine("(no eligible senders)");
                }
                else
                {
                    foreach (var s in acc.EligibleSenders)
                    {
                        var sender = TerminalText.SanitizeCompactCell(s.Sender, TerminalText.MaxSenderFieldLength);
                        if (s.HumanOverride)
                            sender += " (human)";
                        var samples = s.SampleSubjects.Count > 0
                            ? string.Join(" ; ", s.SampleSubjects.Select(subj => TerminalText.SanitizeCompactCell(subj, PlanSubjectMaxLength)))
                            : "-";
                        sb.AppendLine($"{sender} | {s.EligibleMessages} | {s.TotalMessages} | {samples}");
                    }
                }

                sb.AppendLine($"Totals ({TerminalText.SanitizeCompactCell(acc.Account)}): {acc.TotalEligibleMessages} eligible message(s) across {acc.TotalEligibleSenders} eligible sender(s) ({acc.HumanOverrideSenders} via human override)");
            }

            if (acc.SkippedSenders.Count > 0)
            {
                sb.AppendLine("Skipped senders:");
                foreach (var sk in acc.SkippedSenders)
                {
                    var sender = TerminalText.SanitizeCompactCell(sk.Sender, TerminalText.MaxSenderFieldLength);
                    var reasons = string.Join(",", sk.Reasons);
                    sb.AppendLine($"  {sender} | {sk.TotalMessages} | {reasons}");
                }
            }

            if (acc.ExcludedMessagesByReason.Count > 0)
            {
                var excludedParts = string.Join(", ", acc.ExcludedMessagesByReason.Select(kv => $"{kv.Key}={kv.Value}"));
                sb.AppendLine($"Excluded messages: {excludedParts}");
            }
        }

        sb.AppendLine();
        sb.AppendLine($"Overall totals: {plan.TotalEligibleMessages} eligible message(s) across {plan.TotalEligibleSenders} eligible sender(s) ({plan.TotalHumanOverrideSenders} via human override)");
        return sb.ToString();
    }

    public static string FormatPlanJson(CleanupPlanResult plan)
    {
        var envelope = new
        {
            untrusted_email_data = true,
            note = TerminalText.UntrustedJsonNote,
            plan_id = plan.PlanId,
            created_at = plan.CreatedAt,
            expires_at = plan.ExpiresAt,
            persisted = plan.Persisted,
            all_accounts_refused = plan.AllAccountsRefused,
            policy = plan.Policy,
            total_eligible_senders = plan.TotalEligibleSenders,
            total_human_override_senders = plan.TotalHumanOverrideSenders,
            total_eligible_messages = plan.TotalEligibleMessages,
            accounts = plan.Accounts
        };
        return JsonSerializer.Serialize(envelope, JsonOptions);
    }
}
