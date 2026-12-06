using System.Collections.Concurrent;
using System.IO;
using JiraTaskBar.App.Services;

namespace JiraTaskBar.App.Tests;

public class TicketFolderInitializerTests
{
    [Fact]
    public async Task Blocked_folder_work_is_coalesced_and_cannot_hold_up_a_new_root()
    {
        const string oldRoot = @"\\old-share\Tickets";
        const string newRoot = @"C:\Tickets";
        var calls = new ConcurrentQueue<(string Root, string Key)>();
        var oldFolderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseOldFolder = new ManualResetEventSlim();
        string? warning = null;
        var initializer = new TicketFolderInitializer((root, key) =>
        {
            calls.Enqueue((root, key));
            if (root != oldRoot) return;

            oldFolderStarted.SetResult();
            releaseOldFolder.Wait();
            throw new IOException("The old share is unavailable.");
        }, value => warning = value);

        var oldWork = initializer.QueueAsync(oldRoot, ["ABC-1"]);
        try
        {
            await oldFolderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(oldWork, initializer.QueueAsync(oldRoot, ["abc-1", "ABC-2"]));

            await initializer.QueueAsync(null, []);
            await initializer.QueueAsync(newRoot, ["ABC-1"]).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(oldWork.IsCompleted);
            Assert.Null(warning);
        }
        finally
        {
            releaseOldFolder.Set();
            await oldWork.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Null(warning);
        Assert.Equal([(oldRoot, "ABC-1"), (newRoot, "ABC-1")], calls);
    }

    [Fact]
    public async Task A_later_refresh_retries_failures_without_recreating_successful_folders()
    {
        const string root = @"C:\Tickets";
        var failureAttempts = 0;
        var calls = new List<string>();
        string? warning = null;
        var initializer = new TicketFolderInitializer((_, key) =>
        {
            calls.Add(key);
            if (key == "ABC-2" && failureAttempts++ == 0)
                throw new IOException("The folder was temporarily unavailable.");
        }, value => warning = value);

        await initializer.QueueAsync(root, ["ABC-1", "ABC-2"]);
        Assert.NotNull(warning);

        await initializer.QueueAsync(root, ["ABC-1", "ABC-2"]);
        Assert.Null(warning);

        Assert.Equal(1, calls.Count(key => key == "ABC-1"));
        Assert.Equal(2, calls.Count(key => key == "ABC-2"));
    }
}
