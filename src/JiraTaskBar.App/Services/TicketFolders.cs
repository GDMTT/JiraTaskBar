using System.IO;
using System.Text.RegularExpressions;

namespace JiraTaskBar.App.Services;

internal static partial class TicketFolders
{
    public static string NormalizeRoot(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        root = root.Trim().Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (!Path.IsPathFullyQualified(root) ||
            root.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            root.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("Enter a full path for the ticket folders.", nameof(root));

        return Path.GetFullPath(root);
    }

    public static string NormalizeExecutable(string path)
    {
        var executable = NormalizeRoot(path);
        if (Path.GetPathRoot(executable) is not { Length: 3 } drive || drive[1] != ':' ||
            executable.AsSpan(2).Contains(':') ||
            !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Enter the full path to a local .exe file.", nameof(path));

        return executable;
    }

    public static bool IsFolderError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    public static string EnsureFolder(string root, string issueKey)
    {
        // A Jira issue key is a single folder name. The key can come from the Jira server.
        if (!IsValidIssueKey(issueKey))
            throw new ArgumentException("The Jira ticket key cannot be used as a folder name.", nameof(issueKey));

        var folderPath = Path.Combine(NormalizeRoot(root), issueKey.ToUpperInvariant());
        return Directory.CreateDirectory(folderPath).FullName;
    }

    public static bool IsValidIssueKey(string key) => IssueKeyPattern().IsMatch(key.ToUpperInvariant());

    [GeneratedRegex(@"\A[A-Z][A-Z0-9_]*-[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex IssueKeyPattern();
}
