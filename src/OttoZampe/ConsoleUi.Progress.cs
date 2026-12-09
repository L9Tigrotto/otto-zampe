using System.Globalization;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace OttoZampe;

public sealed partial class ConsoleUi
{
    public static ProgressLayout ComputeProgressLayout(
        IReadOnlyList<string> rawLabels,
        int terminalWidth,
        int defaultBarWidth = DefaultProgressBarWidth,
        int minBarWidth = MinProgressBarWidth,
        int minLabelWidth = MinProgressLabelWidth)
    {
        var widestLabel = rawLabels.Count == 0
            ? Math.Max(1, minLabelWidth)
            : Math.Max(1, rawLabels.Max(l => TerminalText.SanitizeForTerminal(l).Length));

        var fixedOverhead = ProgressPercentageWidth
            + ProgressCounterWidth
            + ProgressElapsedWidth
            + ProgressStatusWidth
            + ProgressColumnGaps;

        var labelWidth = widestLabel;
        var barWidth = defaultBarWidth;
        var overflow = labelWidth + barWidth + fixedOverhead - terminalWidth;

        if (overflow > 0)
        {
            var barShrink = Math.Min(overflow, Math.Max(0, barWidth - minBarWidth));
            barWidth -= barShrink;
            overflow -= barShrink;
        }

        if (overflow > 0)
        {
            var floorLabel = Math.Min(widestLabel, Math.Max(1, minLabelWidth));
            var labelShrink = Math.Min(overflow, Math.Max(0, labelWidth - floorLabel));
            labelWidth -= labelShrink;
            overflow -= labelShrink;
        }

        if (overflow > 0)
        {
            var extraBarShrink = Math.Min(overflow, Math.Max(0, barWidth - 4));
            barWidth -= extraBarShrink;
        }

        return new ProgressLayout(
            LabelWidth: labelWidth,
            BarWidth: barWidth,
            PercentageWidth: ProgressPercentageWidth,
            CounterWidth: ProgressCounterWidth,
            ElapsedWidth: ProgressElapsedWidth,
            StatusWidth: ProgressStatusWidth);
    }

    public static string FormatProgressLabel(string rawLabel, int labelWidth)
    {
        var clean = TerminalText.SanitizeForTerminal(rawLabel);
        var fitted = TerminalText.Truncate(clean, labelWidth);
        return fitted.PadRight(labelWidth);
    }

    public static string NormalizeWorkingStatus(string? message)
    {
        var clean = TerminalText.SanitizeForTerminal(message);
        if (clean.Length == 0)
            return "working";

        if (clean.StartsWith("password", StringComparison.OrdinalIgnoreCase))
            return "authenticating";
        if (clean.StartsWith("connecting", StringComparison.OrdinalIgnoreCase))
            return "connecting";
        if (clean.StartsWith("opening", StringComparison.OrdinalIgnoreCase))
            return "opening";
        if (clean.StartsWith("searching", StringComparison.OrdinalIgnoreCase))
            return "searching";
        if (clean.Contains("UIDVALIDITY", StringComparison.OrdinalIgnoreCase))
            return "resetting";

        return TerminalText.Truncate(clean, ProgressStatusWidth);
    }

    public static (ProgressStatusKind Kind, string Text) NormalizeFinishedStatus(string? note, bool fetchedMessages)
    {
        var clean = TerminalText.SanitizeForTerminal(note);
        if (clean.Length == 0)
            return (ProgressStatusKind.Done, "done");

        if (string.Equals(clean, "empty, fully covered", StringComparison.OrdinalIgnoreCase))
            return (ProgressStatusKind.Skipped, "empty, covered");

        if (string.Equals(clean, "fully covered", StringComparison.OrdinalIgnoreCase))
            return (fetchedMessages ? ProgressStatusKind.Done : ProgressStatusKind.Skipped, "fully covered");

        if (string.Equals(clean, "no new messages", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "empty", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "no prior state", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "no messages", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "prune skipped", StringComparison.OrdinalIgnoreCase))
            return (ProgressStatusKind.Skipped, clean.ToLowerInvariant());

        return (fetchedMessages ? ProgressStatusKind.Done : ProgressStatusKind.Skipped, TerminalText.Truncate(clean, ProgressStatusWidth));
    }

    public static string FormatStatusCell(ProgressStatusKind kind, string? text = null, int width = ProgressStatusWidth)
    {
        var raw = TerminalText.SanitizeForTerminal(text);
        if (raw.Length == 0)
        {
            raw = kind switch
            {
                ProgressStatusKind.Waiting => "waiting",
                ProgressStatusKind.Working => "working",
                ProgressStatusKind.Done => "done",
                ProgressStatusKind.Skipped => "skipped",
                ProgressStatusKind.Failed => "failed",
                _ => ""
            };
        }

        return TerminalText.Truncate(raw, width).PadRight(width);
    }

