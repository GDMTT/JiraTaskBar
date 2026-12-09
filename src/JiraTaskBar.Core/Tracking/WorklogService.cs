using JiraTaskBar.Core.Jira;
using JiraTaskBar.Core.Storage;

namespace JiraTaskBar.Core.Tracking;

public static class WorklogPolicy
{
    /// <summary>Seconds to send to Jira, or null when the session should not be logged.</summary>
    public static int? SecondsToLog(TimeSpan duration, ShortSessionMode mode)
    {
        var seconds = (int)Math.Round(duration.TotalSeconds);
        if (seconds >= 60) return seconds;
        return mode == ShortSessionMode.RoundUpToMinute && seconds > 0 ? 60 : null;
    }
}

public sealed record WorklogOwner(string Site, string Login, string? CloudId, bool IsDataCenter)
{
    public static WorklogOwner FromConnection(JiraConnection connection) =>
        new(connection.SiteUrl.AbsoluteUri,
            connection.IsDataCenter ? connection.Email : connection.Email.ToUpperInvariant(),
            connection.CloudId is null ? null : JiraConnection.NormalizeCloudId(connection.CloudId),
            connection.IsDataCenter);
}

public sealed record PendingWorklog(Guid Id, string Key, DateTimeOffset StartedUtc, int Seconds, string? LastError, int Attempts,
    WorklogOwner? Owner = null, string? JiraAccountId = null, bool MayHavePosted = false, bool Staged = false);

/// <summary>Durable worklogs awaiting delivery or confirmation.</summary>
public sealed class WorklogQueue
{
    private readonly JsonFileStore<List<PendingWorklog>> _store;
    private List<PendingWorklog> _items;
    private readonly object _gate = new();

    public WorklogQueue(JsonFileStore<List<PendingWorklog>> store)
    {
        _store = store;
        _items = store.Load() ?? [];
    }

    public int Count { get { lock (_gate) return _items.Count; } }
    public IReadOnlyList<PendingWorklog> Snapshot() { lock (_gate) return _items.ToList(); }
    public PendingWorklog? Find(Guid id) { lock (_gate) return _items.Find(item => item.Id == id); }

    public void Enqueue(PendingWorklog item)
    {
        lock (_gate)
        {
            if (_items.All(pending => pending.Id != item.Id)) Save([.. _items, item]);
        }
    }

    public bool Replace(PendingWorklog item)
    {
        lock (_gate)
        {
            var index = _items.FindIndex(pending => pending.Id == item.Id);
            if (index < 0) return false;
            List<PendingWorklog> updated = [.. _items];
            updated[index] = item;
            Save(updated);
            return true;
        }
    }

    public void Remove(Guid id)
    {
        lock (_gate)
        {
            if (_items.Any(item => item.Id == id)) Save(_items.Where(item => item.Id != id).ToList());
        }
    }

    private void Save(List<PendingWorklog> updated)
    {
        _store.Save(updated);
        _items = updated;
    }
}

public enum WorklogOutcome { Posted, Skipped, Queued }

/// <param name="IsAuthFailure">Jira rejected the credentials (401); the worklog is still queued.</param>
public sealed record WorklogResult(WorklogOutcome Outcome, int Seconds, string? Error = null, bool IsAuthFailure = false);

/// <summary>Stages finished sessions locally and delivers them to the original Jira sign-in.</summary>
public sealed class WorklogService
{
    private readonly Func<IJiraClient?> _client;
    private readonly WorklogQueue _queue;
    private readonly Func<ShortSessionMode> _mode;
    private readonly SemaphoreSlim _deliveryGate = new(1, 1);

    public WorklogService(Func<IJiraClient?> client, WorklogQueue queue, Func<ShortSessionMode> mode)
    {
        _client = client;
        _queue = queue;
        _mode = mode;
    }

    public int PendingCount => _queue.Count;
    public IReadOnlyList<PendingWorklog> Pending => _queue.Snapshot();
    public WorklogOwner? CurrentOwner => _client() is { } client ? WorklogOwner.FromConnection(client.Connection) : null;

    public event EventHandler? QueueChanged;

    internal bool IsStaged(Guid id) => _queue.Find(id)?.Staged == true;

    internal void Stage(CompletedSession session) => Enqueue(session, staged: true);

    internal void ReleaseStaged(Guid? id = null)
    {
        foreach (var item in _queue.Snapshot())
        {
            if (item.Staged && (id is null || item.Id == id))
                _queue.Replace(item with { Staged = false });
        }
    }

    private void Enqueue(CompletedSession session, bool staged)
    {
        if (WorklogPolicy.SecondsToLog(session.Duration, _mode()) is { } seconds)
            _queue.Enqueue(new PendingWorklog(session.Id, session.Key, session.StartedUtc, seconds, null, 0,
                session.Owner, Staged: staged));
    }

