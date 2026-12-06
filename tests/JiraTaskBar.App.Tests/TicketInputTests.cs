using System.Windows;
using JiraTaskBar.App.Views;

namespace JiraTaskBar.App.Tests;

public class TicketInputTests
{
    [Theory]
    [InlineData(DragDropEffects.Copy | DragDropEffects.Link, DragDropEffects.Copy)]
    [InlineData(DragDropEffects.Link | DragDropEffects.Move, DragDropEffects.Link)]
    [InlineData(DragDropEffects.Move, DragDropEffects.None)]
    [InlineData(DragDropEffects.None, DragDropEffects.None)]
    public void Negotiates_only_copy_or_link_for_ticket_drops(DragDropEffects allowed, DragDropEffects expected) =>
        Assert.Equal(expected, BarWindow.ReadDropEffect(allowed));
}
