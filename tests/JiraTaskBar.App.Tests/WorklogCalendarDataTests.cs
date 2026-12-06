using JiraTaskBar.App.Services;
using JiraTaskBar.Core.Jira;
using JiraTaskBar.Core.Tracking;
using System.Net.Http;

namespace JiraTaskBar.App.Tests;

public class WorklogCalendarDataTests
{
    private static readonly WorklogCalendarRange CalendarRange = new(new(2026, 11, 15), new(2026, 11, 22));
    private static JiraIssue Issue(string key) => new(key, key, null, "Open", "software", "Task");

    [Fact]
    public async Task Loads_worklogs_for_every_queue_ticket_and_selected_ticket_once()
    {
        var client = new CalendarClient();

        var result = await WorklogCalendarData.LoadAsync(client,
            [Issue("ABC-1"), Issue("ABC-2"), Issue("abc-1")], Issue("ABC-3"), CalendarRange, CancellationToken.None);

        Assert.Equal(["ABC-1", "ABC-2", "ABC-3"], client.RequestedKeys);
        Assert.Equal(["ABC-1", "ABC-2", "ABC-3"], result.Worklogs.Select(worklog => worklog.IssueKey));
        Assert.Equal(3, result.IssueKeys.Count);
        Assert.Equal(0, result.FailedIssueCount);
    }

    [Fact]
    public async Task Keeps_successful_ticket_worklogs_when_one_ticket_fails()
    {
        var client = new CalendarClient { FailingKey = "ABC-2" };

        var result = await WorklogCalendarData.LoadAsync(client,
            [Issue("ABC-1"), Issue("ABC-2")], Issue("ABC-1"), CalendarRange, CancellationToken.None);

        Assert.Equal("ABC-1", Assert.Single(result.Worklogs).IssueKey);
        Assert.Equal(1, result.FailedIssueCount);
    }

    [Fact]
    public async Task Discovers_tickets_outside_the_queue_and_only_counts_the_signed_in_account()
    {
        var client = new CalendarClient { Discovered = [Issue("DONE-42"), Issue("abc-1")] };

        var result = await WorklogCalendarData.LoadAsync(client, [Issue("ABC-1")], Issue("ABC-1"),
            CalendarRange, CancellationToken.None, ["done-42", "LOCAL-2"]);

        Assert.Equal(("my-account", new DateOnly(2026, 11, 24)), client.DiscoveryQuery);
        Assert.Equal(["ABC-1", "DONE-42", "LOCAL-2"], client.RequestedKeys);
        Assert.Equal(["ABC-1", "DONE-42", "LOCAL-2"], result.Worklogs.Select(worklog => worklog.IssueKey));
        Assert.Equal(1800, result.Worklogs.Sum(worklog => worklog.TimeSpentSeconds));
    }

    [Fact]
    public async Task Uses_known_tickets_and_reports_when_Jira_search_fails()
    {
        var client = new CalendarClient { FailDiscovery = true };

        var result = await WorklogCalendarData.LoadAsync(client, [], Issue("ABC-1"), CalendarRange, CancellationToken.None);

        Assert.True(result.DiscoveryFailed);
        Assert.Equal("ABC-1", Assert.Single(result.Worklogs).IssueKey);
    }

    [Fact]
    public async Task Previews_known_tickets_when_discovery_fails()
    {
        var client = new CalendarClient { FailDiscovery = true };

        await WorklogCalendarData.LoadAsync(client, [Issue("ABC-2"), Issue("abc-2")], Issue("ABC-1"),
            CalendarRange, CancellationToken.None, showPreview: preview =>
            {
                Assert.True(preview.DiscoveryFailed);
                Assert.Equal(["ABC-2", "ABC-1"], preview.Worklogs.Select(worklog => worklog.IssueKey));
                Assert.Equal(["ABC-2", "ABC-1"], client.RequestedKeys);
                Assert.All(client.RequestedBounds, request => Assert.NotNull(request.From));
            });
    }