    public Task<WorklogResult> LogAsync(CompletedSession session, CancellationToken ct = default)
    {
        if (session.Id == Guid.Empty)
            session = session with { Id = Guid.NewGuid(), Owner = session.Owner ?? CurrentOwner };
        Enqueue(session, staged: false);
        return DeliverAsync(session.Id, ct);
    }

    public async Task<WorklogResult> DeliverAsync(Guid id, CancellationToken ct = default)
    {
        await _deliveryGate.WaitAsync(ct);
        try
        {
            return await DeliverCoreAsync(id, ct);
        }
        finally
        {
            _deliveryGate.Release();
            QueueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <returns>The number of worklogs still pending.</returns>
    public async Task<int> RetryPendingAsync(CancellationToken ct = default)
    {
        var owner = CurrentOwner;
        if (owner is null) return _queue.Count;
        var eligible = _queue.Snapshot().Where(item => !item.Staged && item.Owner == owner).ToArray();
        if (eligible.Length == 0) return _queue.Count;

        await _deliveryGate.WaitAsync(ct);
        try
        {
            foreach (var item in eligible)
            {
                var result = await DeliverCoreAsync(item.Id, ct);
                if (result.IsAuthFailure) throw new JiraApiException(result.Error!, 401);
            }
        }
        finally
        {
            _deliveryGate.Release();
            QueueChanged?.Invoke(this, EventArgs.Empty);
        }
        return _queue.Count;
    }

    public string? PendingStatus(PendingWorklog item) => BlockedReason(item, CurrentOwner) ?? item.LastError
        ?? (item.MayHavePosted ? "Waiting to confirm the previous Jira request." : null);

    private static string? BlockedReason(PendingWorklog item, WorklogOwner? currentOwner)
    {
        if (item.Owner is null) return "Original Jira sign-in is unknown. This worklog requires manual review.";
        if (currentOwner != item.Owner) return "Sign in to the original Jira site and account to resume delivery.";
        return null;
    }

    private async Task<WorklogResult> DeliverCoreAsync(Guid id, CancellationToken ct)
    {
        if (_queue.Find(id) is not { Staged: false } item) return new WorklogResult(WorklogOutcome.Skipped, 0);
        var client = _client();
        var owner = client is null ? null : WorklogOwner.FromConnection(client.Connection);
        if (BlockedReason(item, owner) is { } blocked)
            return new WorklogResult(WorklogOutcome.Queued, item.Seconds, blocked);

        try
        {
            var account = (await client!.GetMyselfAsync(ct)).AccountId;
            if (string.IsNullOrWhiteSpace(account) || (item.JiraAccountId is not null && item.JiraAccountId != account))
                return KeepPending(item, "Jira could not confirm the original account for this worklog.");

            // Settings may have reconnected while Jira was verifying the account.
            if (!ReferenceEquals(client, _client()))
                return new WorklogResult(WorklogOutcome.Queued, item.Seconds, "The Jira connection changed.");

            var marker = $"Jira TaskBar session {item.Id:N}";
            if (item.MayHavePosted)
            {
                var worklogs = await client.GetWorklogsAsync(item.Key, item.StartedUtc.AddSeconds(-1),
                    item.StartedUtc.AddSeconds(1), ct);
                // A missing worklog can still be processing server-side. Only positive evidence
                // resolves an uncertain POST, and this branch never sends a second one.
                if (!worklogs.Any(worklog => worklog.AuthorAccountId == account && worklog.Comment == marker))
                    return KeepPending(item, "Jira has not confirmed the previous request. Verify the worklog in Jira before logging it manually.");
            }
            else
            {
                item = item with { JiraAccountId = account, MayHavePosted = true, Attempts = item.Attempts + 1, LastError = null };
                if (!_queue.Replace(item)) return new WorklogResult(WorklogOutcome.Skipped, 0);
                try
                {
                    await client.PostTrackedWorklogAsync(item.Key, item.StartedUtc.ToLocalTime(), item.Seconds, marker, ct);
                }
                catch (JiraApiException ex) when (!ex.ResponseWasSuccessful &&
                    ex.StatusCode is 400 or 401 or 403 or 404 or 409 or 413 or 415 or 422 or 429)
                {
                    return KeepPending(item with { MayHavePosted = false }, ex.Message, ex.StatusCode == 401);
                }
            }

            _queue.Remove(item.Id);
            return new WorklogResult(WorklogOutcome.Posted, item.Seconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return KeepPending(item, ex.Message, ex is JiraApiException { StatusCode: 401 });
        }
    }

    private WorklogResult KeepPending(PendingWorklog item, string error, bool authFailure = false)
    {
        if (item.LastError != error || _queue.Find(item.Id)?.MayHavePosted != item.MayHavePosted)
            _queue.Replace(item with { LastError = error });
        return new WorklogResult(WorklogOutcome.Queued, item.Seconds, error, authFailure);
    }

    public void Discard(Guid id)
    {
        _queue.Remove(id);
        QueueChanged?.Invoke(this, EventArgs.Empty);
    }
}
