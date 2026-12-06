using System.Text.RegularExpressions;

namespace JiraTaskBar.App.Services;

internal static partial class TicketInput
{
    public const int MaxSearchLength = 128;

    public static string? ParseKey(string text) =>
        text.Length <= MaxSearchLength && KeyPattern().IsMatch(text) ? text.ToUpperInvariant() : null;

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]*-[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}