    [Fact]
    public async Task Shows_recent_worklogs_before_checking_older_overlaps()
    {
        var start = WorklogCalendarLayout.LocalDateTime(CalendarRange.Start, TimeOnly.MinValue, TimeZoneInfo.Local);
        var end = WorklogCalendarLayout.LocalDateTime(CalendarRange.EndExclusive, TimeOnly.MinValue, TimeZoneInfo.Local);
        var split = WorklogCalendarLayout.LocalDateTime(CalendarRange.Start.AddDays(-1), TimeOnly.MinValue, TimeZoneInfo.Local);
        var client = new CalendarClient
        {
            Worklogs =
            [
                Log("old-overlap", split.AddHours(-1), 3 * 24 * 3600),
                Log("ends-at-start", start.AddHours(-2), 2 * 3600),
                Log("at-split", split, 2 * 24 * 3600),
                Log("overnight", start.AddMinutes(-30), 3600),
                Log("at-end", end, 600),
            ],
        };

        var result = await WorklogCalendarData.LoadAsync(client, [], Issue("ABC-1"), CalendarRange,
            CancellationToken.None, showPreview: preview =>
            {
                Assert.Equal(["at-split", "overnight"], preview.Worklogs.Select(worklog => worklog.Id));
                Assert.Single(client.RequestedKeys);
                Assert.Equal(CalendarRange.Start.AddDays(-3), client.PreviewFrom);
            });

        Assert.Equal(["old-overlap", "at-split", "overnight"], result.Worklogs.Select(worklog => worklog.Id));
        Assert.Equal([(split, end), ((DateTimeOffset?)null, split)], client.RequestedBounds);

        static JiraWorklog Log(string id, DateTimeOffset started, int seconds) =>
            new(id, "ABC-1", started, seconds, "Me", null) { AuthorAccountId = "my-account" };
    }

    [Fact]
    public void Replacing_one_tickets_history_keeps_other_ticket_worklogs()
    {
        var started = DateTimeOffset.Now;
        JiraWorklog[] existing =
        [
            new("1", "ABC-1", started, 600, "Me", null),
            new("2", "ABC-2", started, 900, "Me", null),
        ];
        JiraWorklog[] replacement = [new("3", "ABC-1", started, 1200, "Me", null)];

        var merged = WorklogCalendarData.ReplaceIssueWorklogs(existing, "abc-1", replacement);

        Assert.Equal(["ABC-2:2", "ABC-1:3"], merged.Select(worklog => $"{worklog.IssueKey}:{worklog.Id}"));
    }

    [Fact]
    public void Confirmed_moves_reconcile_old_and_new_ranges_without_replacing_other_worklogs()
    {
        var boundary = WorklogCalendarLayout.LocalDateTime(CalendarRange.EndExclusive, TimeOnly.MinValue, TimeZoneInfo.Local);
        var nextRange = new WorklogCalendarRange(CalendarRange.EndExclusive, CalendarRange.EndExclusive.AddDays(7));
        var before = new JiraWorklog("1", "abc-1", boundary.AddMinutes(-30), 3600, "Me", null);
        var after = before with { Started = boundary.AddHours(1), TimeSpentSeconds = 1200 };
        var other = before with { IssueKey = "OTHER-1" };
        var change = new ConfirmedCalendarWorklogChange(before, after);

        Assert.True(change.Overlaps(CalendarRange));
        Assert.True(change.Overlaps(nextRange));
        Assert.Equal([other], change.Apply([before, other], CalendarRange));
        Assert.Equal([other, after], change.Apply([before with { IssueKey = "ABC-1" }, other], nextRange));
        Assert.False(change.IsReflectedBy(Result([]), CalendarRange));
        Assert.False(change.IsReflectedBy(Result([before]), nextRange));
        Assert.True(change.IsReflectedBy(Result([after with { IssueKey = "ABC-1" }]), nextRange));

        static WorklogCalendarLoadResult Result(IReadOnlyList<JiraWorklog> logs) =>
            new(logs, [], ["ABC-1"], 0, "me", false);
    }

