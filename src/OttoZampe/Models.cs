using MailKit;

namespace OttoZampe;

public sealed record FolderEntry(
    string FullName,
    FolderAttributes Attributes,
    int MessageCount);

public sealed record AccountFoldersResult(
    string Account,
    IReadOnlyList<FolderEntry> Folders);

public sealed record MultiAccountFoldersResult(
    List<AccountFoldersResult> Accounts,
    List<ScanError> Errors,
    bool HadError);

public sealed record ScannedMessage(
    string Account,
    string Folder,
    uint Uid,
    string FromAddress,
    string Subject,
    DateTimeOffset? Date,
    string? ListUnsubscribe,
    string? ListId,
    ulong? GmailMessageId = null,
    ulong? GmailThreadId = null,
    string? MessageId = null,
    string? InReplyTo = null,
    string? References = null,
    string? FromDisplay = null,
    uint UidValidity = 0,
    IReadOnlyList<string>? GmailLabels = null,
    bool IsConversation = false,
    bool IsJunkFolder = false);

public sealed record FolderProgress(
    string Account,
    string Folder,
    int ScannedApprox,
    int TotalMessages);

public sealed record PendingStateUpdate(
    string Account,
    string Folder,
    uint UidValidity,
    uint MinUid,
    uint MaxUid,
    int ScannedCount,
    bool IsReset = false,
    string? SpecialUse = null,
    IReadOnlyList<uint>? RemovedUids = null)
{
    // Prune-only: no new mail was fetched, so folder_state coverage must not change.
    public bool IsPruneOnly => !IsReset && MaxUid == 0 && RemovedUids is { Count: > 0 };
}

public sealed record FolderScanResult(
    List<ScannedMessage> Messages,
    FolderProgress Progress,
    PendingStateUpdate? PendingUpdate,
    Exception? Failure = null);

public sealed record ScanOptions(
    int Limit = CliOptions.DefaultScanLimit,
    bool Backfill = false,
    int BackfillSize = CliOptions.DefaultBackfillSize,
    bool IncludeConversations = false);

public sealed record AccountScanResult(
    List<ScannedMessage> KeptMessages,
    List<FolderProgress> FolderProgress,
    List<PendingStateUpdate> PendingStateUpdates,
    List<string> FailedFolders,
    int SkippedConversations = 0,
    List<ScannedMessage>? PersistedMessages = null);

public sealed record ScanError(
    string Scope,
    string Message,
    Exception? Exception = null);

public sealed record MultiAccountScanResult(
    List<ScannedMessage> Messages,
    List<FolderProgress> FolderProgress,
    List<PendingStateUpdate> PendingStateUpdates,
    List<ScanError> Errors,
    bool HadError,
    int SkippedConversations = 0,
    List<ScannedMessage>? PersistedMessages = null);

public interface IScanReporter
{
    void ReportStatus(string account, string? folder, string message);
    void ReportProgress(string account, string folder, int done, int total);
    void ReportFolderFinished(string account, string folder, string? note = null);
    void ReportFolderFailed(string account, string folder, Exception exception);
}
