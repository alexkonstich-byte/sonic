using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Sonic.Core.Abstractions;
using Sonic.Core.Models;
using Sonic.Services;

namespace Sonic.ViewModels;

/// <summary>
/// Single UI-thread mirror of the download queue shared by the shell, Home and Downloads pages.
/// </summary>
public sealed partial class DownloadsStore : ObservableObject
{
    private readonly IDownloadQueueService _queue;
    private readonly IShellLauncher _launcher;
    private readonly IDialogService _dialogs;
    private readonly IInAppNotificationService _notifications;
    private readonly Dictionary<Guid, DownloadItemViewModel> _byId = [];

    public DownloadsStore(
        IDownloadQueueService queue,
        IUiDispatcher dispatcher,
        IShellLauncher launcher,
        IDialogService dialogs,
        IInAppNotificationService notifications)
    {
        _queue = queue;
        _launcher = launcher;
        _dialogs = dialogs;
        _notifications = notifications;
        queue.Changed += (_, e) => dispatcher.Post(() => Apply(e));
        queue.HoldChanged += (_, _) => dispatcher.Post(() => HoldText = queue.HoldReason);
        HoldText = queue.HoldReason;
    }

    /// <summary>Why nothing is downloading right now (no internet, a game is running), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHeld))]
    private string? _holdText;

    public bool IsHeld => HoldText is not null;

    /// <summary>All queue items, newest first.</summary>
    public ObservableCollection<DownloadItemViewModel> Items { get; } = [];

    /// <summary>Queued and running items only.</summary>
    public ObservableCollection<DownloadItemViewModel> ActiveItems { get; } = [];

    [ObservableProperty] private int _activeCount;
    [ObservableProperty] private int _runningCount;
    [ObservableProperty] private int _finishedCount;
    [ObservableProperty] private int _failedCount;
    [ObservableProperty] private int _completedCount;

    /// <summary>Share of the current list that is done (downloaded, skipped or failed), 0–100.</summary>
    [ObservableProperty] private double _progressPercent;

    /// <summary>"245 of 672 downloaded" for the list in the queue.</summary>
    [ObservableProperty] private string _progressTitle = string.Empty;

    /// <summary>"427 left · 8 at a time · 3 failed".</summary>
    [ObservableProperty] private string _progressDetails = string.Empty;

    /// <summary>Something is still waiting, running or paused: the progress card is shown.</summary>
    [ObservableProperty] private bool _hasBatch;

    /// <summary>Which counters an item currently contributes to; kept so counts can be maintained incrementally.</summary>
    private readonly record struct Flags(bool Active, bool Running, bool Finished, bool Failed, bool Completed)
    {
        public static Flags Of(DownloadItemViewModel vm) => new(
            vm.IsActive,
            vm.IsRunning,
            vm.Status is DownloadStatus.Completed or DownloadStatus.Skipped or DownloadStatus.Canceled or DownloadStatus.Failed,
            vm.IsFailed,
            vm.Status is DownloadStatus.Completed or DownloadStatus.Skipped);
    }

    private readonly Dictionary<Guid, Flags> _flags = [];
    private int _active, _running, _finished, _failed, _completed;
    private DispatcherQueueTimer? _syncTimer;
    private bool _syncPending;

    private void Tally(Flags f, int sign)
    {
        if (f.Active) _active += sign;
        if (f.Running) _running += sign;
        if (f.Finished) _finished += sign;
        if (f.Failed) _failed += sign;
        if (f.Completed) _completed += sign;
    }

    private void Track(DownloadItemViewModel vm)
    {
        var now = Flags.Of(vm);
        if (_flags.TryGetValue(vm.Id, out var before))
        {
            if (before == now) return;
            Tally(before, -1);
        }

        _flags[vm.Id] = now;
        Tally(now, +1);
        ScheduleSync();
    }

    private void Untrack(Guid id)
    {
        if (_flags.Remove(id, out var before))
        {
            Tally(before, -1);
            ScheduleSync();
        }
    }