    public static Color GetStatusColor(ProgressStatusKind kind) => kind switch
    {
        ProgressStatusKind.Done => Color.Green,
        ProgressStatusKind.Skipped => Color.Yellow,
        ProgressStatusKind.Failed => Color.Red,
        _ => Color.Grey
    };

    public static string FormatCounterCell(int done, int total, bool hasCount, bool failed, int width = ProgressCounterWidth)
    {
        var text = failed || !hasCount ? "-" : $"{done}/{total}";
        return text.PadLeft(width);
    }

    public static string FormatElapsedCell(TimeSpan? elapsed, int width = ProgressElapsedWidth)
    {
        if (elapsed is null)
            return "-".PadLeft(width);

        var ts = elapsed.Value < TimeSpan.Zero ? TimeSpan.Zero : elapsed.Value;
        var formatted = string.Create(
            CultureInfo.InvariantCulture,
            $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}");
        return formatted.PadLeft(width);
    }

    public async Task RunWithProgressAsync(
        IReadOnlyList<AccountConfig> accounts,
        Func<IScanReporter, Task> workAsync)
    {
        if (_plain)
        {
            var plainReporter = new PlainScanReporter(_plainOut);
            await workAsync(plainReporter);
            return;
        }

        var rowSpecs = new List<(string Account, string Folder, string RawLabel)>();
        foreach (var account in accounts)
        {
            var folders = account.Folders ?? ["INBOX"];
            foreach (var folder in folders)
                rowSpecs.Add((account.Name, folder, $"{TerminalText.SanitizeForTerminal(account.Name)}/{TerminalText.SanitizeForTerminal(folder)}"));
        }

        var terminalWidth = _out.Profile.Width > 0 ? _out.Profile.Width : 120;
        var layout = ComputeProgressLayout(rowSpecs.Select(r => r.RawLabel).ToList(), terminalWidth);

        await CreateFixedProgress(layout)
            .StartAsync(async ctx =>
            {
                var tasks = new Dictionary<(string Account, string Folder), ProgressTask>(FolderKeyComparer.Instance);
                var accountFolders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                foreach (var account in accounts)
                {
                    var folders = account.Folders ?? ["INBOX"];
                    accountFolders[account.Name] = folders.ToList();
                }

                foreach (var (accountName, folder, rawLabel) in rowSpecs)
                    tasks.TryAdd((accountName, folder), AddWaitingTask(ctx, rawLabel, layout));

                var reporter = new SpectreScanReporter(tasks, accountFolders);
                await workAsync(reporter);
            });
    }

    private Progress CreateFixedProgress(ProgressLayout layout) =>
        _out.Progress()
            .AutoClear(false)
            .HideCompleted(false)
            .Columns(
                new FixedDescriptionColumn(layout.LabelWidth),
                new ProgressBarColumn { Width = layout.BarWidth },
                new FixedPercentageColumn(layout.PercentageWidth),
                new FixedCountColumn(layout.CounterWidth),
                new FixedElapsedColumn(layout.ElapsedWidth),
                new FixedStatusColumn(layout.StatusWidth));

    private static ProgressTask AddWaitingTask(ProgressContext ctx, string rawLabel, ProgressLayout layout)
    {
        var task = ctx.AddTask(Markup.Escape(FormatProgressLabel(rawLabel, layout.LabelWidth)), autoStart: false, maxValue: 1);
        task.IsIndeterminate = true;
        task.Tag = new ProgressTaskState();
        return task;
    }

    private int _liveDisplays;

    // True while a cleanup step display is drawing; prompts must never be written while this is set.
    public bool IsLiveDisplayActive => Volatile.Read(ref _liveDisplays) > 0;

    // Null in plain mode: callers then keep the plain line output.
    public CleanupProgress? CreateCleanupProgress() => _plain ? null : new CleanupProgress(this);

    public sealed class CleanupProgress(ConsoleUi ui) : ICleanupProgress, IDisposable
    {
        private readonly Lock _sync = new();
        private Dictionary<string, ProgressTask>? _tasks;
        private TaskCompletionSource? _gate;
        private Task? _display;

        public void Header(CleanupHeader header) => ui.WriteCleanupHeader(header);

