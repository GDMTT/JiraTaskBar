namespace JiraTaskBar.App.Services;

/// <summary>Queues folder I/O off the dispatcher. Requests and warnings stay on the dispatcher.</summary>
internal sealed class TicketFolderInitializer(Action<string, string> createFolder, Action<string?> reportWarning)
{
    private readonly Dictionary<string, RootWork> _roots = new(StringComparer.OrdinalIgnoreCase);
    private RootWork? _current;

    public Task QueueAsync(string? root, IEnumerable<string> pinnedKeys)
    {
        if (!string.Equals(root, _current?.Path, StringComparison.OrdinalIgnoreCase))
        {
            if (_current is { Worker.IsCompleted: true } previous)
                _roots.Remove(previous.Path);

            _current = null;
            if (!string.IsNullOrWhiteSpace(root) && !_roots.TryGetValue(root, out _current))
                _roots.Add(root, _current = new RootWork(root));
        }

        if (_current is not { } current)
        {
            reportWarning(null);
            return Task.CompletedTask;
        }

        current.Pinned = pinnedKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        ReportCurrentFailures(current);
        if (!current.Worker.IsCompleted) return current.Worker;

        current.Worker = ProcessMissingFoldersAsync(current);
        return current.Worker;
    }

    private async Task ProcessMissingFoldersAsync(RootWork work)
    {
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (ReferenceEquals(_current, work))
        {
            // Each key gets one attempt per worker. A later refresh can retry a failure.
            var pending = work.Pinned.Where(key => !work.Created.Contains(key) && !attempted.Contains(key)).ToArray();
            if (pending.Length == 0) break;

            foreach (var key in pending)
            {
                if (!ReferenceEquals(_current, work)) break;
                if (!work.Pinned.Contains(key)) continue;

                attempted.Add(key);
                if (await Task.Run(() => TryCreateFolder(work.Path, key)))
                {
                    work.Created.Add(key);
                    work.Failed.Remove(key);
                }
                else work.Failed.Add(key);

                if (ReferenceEquals(_current, work))
                    ReportCurrentFailures(work);
            }
        }

        if (!ReferenceEquals(_current, work))
            _roots.Remove(work.Path);
    }

    private bool TryCreateFolder(string root, string key)
    {
        try
        {
            createFolder(root, key);
            return true;
        }
        catch (Exception ex) when (TicketFolders.IsFolderError(ex))
        {
            Log.Error($"Could not create folder for {key}", ex);
            return false;
        }
    }

    private void ReportCurrentFailures(RootWork work)
    {
        var failures = work.Pinned.Count(work.Failed.Contains);
        reportWarning(failures switch
        {
            0 => null,
            1 => "Could not create one pinned ticket folder. Check the folder location in Settings.",
            _ => $"Could not create {failures} pinned ticket folders. Check the folder location in Settings.",
        });
    }

    private sealed class RootWork(string path)
    {
        public string Path { get; } = path;
        public HashSet<string> Pinned { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Created { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Failed { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Task Worker { get; set; } = Task.CompletedTask;
    }
}
