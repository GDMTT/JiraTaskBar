using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JiraTaskBar.App.Services;
using JiraTaskBar.Core.Jira;
using JiraTaskBar.Core.Storage;

namespace JiraTaskBar.App.ViewModels;

public sealed partial class BarViewModel : ObservableObject
{
    private readonly AppController _app;
    private readonly TicketFolderInitializer _folderInitializer;
    private readonly Dictionary<string, TicketViewModel> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _newTicketKeys = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<JiraIssue> _lastIssues = [];
    private int _pinnedCount;
    private IJiraClient? _slaOwner;
    private long _lastRebuildMinute = long.MinValue;
    private bool _refreshRequested;
    private bool _hasRefreshed;

    public BarViewModel(AppController app)
    {
        _app = app;
        _folderInitializer = new((root, key) => TicketFolders.EnsureFolder(root, key),
            warning => TicketFolderWarning = warning);
        Tickets.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowEmptyText));
    }

    public ObservableCollection<TicketViewModel> Tickets { get; } = [];
    public TicketFilter Filter { get; private set; } = new();
    public IReadOnlyList<JiraIssue> CalendarIssues => _lastIssues.Concat(Tickets.Select(t => t.Issue))
        .DistinctBy(i => i.Key, StringComparer.OrdinalIgnoreCase).ToList();
    public string FilterLabel => Filter.IsActive ? "Filters ●" : "Filter…";
    public string FilterTooltip => Filter.IsActive
        ? "Taskbar filters active. The running ticket remains visible. Click to edit or reset."
        : "Filter by ticket type, time until due date, ticket number, and summary";
    public IReadOnlyList<string> AvailableTypes => _lastIssues.Select(i => i.IssueType)
        .Where(t => !string.IsNullOrWhiteSpace(t)).Concat(Filter.Types).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList();

    public void ApplyFilter(TicketFilter filter)
    {
        Filter = filter;
        OnPropertyChanged(nameof(FilterLabel));
        OnPropertyChanged(nameof(FilterTooltip));
        OnPropertyChanged(nameof(EmptyText));
        Rebuild();
        Tick();
    }

    [ObservableProperty]
    private Orientation _orientation = Orientation.Vertical;

    /// <summary>Fixed button width for horizontal bars; NaN (auto/stretch) for vertical ones.</summary>
    [ObservableProperty]
    private double _buttonWidth = double.NaN;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyText))]
    private bool _isRefreshing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayStatusMessage), nameof(HasStatus), nameof(ShowEmptyText))]
    private string? _statusMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayStatusMessage), nameof(HasStatus), nameof(ShowEmptyText))]
    private string? _ticketFolderWarning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayStatusMessage), nameof(HasStatus), nameof(ShowEmptyText))]
    private string? _trayWarning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPending), nameof(PendingTooltip))]
    private int _pendingWorklogs;

    public string DisplayStatusMessage => string.Join(" ", new[] { StatusMessage, TrayWarning, TicketFolderWarning }.OfType<string>());

    public bool HasStatus => StatusMessage is not null || TrayWarning is not null || TicketFolderWarning is not null;

    public bool ShowEmptyText => Tickets.Count == 0 && !HasStatus;

    public bool HasPending => PendingWorklogs > 0;

    public string PendingTooltip => $"{PendingWorklogs} worklog(s) not yet saved to Jira. Click for details.";

    public string EmptyText => IsRefreshing || !_hasRefreshed ? "Loading tickets…" :
        Filter.IsActive ? "No tickets match your filters" : "No tickets match your query";

    internal void RequestRefresh()
    {
        if (IsRefreshing) _refreshRequested = true;
        else _ = RefreshAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsRefreshing) return;
        if (_app.Client is not { } client)
        {
            StatusMessage = "Not connected – open Settings";
            return;
        }

        IsRefreshing = true;
        try
        {
            var (issues, pinnedCount, warning) = await _app.FetchIssuesAsync();
            if (!ReferenceEquals(_app.Client, client)) return;
            if (ReferenceEquals(_slaOwner, client))
            {
                var previous = _lastIssues.Where(issue => issue.Sla is not null)
                    .DistinctBy(issue => issue.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(issue => issue.Key, issue => issue.Sla, StringComparer.OrdinalIgnoreCase);
                issues = issues.Select(issue => issue.IsServiceDesk && previous.TryGetValue(issue.Key, out var sla)
                    ? issue with { Sla = sla } : issue).ToArray();
            }
            _slaOwner = client;
            _lastIssues = issues;
            _pinnedCount = pinnedCount;
            _app.ReportAuthSuccess();
            StatusMessage = warning;
            Rebuild();
            _ = _folderInitializer.QueueAsync(_app.Settings.TicketFolderRoot, issues.Take(pinnedCount).Select(issue => issue.Key));
            await Task.WhenAll(_app.Worklogs.RetryPendingAsync(), LoadSlasAsync(client, issues));
        }
        catch (JiraApiException ex) when (ex.StatusCode == 401)
        {
            ReportJiraSignInFailure(client, ex);
        }
        catch (Exception ex)
        {
            Log.Error("Refresh failed", ex);
            if (ReferenceEquals(_app.Client, client))
            {
                StatusMessage = ex switch
                {
                    HttpRequestException => "Can't reach Jira. Check your connection and try again.",
                    OperationCanceledException or JiraApiException { StatusCode: 408 or 504 } => "Jira took too long to respond. Try again.",
                    _ => ex.Message,
                };
            }
        }
        finally
        {
            _hasRefreshed = true;
            IsRefreshing = false;
            PendingWorklogs = _app.Worklogs.PendingCount;
            if (_refreshRequested)
            {
                _refreshRequested = false;
                if (!_app.IsAuthFailed) _ = RefreshAsync();
            }
        }
    }

    internal void ReportJiraSignInFailure(IJiraClient client, JiraApiException error)
    {
        if (!ReferenceEquals(_app.Client, client)) return;
        StatusMessage = client.Connection.IsDataCenter ? error.Message : "Jira sign-in expired – update your API token in Settings";
        _app.ReportAuthFailure();
    }

    private async Task LoadSlasAsync(IJiraClient client, IReadOnlyList<JiraIssue> issues)
    {
        var result = issues.ToArray();
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4 };
        await Parallel.ForEachAsync(Enumerable.Range(0, result.Length).Where(i => result[i].IsServiceDesk),
            options, async (index, ct) =>
            {
                if (!ReferenceEquals(client, _app.Client)) return;
                var issue = result[index];
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    var sla = await client.GetRequestSlaAsync(issue.Key, timeout.Token);
                    result[index] = issue with { Sla = sla };
                }
                catch (JiraApiException ex) when (ex.StatusCode is 401 or 403 or 404)
                {
                    result[index] = issue with { Sla = null };
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    // A slow request must leave capacity for the next ticket.
                }
                catch (Exception ex) when (ex is JiraApiException or HttpRequestException)
                {
                    Log.Error($"Could not load SLA for {issue.Key}", ex);
                }
            });

        if (!ReferenceEquals(client, _app.Client) || result.SequenceEqual(issues)) return;
        _lastIssues = result;
        Rebuild();
    }

    /// <summary>Re-applies the active state after the tracker changes.</summary>
    public void SyncActive()
    {
        Rebuild();
        Tick();
    }

    /// <summary>Called every second to update the running timer text.</summary>
    public void Tick()
    {
        var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        if (minute != _lastRebuildMinute &&
            (Filter.UsesCurrentTime || _app.Settings.EffectiveTicketSort == TicketSort.ResolutionSla))
            Rebuild();
        var activeKey = _app.Tracker.ActiveKey;
        foreach (var t in Tickets)
        {
            var active = string.Equals(t.Key, activeKey, StringComparison.OrdinalIgnoreCase);
            t.IsActive = active;
            t.RefreshDueDate();
            t.ElapsedText = active ? FormatElapsed(_app.Tracker.Elapsed) : string.Empty;
        }
    }

    public TicketViewModel? Find(string key) => _byKey.GetValueOrDefault(key);

    public void RefreshDisplay()
    {
        Rebuild();
        foreach (var t in Tickets) t.RefreshDisplay();
    }

    /// <summary>Refreshes commands whose availability depends on the Jira connection.</summary>
    public void RefreshConnectionState()
    {
        _ = _folderInitializer.QueueAsync(null, []);
        _newTicketKeys.Clear();
        foreach (var ticket in Tickets)
        {
            ticket.IsNew = false;
            ticket.RefreshConnectionState();
        }
    }

    internal void MarkTicketAdded(IJiraClient client, string key)
    {
        _newTicketKeys.Add(key);
        if (ReferenceEquals(client, _slaOwner) && Find(key) is { } ticket) ticket.IsNew = true;
    }

    internal void AcknowledgeTicket(TicketViewModel ticket)
    {
        if (!ticket.IsNew) return;
        _newTicketKeys.Remove(ticket.Key);
        ticket.IsNew = false;
    }

    private void Rebuild()
    {
        var activeKey = _app.Tracker.ActiveKey;
        var now = DateTimeOffset.UtcNow;
        _lastRebuildMinute = now.ToUnixTimeSeconds() / 60;
        var target = new List<TicketViewModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiblePins = 0;

        for (var index = 0; index < _lastIssues.Count; index++)
        {
            var issue = _lastIssues[index];
            var isPinned = index < _pinnedCount;
            var vm = GetOrCreate(issue);
            vm.Issue = issue;
            vm.IsStale = false;
            vm.IsNew = isPinned && _newTicketKeys.Contains(issue.Key);
            if (!Filter.Matches(issue, now, TimeZoneInfo.Local))
            {
                if (!isPinned || !issue.Key.Equals(activeKey, StringComparison.OrdinalIgnoreCase)) continue;
                vm.IsStale = true;
            }
            target.Add(vm);
            seen.Add(issue.Key);
            if (isPinned) visiblePins++;
        }

        // A running ticket outside the visible list stays in the queue section.
        if (activeKey is not null && !seen.Contains(activeKey))
        {
            var vm = _byKey.GetValueOrDefault(activeKey) ?? GetOrCreate(TicketViewModel.Placeholder(activeKey));
            vm.IsStale = true;
            target.Add(vm);
        }

        ApplyQueueLayout(target, visiblePins, now);

        // Move/insert in place so existing buttons (and hover state) survive refreshes.
        for (var i = 0; i < target.Count; i++)
        {
            var current = Tickets.IndexOf(target[i]);
            if (current < 0) Tickets.Insert(i, target[i]);
            else if (current != i) Tickets.Move(current, i);
        }
        while (Tickets.Count > target.Count)
            Tickets.RemoveAt(Tickets.Count - 1);

        foreach (var ticket in target)
            _ = LoadTypeIconAsync(ticket);

        foreach (var key in _byKey.Keys.Where(k => !target.Any(t => t.Key.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList())
            _byKey.Remove(key);
    }

    private void ApplyQueueLayout(List<TicketViewModel> target, int visiblePins, DateTimeOffset now)
    {
        var settings = _app.Settings;
        var grouping = settings.TicketGrouping;
        var queue = target.Skip(visiblePins).ToArray();
        target.RemoveRange(visiblePins, target.Count - visiblePins);

        var groups = queue.GroupBy(ticket => grouping switch
        {
            TicketGrouping.Priority => ticket.PriorityLabel,
            TicketGrouping.Type => string.IsNullOrWhiteSpace(ticket.Issue.IssueType) ? "No type" : ticket.Issue.IssueType,
            TicketGrouping.Project => IssueOrdering.ProjectPart(ticket.Key),
            _ => string.Empty,
        }, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => grouping == TicketGrouping.Priority ? group.First().Issue.PriorityRank : 0)
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase).ToArray();

        var showHeaders = settings.HasTicketGrouping && groups.Length > 0;
        foreach (var pin in target) pin.GroupLabel = showHeaders ? string.Empty : null;

        foreach (var group in groups)
        {
            var first = true;
            foreach (var ticket in SortQueue(group, settings, now))
            {
                ticket.GroupLabel = showHeaders ? (first ? group.Key : string.Empty) : null;
                target.Add(ticket);
                first = false;
            }
        }
    }

    private static IEnumerable<TicketViewModel> SortQueue(IEnumerable<TicketViewModel> tickets, AppSettings settings,
        DateTimeOffset now)
    {
        var sort = settings.EffectiveTicketSort;
        var descending = settings.SortTicketsDescending;
        var byProject = StringComparer.OrdinalIgnoreCase;
        if (sort == TicketSort.Number)
        {
            return descending
                ? tickets.OrderByDescending(ticket => IssueOrdering.NumberPart(ticket.Key))
                    .ThenByDescending(ticket => IssueOrdering.ProjectPart(ticket.Key), byProject)
                : tickets.OrderBy(ticket => IssueOrdering.NumberPart(ticket.Key))
                    .ThenBy(ticket => IssueOrdering.ProjectPart(ticket.Key), byProject);
        }

        var withSortValues = tickets.Select(ticket => (Ticket: ticket, Value: sort == TicketSort.ResolutionSla
            ? ticket.Issue.Sla?.RemainingForSort(now) : ticket.Issue.Priority?.Rank));
        return withSortValues.OrderBy(item => item.Value is null)
            .ThenBy(item => descending ? -item.Value : item.Value)
            .ThenBy(item => IssueOrdering.ProjectPart(item.Ticket.Key), byProject)
            .ThenBy(item => IssueOrdering.NumberPart(item.Ticket.Key))
            .Select(item => item.Ticket);
    }

    /// <summary>Shows the issue type's Jira icon (cached per type); the built-in glyph stays if it can't load.</summary>
    private async Task LoadTypeIconAsync(TicketViewModel ticket)
    {
        var avatarId = ticket.Issue.IssueTypeAvatarId;
        var icon = await _app.Icons.GetAsync(avatarId);
        // The issue may have been refreshed (e.g. type changed) while the icon loaded.
        if (ticket.Issue.IssueTypeAvatarId == avatarId) ticket.TypeIcon = icon;
    }

    private TicketViewModel GetOrCreate(JiraIssue issue)
    {
        if (_byKey.TryGetValue(issue.Key, out var existing)) return existing;
        var vm = new TicketViewModel(issue,
            toggle: t =>
            {
                AcknowledgeTicket(t);
                _app.ToggleTimer(t.Key);
            },
            open: t => _app.OpenInBrowser(t.Key),
            comment: t => _app.OpenCommentEditor(t),
            settings: () => _app.Settings,
            canComment: () => _app.Client is not null,
            calendar: t => _app.OpenWorklogCalendar(t),
            openFolder: (ticket, app) => _app.OpenTicketFolderAsync(ticket.Key, app));
        _byKey[issue.Key] = vm;
        return vm;
    }

    public static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes}:{elapsed.Seconds:00}";
}