    [Fact]
    public void Confirmed_creates_and_deletes_reconcile_by_ticket_and_worklog_id()
    {
        var start = WorklogCalendarLayout.LocalDateTime(CalendarRange.Start, new TimeOnly(12, 0), TimeZoneInfo.Local);
        var saved = new JiraWorklog("7", "ABC-1", start, 1800, "Me", "Saved");
        var other = saved with { IssueKey = "ABC-2" };
        var create = new ConfirmedCalendarWorklogChange(null, saved);
        var delete = new ConfirmedCalendarWorklogChange(saved, null);

        Assert.Equal([other, saved], create.Apply([other, saved with { TimeSpentSeconds = 600 }], CalendarRange));
        Assert.Equal([other], delete.Apply([other, saved], CalendarRange));
        Assert.False(delete.IsReflectedBy(new([saved], [], ["ABC-1"], 0, "me", false), CalendarRange));
        Assert.False(delete.IsReflectedBy(new([], [], ["ABC-2"], 0, "me", false), CalendarRange));
        Assert.True(delete.IsReflectedBy(new([], [], ["ABC-1"], 0, "me", false), CalendarRange));
    }

    [Fact]
    public void Repeated_moves_and_deletion_cover_all_previously_affected_ranges()
    {
        var start = WorklogCalendarLayout.LocalDateTime(CalendarRange.Start, new TimeOnly(12, 0), TimeZoneInfo.Local);
        var middleRange = new WorklogCalendarRange(CalendarRange.Start.AddDays(7), CalendarRange.EndExclusive.AddDays(7));
        var lastRange = new WorklogCalendarRange(CalendarRange.Start.AddDays(14), CalendarRange.EndExclusive.AddDays(14));
        var first = new JiraWorklog("1", "ABC-1", start, 3600, "Me", null);
        var middle = first with { Started = start.AddDays(7) };
        var last = first with { Started = start.AddDays(14) };
        var changes = new ConfirmedCalendarWorklogChange(null, first).Then(new(first, middle)).Then(new(middle, last));
        var deletion = changes.Then(new(last, null));

        Assert.True(changes.Overlaps(middleRange));
        Assert.Empty(changes.Apply([middle], middleRange));
        Assert.False(changes.IsReflectedBy(new([middle], [], ["ABC-1"], 0, "me", false), middleRange));
        Assert.True(changes.IsReflectedBy(new([last with { TimeSpentSeconds = 900 }], [], ["ABC-1"], 0, "me", false), lastRange));
        Assert.True(deletion.Overlaps(CalendarRange));
        Assert.True(deletion.Overlaps(middleRange));
        Assert.Empty(deletion.Apply([middle], middleRange));
        Assert.False(deletion.IsReflectedBy(new([], [], ["ABC-1"], 0, "me", false), lastRange));
        Assert.True(deletion.IsReflectedBy(new([], [], ["ABC-1"], 0, "me", false),
            new(CalendarRange.Start, lastRange.EndExclusive)));
    }

    [Fact]
    public async Task Revalidating_without_a_preview_uses_one_range_read_per_ticket()
    {
        var baseline = new CalendarClient();
        var experiment = new CalendarClient();
        var issue = Issue("ABC-1");
        await WorklogCalendarData.LoadAsync(baseline, [], issue, CalendarRange, CancellationToken.None, showPreview: _ => { });
        await WorklogCalendarData.LoadAsync(experiment, [], issue, CalendarRange, CancellationToken.None);

        Assert.Equal(2, baseline.DiscoveryRequestCount);
        Assert.Equal(2, baseline.RequestedBounds.Count);
        Assert.Equal(1, experiment.DiscoveryRequestCount);
        Assert.Single(experiment.RequestedBounds);
    }

