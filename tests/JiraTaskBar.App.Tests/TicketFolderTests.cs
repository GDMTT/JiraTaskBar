using System.IO;
using JiraTaskBar.App.Services;

namespace JiraTaskBar.App.Tests;

public class TicketFolderTests
{
    [Fact]
    public void Canonical_ticket_folder_can_be_created_more_than_once()
    {
        var root = Path.Combine(Path.GetTempPath(), $"JiraTaskBar-{Guid.NewGuid():N}");
        var expected = Path.Combine(root, "HELP_DESK-123");
        try
        {
            Assert.Equal(expected, TicketFolders.EnsureFolder(root, "help_desk-123"));
            Assert.Equal(expected, TicketFolders.EnsureFolder(root, "HELP_DESK-123"));
            Assert.True(Directory.Exists(expected));
        }
        finally
        {
            if (Directory.Exists(expected)) Directory.Delete(expected);
            if (Directory.Exists(root)) Directory.Delete(root);
        }
    }

    [Theory]
    [InlineData(@"..\ABC-1")]
    [InlineData(@"C:\ABC-1")]
    [InlineData("ABC-1/another")]
    [InlineData("ABC-1\n")]
    [InlineData("ABC-1:more")]
    public void Invalid_ticket_keys_do_not_create_directories(string key)
    {
        var root = Path.Combine(Path.GetTempPath(), $"JiraTaskBar-{Guid.NewGuid():N}");
        Assert.Throws<ArgumentException>(() => TicketFolders.EnsureFolder(root, key));
        Assert.False(Directory.Exists(root));
    }

    [Theory]
    [InlineData("Code.exe")]
    [InlineData(@"C:\Tools\Code.cmd")]
    [InlineData(@"\\host\tools\Code.exe")]
    [InlineData(@"C:\Tools\Code.exe:alternate.exe")]
    public void App_launchers_require_a_full_local_executable_path(string path) =>
        Assert.Throws<ArgumentException>(() => TicketFolders.NormalizeExecutable(path));
}