    private void Apply(DownloadChangedEventArgs e)
    {
        switch (e.Kind)
        {
            case DownloadChangeKind.Added:
                if (_byId.ContainsKey(e.Item.Id)) break;
                var vm = new DownloadItemViewModel(e.Item, _queue, _launcher, _dialogs, _notifications);
                _byId[e.Item.Id] = vm;
                // Items arrive oldest-first when the queue loads, so inserting at 0 keeps newest on top.
                Items.Insert(0, vm);
                Track(vm);
                break;

            case DownloadChangeKind.Updated:
            case DownloadChangeKind.Progress:
                if (_byId.TryGetValue(e.Item.Id, out var existing))
                {
                    existing.Refresh();
                    Track(existing);
                }

                break;

            case DownloadChangeKind.Removed:
                if (_byId.Remove(e.Item.Id, out var removed))
                {
                    Items.Remove(removed);
                    ActiveItems.Remove(removed);
                    Untrack(removed.Id);
                }

                break;
        }
    }

    /// <summary>Bursts of queue events (hundreds when the queue loads or is cleared) are folded into one sync.</summary>
    private void ScheduleSync()
    {
        if (_syncPending) return;
        _syncPending = true;
        if (_syncTimer is null)
        {
            var queue = DispatcherQueue.GetForCurrentThread();
            if (queue is null)
            {
                SyncActive();
                return;
            }

            _syncTimer = queue.CreateTimer();
            _syncTimer.Interval = TimeSpan.FromMilliseconds(100);
            _syncTimer.IsRepeating = false;
            _syncTimer.Tick += (_, _) => SyncActive();
        }

        _syncTimer.Start();
    }

    private void SyncActive()
    {
        _syncPending = false;

        // Keep ActiveItems in the same order as Items. Items only grows at the top and loses items, so the
        // relative order never changes: after dropping inactive items, ActiveItems is an ordered subsequence
        // of `desired` and a single merge pass fills in the rest.
        var desired = Items.Where(i => i.IsActive).ToList();
        var desiredSet = desired.ToHashSet();
        for (var i = ActiveItems.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(ActiveItems[i])) ActiveItems.RemoveAt(i);
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (i < ActiveItems.Count && ReferenceEquals(ActiveItems[i], desired[i])) continue;
            ActiveItems.Insert(i, desired[i]);
        }

        // Safety net: anything left past the end is out of order (should not happen).
        while (ActiveItems.Count > desired.Count) ActiveItems.RemoveAt(ActiveItems.Count - 1);

        ActiveCount = _active;
        RunningCount = _running;
        FinishedCount = _finished;
        FailedCount = _failed;
        CompletedCount = _completed;

        UpdateProgress();
    }

    /// <summary>
    /// Progress of the current batch: everything added since the oldest download that is still waiting (Items is
    /// newest first), so older finished downloads in the list don't count. Paused items count as left.
    /// </summary>
    private void UpdateProgress()
    {
        var oldestPending = -1;
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i].IsActive || Items[i].Status == DownloadStatus.Paused)
            {
                oldestPending = i;
                break;
            }
        }

        int done = 0, failed = 0, left = 0;
        for (var i = 0; i <= oldestPending; i++)
        {
            switch (Items[i].Status)
            {
                case DownloadStatus.Completed or DownloadStatus.Skipped: done++; break;
                case DownloadStatus.Failed: failed++; break;
                case DownloadStatus.Canceled: break;
                default: left++; break;
            }
        }

        var total = done + failed + left;
        HasBatch = left > 0;
        ProgressPercent = total == 0 ? 0 : 100.0 * (done + failed) / total;
        ProgressTitle = total == 0 ? string.Empty : $"{done:N0} of {total:N0} downloaded";
        var parts = new List<string> { left == 0 ? "All done" : $"{left:N0} left" };
        if (_running > 0) parts.Add($"{_running} downloading now");
        if (failed > 0) parts.Add(failed == 1 ? "1 failed" : $"{failed:N0} failed");
        ProgressDetails = string.Join(" · ", parts);
    }
}