    private sealed class CalendarClient : IJiraClient
    {
        public JiraConnection Connection { get; } = new(new Uri("https://example.atlassian.net/"), "me@example.com", "token");
        public List<string> RequestedKeys { get; } = [];
        public string? FailingKey { get; init; }
        public bool FailDiscovery { get; init; }
        public IReadOnlyList<JiraIssue> Discovered { get; init; } = [];
        public IReadOnlyList<JiraWorklog>? Worklogs { get; init; }
        public (string AccountId, DateOnly Until)? DiscoveryQuery { get; private set; }
        public int DiscoveryRequestCount { get; private set; }
        public DateOnly? PreviewFrom { get; private set; }
        public List<(DateTimeOffset? From, DateTimeOffset Until)> RequestedBounds { get; } = [];

        public Task<IReadOnlyList<JiraWorklog>> GetWorklogsAsync(string issueKey, CancellationToken ct = default)
        {
            RequestedKeys.Add(issueKey);
            if (issueKey.Equals(FailingKey, StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("temporary failure");
            var started = WorklogCalendarLayout.LocalDateTime(CalendarRange.Start, new TimeOnly(12, 0), TimeZoneInfo.Local);
            IReadOnlyList<JiraWorklog> worklogs = Worklogs ??
                [new(issueKey + "-worklog", issueKey, started, 600, "Me", null) { AuthorAccountId = "my-account" },
                 new(issueKey + "-other", issueKey, started, 1200, "Me", null) { AuthorAccountId = "another-account" }];
            return Task.FromResult(worklogs);
        }

        public async Task<IReadOnlyList<JiraWorklog>> GetWorklogsAsync(string issueKey, DateTimeOffset? startedFrom,
            DateTimeOffset startedUntil, CancellationToken ct = default)
        {
            RequestedBounds.Add((startedFrom, startedUntil));
            var worklogs = await GetWorklogsAsync(issueKey, ct);
            return worklogs.Where(worklog => (startedFrom is null || worklog.Started >= startedFrom) &&
                worklog.Started <= startedUntil).ToArray();
        }

        public Task<JiraUser> GetMyselfAsync(CancellationToken ct = default) => Task.FromResult(new JiraUser("my-account", "Me", null));
        public Task<IReadOnlyList<JiraIssue>> FindWorklogIssuesAsync(string accountId, DateOnly until, CancellationToken ct = default)
        {
            DiscoveryRequestCount++;
            DiscoveryQuery = (accountId, until);
            return FailDiscovery ? throw new HttpRequestException("search unavailable") : Task.FromResult(Discovered);
        }
        public Task<IReadOnlyList<JiraIssue>> FindWorklogIssuesAsync(string accountId, DateOnly from, DateOnly until,
            CancellationToken ct = default)
        {
            PreviewFrom = from;
            return FindWorklogIssuesAsync(accountId, until, ct);
        }
        public Task<JiraDurationSettings> GetTimeTrackingConfigurationAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<JiraPriority>> GetPrioritiesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<JiraIssue>> SearchAsync(string jql, IReadOnlyList<JiraPriority> priorities, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<JiraIssueLookup>> FetchIssuesByKeyAsync(IReadOnlyList<string> keys, IReadOnlyList<JiraPriority> priorities, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JiraSla?> GetRequestSlaAsync(string issueKey, CancellationToken ct = default) => Task.FromResult<JiraSla?>(null);
        public Task AddWorklogAsync(string issueKey, DateTimeOffset startedLocal, int timeSpentSeconds, string? comment = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpdateWorklogAsync(string issueKey, JiraWorklog worklog, DateTimeOffset startedLocal, int timeSpentSeconds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task AddCommentAsync(string issueKey, string wikiMarkup, bool isInternal, CancellationToken ct = default) => throw new NotSupportedException();
        public Task AddWorklogCommentAsync(string issueKey, string worklogId, string wikiMarkup, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> AddWorklogWithIdAsync(string issueKey, DateTimeOffset startedLocal, int timeSpentSeconds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteWorklogAsync(string issueKey, string worklogId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> AddAttachmentAsync(string issueKey, string filePath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]?> GetIssueTypeIconAsync(string avatarId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