        public void Start(IReadOnlyList<string> steps)
        {
            Stop();
            var width = ui._out.Profile.Width > 0 ? ui._out.Profile.Width : 120;
            var layout = ComputeProgressLayout(steps, width);
            var ready = new TaskCompletionSource<Dictionary<string, ProgressTask>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Interlocked.Increment(ref ui._liveDisplays);
            // Task.Run: the display must not capture the caller's sync context, since Stop blocks on it.
            var display = Task.Run(() => ui.CreateFixedProgress(layout).StartAsync(async ctx =>
            {
                var tasks = new Dictionary<string, ProgressTask>(StringComparer.Ordinal);
                foreach (var step in steps)
                    tasks.TryAdd(step, AddWaitingTask(ctx, step, layout));
                ready.TrySetResult(tasks);
                await gate.Task;
            }));

            try
            {
                if (Task.WhenAny(ready.Task, display).GetAwaiter().GetResult() != ready.Task)
                {
                    display.GetAwaiter().GetResult();
                    throw new InvalidOperationException("Progress display ended before it started.");
                }
            }
            catch
            {
                Interlocked.Decrement(ref ui._liveDisplays);
                throw;
            }

            lock (_sync)
            {
                _tasks = ready.Task.Result;
                _gate = gate;
                _display = display;
            }
        }

        public void Status(string step, string status) => Update(step, task =>
        {
            var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
            task.Tag = prev with { StatusKind = ProgressStatusKind.Working, StatusText = NormalizeWorkingStatus(status) };
        });

        public void Count(string step, int done, int total, string status) => Update(step, task =>
        {
            task.Tag = new ProgressTaskState(done, total, HasCount: true, Failed: false, ProgressStatusKind.Working, NormalizeWorkingStatus(status));
            if (total > 0)
            {
                task.IsIndeterminate = false;
                task.MaxValue = total;
                task.Value = Math.Min(done, total);
            }
        });

        public void Done(string step, string? status = null, bool skipped = false) => Update(step, task =>
        {
            var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
            var text = TerminalText.SanitizeForTerminal(status);
            task.Tag = prev with
            {
                StatusKind = skipped ? ProgressStatusKind.Skipped : ProgressStatusKind.Done,
                StatusText = text.Length == 0 ? "done" : TerminalText.Truncate(text, ProgressStatusWidth)
            };
            Complete(task);
        });

        private static void Complete(ProgressTask task)
        {
            task.IsIndeterminate = false;
            task.MaxValue = Math.Max(1, task.MaxValue);
            task.Value = task.MaxValue;
            task.StopTask();
        }

        private void Update(string step, Action<ProgressTask> apply)
        {
            lock (_sync)
            {
                if (_tasks is null || !_tasks.TryGetValue(step, out var task) || task.StopTime is not null)
                    return;
                if (!task.IsStarted)
                    task.StartTask();
                apply(task);
            }
        }

        public void Stop()
        {
            Task display;
            TaskCompletionSource gate;
            lock (_sync)
            {
                if (_display is null || _gate is null || _tasks is null)
                    return;

                // Rows still open here were interrupted (error or Ctrl+C): close them so nothing stays half-drawn.
                foreach (var task in _tasks.Values.Where(t => t.StopTime is null))
                {
                    var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
                    task.Tag = task.IsStarted
                        ? prev with { Failed = true, StatusKind = ProgressStatusKind.Failed, StatusText = "stopped" }
                        : prev with { StatusKind = ProgressStatusKind.Skipped, StatusText = "not run" };
                    task.IsIndeterminate = false;
                    task.StopTask();
                }

                display = _display;
                gate = _gate;
                _display = null;
                _gate = null;
                _tasks = null;
            }

            gate.TrySetResult();
            try
            {
                display.GetAwaiter().GetResult();
            }
            finally
            {
                Interlocked.Decrement(ref ui._liveDisplays);
            }
        }

        public void Dispose()
        {
            try
            {
                Stop();
            }
            catch (Exception)
            {
                // Dispose runs while an apply/undo error unwinds; a render failure must not hide that error.
            }
        }
    }

    // Immutable snapshot swapped atomically on ProgressTask.Tag so the render thread never sees torn state.
    private sealed record ProgressTaskState(
        int Done = 0,
        int Total = 0,
        bool HasCount = false,
        bool Failed = false,
        ProgressStatusKind StatusKind = ProgressStatusKind.Waiting,
        string StatusText = "waiting");

    private sealed class FolderKeyComparer : IEqualityComparer<(string Account, string Folder)>
    {
        public static readonly FolderKeyComparer Instance = new();

