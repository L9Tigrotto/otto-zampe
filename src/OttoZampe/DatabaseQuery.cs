using System.Text.Json.Serialization;

namespace OttoZampe;

public sealed record SummaryOptions(
    string? AccountFilter = null,
    int Top = CliOptions.DefaultEvidenceTop,
    int MinCount = CliOptions.DefaultSummaryMinCount,
    bool UnsubOnly = false,
    string Sort = "count",
    bool IncludeConversations = false,
    string? VerdictFilter = null);

public sealed record SenderAggregateRow(
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("has_list_unsubscribe")] bool HasListUnsubscribe,
    [property: JsonPropertyName("accounts")] IReadOnlyList<string> Accounts,
    [property: JsonPropertyName("first_date")] string? FirstDate,
    [property: JsonPropertyName("last_date")] string? LastDate,
    [property: JsonPropertyName("labels")] IReadOnlyList<string> TopLabels,
    [property: JsonPropertyName("verdict")] string? Verdict,
    [property: JsonPropertyName("note")] string? Note,
    [property: JsonPropertyName("sample_subjects")] IReadOnlyList<string> SampleSubjects,
    [property: JsonPropertyName("verdict_source")] string? VerdictSource = null,
    [property: JsonPropertyName("approved_by")] string? ApprovedBy = null);

public sealed record AccountTotalRow(
    string Account,
    int TotalMessages,
    int IncludedMessages,
    int SkippedConversations);

public sealed record LabelCountRow(string Label, int Messages);

public sealed record SummaryResult(
    IReadOnlyList<SenderAggregateRow> Senders,
    int TotalMatchingSenders,
    int TotalIncludedMessages,
    int SkippedConversations,
    IReadOnlyList<AccountTotalRow> AccountTotals,
    IReadOnlyList<LabelCountRow> LabelsSeen);

public sealed record QueryResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<object?[]> Rows,
    bool Truncated,
    int RowCap,
    bool TruncatedByOutputLimit = false);

public sealed record EvidenceOptions(
    string? AccountFilter = null,
    int Top = CliOptions.DefaultEvidenceTop,
    int Offset = 0,
    int MinCount = CliOptions.DefaultEvidenceMinCount,
    bool Unverdicted = false,
    string? VerdictFilter = null);

public sealed record SenderEvidenceRow(
    [property: JsonPropertyName("sender_address")] string SenderAddress,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("account_count")] int AccountCount,
    [property: JsonPropertyName("first_date")] string? FirstDate,
    [property: JsonPropertyName("last_date")] string? LastDate,
    [property: JsonPropertyName("distinct_subject_count")] int DistinctSubjectCount,
    [property: JsonPropertyName("unsubscribe_percent")] int UnsubscribePercent,
    [property: JsonPropertyName("conversation_count")] int ConversationCount,
    [property: JsonPropertyName("important_label_percent")] int ImportantLabelPercent,
    [property: JsonPropertyName("transactional_count")] int TransactionalCount,
    [property: JsonPropertyName("promotional_count")] int PromotionalCount,
    [property: JsonPropertyName("sample_transactional_subjects")] IReadOnlyList<string> SampleTransactionalSubjects,
    [property: JsonPropertyName("sample_other_subjects")] IReadOnlyList<string> SampleOtherSubjects,
    [property: JsonPropertyName("verdict")] string? Verdict,
    [property: JsonPropertyName("verdict_source")] string? VerdictSource = null,
    [property: JsonPropertyName("approved_by")] string? ApprovedBy = null);

public sealed record EvidenceResult(
    IReadOnlyList<SenderEvidenceRow> Senders,
    int TotalMatchingSenders,
    int Offset,
    int Top,
    int MinCount);

public static partial class DatabaseQuery
{
    public const int DefaultQueryTimeoutSeconds = 10;
    public const int MaxCellLength = 200;
    public const int MaxLabelLength = 60;
    public const int SummarySubjectMaxLength = 60;
    public const int SummaryMaxSampleSubjects = 2;
    public const int SummaryMaxTopLabels = 5;
    public const int SummaryMaxLabelsSeen = 20;
    public const int EvidenceSubjectMaxLength = 80;
    public const int EvidenceMaxTransactionalSamples = 3;
    public const int EvidenceMaxOtherSamples = 2;
    public const int MaxSqlValueLength = 65_536;
    public const long SoftHeapLimitBytes = 64L * 1024 * 1024;
    public const int MaxQueryColumns = 64;
    public const int MaxQueryOutputChars = 200_000;
}
