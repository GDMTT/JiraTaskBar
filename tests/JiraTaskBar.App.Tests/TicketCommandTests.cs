using JiraTaskBar.App.ViewModels;
using JiraTaskBar.Core.Jira;
using JiraTaskBar.Core.Storage;

namespace JiraTaskBar.App.Tests;

public class TicketCommandTests
{
    private static readonly JiraIssue Issue = new(
        "ABC-1", "Test", null, "Open", "software", "Task");

    [Fact]
    public async Task Ticket_folder_menu_invokes_explorer_or_the_selected_app()
    {
        var settings = new AppSettings();
        var editor = new TicketFolderApp("Editor", @"C:\Tools\Editor.exe");
        var opened = new List<TicketFolderApp?>();
        var ticket = new TicketViewModel(Issue, _ => { }, _ => { }, _ => { },
            settings: () => settings,
            openFolder: (item, app) =>
            {
                Assert.Same(Issue, item.Issue);
                opened.Add(app);
                return Task.CompletedTask;
            });
        Assert.False(ticket.HasTicketFolder);
        Assert.Empty(ticket.TicketFolderActions);

        settings.TicketFolderRoot = @"C:\Tickets";
        settings.TicketFolderApps = [editor];
        ticket.RefreshDisplay();

        Assert.True(ticket.HasTicketFolder);
        Assert.True(ticket.HasTicketFolderApps);
        await ticket.OpenFolderInExplorerCommand.ExecuteAsync(null);
        var action = Assert.Single(ticket.TicketFolderActions);
        Assert.Equal(editor.Name, action.Name);
        await action.Command.ExecuteAsync(null);

        Assert.Equal(new TicketFolderApp?[] { null, editor }, opened);
    }

    [Fact]
    public void Comment_command_tracks_connection_availability()
    {
        var connected = false;
        var invoked = false;
        var ticket = new TicketViewModel(Issue, _ => { }, _ => { }, _ => invoked = true,
            canComment: () => connected);

        Assert.False(ticket.CommentCommand.CanExecute(null));
        Assert.False(ticket.CalendarCommand.CanExecute(null));
        Assert.False(invoked);

        connected = true;
        ticket.RefreshConnectionState();

        Assert.True(ticket.CommentCommand.CanExecute(null));
        Assert.True(ticket.CalendarCommand.CanExecute(null));
        ticket.CommentCommand.Execute(null);
        Assert.True(invoked);
    }
}