        public bool Equals((string Account, string Folder) x, (string Account, string Folder) y) =>
            string.Equals(x.Account, y.Account, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Folder, y.Folder, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Account, string Folder) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Account),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Folder));
    }

    private sealed class FixedDescriptionColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime) =>
            new Markup(task.Description) { Overflow = Overflow.Crop };
    }

    private sealed class FixedPercentageColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime)
        {
            var pct = task.IsIndeterminate ? 0 : (int)Math.Clamp(Math.Round(task.Percentage), 0, 100);
            var text = $"{pct}%".PadLeft(width);
            var style = pct == 100 && task.Tag is ProgressTaskState { Failed: false }
                ? new Style(Color.Green)
                : new Style(Color.Grey);
            return new Text(text, style);
        }
    }

    private sealed class FixedCountColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime)
        {
            if (task.Tag is ProgressTaskState state)
            {
                var text = FormatCounterCell(state.Done, state.Total, state.HasCount, state.Failed, width);
                var style = state.Failed ? new Style(Color.Red) : new Style(Color.Grey);
                return new Text(text, style);
            }

            return new Text("-".PadLeft(width), new Style(Color.Grey));
        }
    }

    private sealed class FixedElapsedColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime)
        {
            var text = FormatElapsedCell(task.ElapsedTime, width);
            return new Text(text, new Style(Color.Grey));
        }
    }

    private sealed class FixedStatusColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime)
        {
            var state = task.Tag as ProgressTaskState ?? new ProgressTaskState();
            var text = FormatStatusCell(state.StatusKind, state.StatusText, width);
            return new Text(text, new Style(GetStatusColor(state.StatusKind)));
        }
    }

    private sealed class SpectreScanReporter(
        Dictionary<(string Account, string Folder), ProgressTask> tasks,
        Dictionary<string, List<string>> accountFolders) : IScanReporter
    {
        private readonly Lock _sync = new();

        public void ReportStatus(string account, string? folder, string message)
        {
            lock (_sync)
            {
                var targetFolder = folder;
                if (targetFolder is null && accountFolders.TryGetValue(account, out var folders))
                    targetFolder = folders.FirstOrDefault(f => tasks.TryGetValue((account, f), out var t) && !t.IsFinished);

                if (targetFolder is null || !tasks.TryGetValue((account, targetFolder), out var task))
                    return;

                if (!task.IsStarted)
                    task.StartTask();

                var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
                task.Tag = prev with
                {
                    StatusKind = ProgressStatusKind.Working,
                    StatusText = NormalizeWorkingStatus(message)
                };
            }
        }

        public void ReportProgress(string account, string folder, int done, int total)
        {
            lock (_sync)
            {
                if (!tasks.TryGetValue((account, folder), out var task))
                    return;

                if (!task.IsStarted)
                    task.StartTask();

                task.Tag = new ProgressTaskState(
                    Done: done,
                    Total: total,
                    HasCount: true,
                    Failed: false,
                    StatusKind: ProgressStatusKind.Working,
                    StatusText: "fetching");

                if (total > 0)
                {
                    task.IsIndeterminate = false;
                    task.MaxValue = total;
                    task.Value = Math.Min(done, total);
                }
            }
        }

        public void ReportFolderFinished(string account, string folder, string? note = null)
        {
            lock (_sync)
            {
                if (!tasks.TryGetValue((account, folder), out var task))
                    return;

                if (!task.IsStarted)
                    task.StartTask();

                var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
                var fetchedMessages = prev.HasCount && prev.Total > 0;
                var (statusKind, statusText) = NormalizeFinishedStatus(note, fetchedMessages);

                if (fetchedMessages)
                {
                    task.Tag = new ProgressTaskState(
                        Done: prev.Total,
                        Total: prev.Total,
                        HasCount: true,
                        Failed: false,
                        StatusKind: statusKind,
                        StatusText: statusText);
                    task.IsIndeterminate = false;
                    task.MaxValue = prev.Total;
                    task.Value = prev.Total;
                }
                else
                {
                    task.Tag = new ProgressTaskState(
                        Done: 0,
                        Total: 0,
                        HasCount: true,
                        Failed: false,
                        StatusKind: statusKind,
                        StatusText: statusText);
                    task.IsIndeterminate = false;
                    task.MaxValue = 1;
                    task.Value = 1;
                }

                task.StopTask();
            }
        }

        public void ReportFolderFailed(string account, string folder, Exception exception)
        {
            lock (_sync)
            {
                if (!tasks.TryGetValue((account, folder), out var task))
                    return;

                var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
                task.Tag = prev with
                {
                    Failed = true,
                    StatusKind = ProgressStatusKind.Failed,
                    StatusText = "failed"
                };

                task.IsIndeterminate = false;
                task.StopTask();
            }
        }
    }
}
