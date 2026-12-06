using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JiraTaskBar.Core.Jira;
using JiraTaskBar.Core.Storage;

namespace JiraTaskBar.App.ViewModels;

public sealed partial class TicketViewModel : ObservableObject
{
    private static readonly Brush[] RankBrushes =
    [
        Frozen(0xE5, 0x48, 0x4D), // 1 – red
        Frozen(0xF5, 0x8A, 0x2E), // 2 – orange
        Frozen(0xE2, 0xB2, 0x03), // 3 – amber
        Frozen(0x35, 0x8C, 0xE8), // 4 – blue
        Frozen(0x6B, 0x9E, 0x78), // 5 – green
    ];
    private static readonly Brush NoPriorityBrush = Frozen(0x8C, 0x8C, 0x8C);

    private readonly Action<TicketViewModel> _toggle;
    private readonly Action<TicketViewModel> _open;
    private readonly Action<TicketViewModel> _comment;
    private readonly Action<TicketViewModel> _calendar;
    private readonly Func<TicketViewModel, TicketFolderApp?, Task>? _openFolder;
    private readonly Func<AppSettings> _settings;
    private readonly Func<bool> _canComment;

    public TicketViewModel(JiraIssue issue, Action<TicketViewModel> toggle, Action<TicketViewModel> open,
        Action<TicketViewModel> comment, Func<AppSettings>? settings = null, Func<bool>? canComment = null,
        Action<TicketViewModel>? calendar = null,
        Func<TicketViewModel, TicketFolderApp?, Task>? openFolder = null)
    {
        _issue = issue;
        _toggle = toggle;
        _open = open;
        _comment = comment;
        _calendar = calendar ?? (_ => { });
        _openFolder = openFolder;
        var defaults = new AppSettings();
        _settings = settings ?? (() => defaults);
        _canComment = canComment ?? (() => true);
    }

    public static JiraIssue Placeholder(string key) => new(key, "(not in the current ticket query)", null, string.Empty, string.Empty, string.Empty);

    public string Key => Issue.Key;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Key), nameof(Summary), nameof(PriorityLabel), nameof(PriorityBrush), nameof(MetaLine))]
    [NotifyPropertyChangedFor(nameof(PrimaryText), nameof(SubtitleText), nameof(HasSubtitle))]
    [NotifyPropertyChangedFor(nameof(TypeGlyph), nameof(TypeGlyphBrush), nameof(DueState), nameof(HasUrgency))]
    private JiraIssue _issue;

    /// <summary>The issue type's icon from Jira, once loaded; null shows <see cref="TypeGlyph"/> instead.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTypeIcon), nameof(ShowTypeGlyph))]
    private ImageSource? _typeIcon;

    public bool HasTypeIcon => TypeIcon is not null;

    public bool ShowTypeGlyph => TypeIcon is null;

    public Wpf.Ui.Controls.SymbolRegular TypeGlyph => Services.TypeGlyph.For(Issue.IssueType).Symbol;

    public Brush TypeGlyphBrush => Services.TypeGlyph.For(Issue.IssueType).Brush;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isStale;

    [ObservableProperty]
    private bool _isNew;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimerText))]
    private string _elapsedText = string.Empty;

    [ObservableProperty]
    private string? _groupLabel;

    public string Summary => Issue.Summary;
    public DueDateState DueState => DueDateProgress.CalculateUrgency(Issue, DateTimeOffset.UtcNow, TimeZoneInfo.Local);
    public bool HasUrgency => Issue.Sla is not null || (Issue.DueDate is { } due && due != DateOnly.MaxValue);
    public void RefreshDueDate() => OnPropertyChanged(nameof(DueState));

    public string PriorityLabel => Issue.Priority?.Name ?? "No priority";

    public Brush PriorityBrush =>
        Issue.Priority is { Rank: >= 1 } p && p.Rank <= RankBrushes.Length ? RankBrushes[p.Rank - 1] : NoPriorityBrush;

    public string MetaLine => string.Join(" · ",
        new[] { Issue.IssueType, PriorityLabel, Issue.Status }.Where(s => !string.IsNullOrWhiteSpace(s)));

    private bool ShowNumber => _settings().ShowTicketNumbersOnBar || !_settings().ShowTitlesOnBar;
    public string PrimaryText => ShowNumber ? Key : Summary;
    public string SubtitleText => ShowNumber && _settings().ShowTitlesOnBar ? Summary : string.Empty;
    public bool HasSubtitle => SubtitleText.Length > 0;
    public string TimerText => "● " + ElapsedText;
    public bool ShowPriorityIcon => _settings().ShowPriorityIconOnBar;
    public bool ShowTypeIcon => _settings().ShowTypeIconOnBar;

    public bool HasTicketFolder => _openFolder is not null && !string.IsNullOrWhiteSpace(_settings().TicketFolderRoot);
    public IReadOnlyList<TicketFolderAction> TicketFolderActions => (HasTicketFolder ? _settings().TicketFolderApps ?? [] : [])
        .OfType<TicketFolderApp>().Select(app => new TicketFolderAction(app.Name,
            new AsyncRelayCommand(() => OpenFolderAsync(app)))).ToArray();

    public bool HasTicketFolderApps => HasTicketFolder && _settings().TicketFolderApps?.OfType<TicketFolderApp>().Any() == true;

    public void RefreshDisplay()
    {
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(SubtitleText));
        OnPropertyChanged(nameof(HasSubtitle));
        OnPropertyChanged(nameof(ShowPriorityIcon));
        OnPropertyChanged(nameof(ShowTypeIcon));
        OnPropertyChanged(nameof(HasTicketFolder));
        OnPropertyChanged(nameof(TicketFolderActions));
        OnPropertyChanged(nameof(HasTicketFolderApps));
    }

    private Task OpenFolderAsync(TicketFolderApp? app) => _openFolder?.Invoke(this, app) ?? Task.CompletedTask;

    [RelayCommand]
    private Task OpenFolderInExplorerAsync() => OpenFolderAsync(null);

    [RelayCommand]
    private void Toggle() => _toggle(this);

    [RelayCommand]
    private void OpenInBrowser() => _open(this);

    [RelayCommand(CanExecute = nameof(CanComment))]
    private void Comment() => _comment(this);

    [RelayCommand(CanExecute = nameof(CanComment))]
    private void Calendar() => _calendar(this);

    private bool CanComment() => _canComment();

    public void RefreshConnectionState()
    {
        CommentCommand.NotifyCanExecuteChanged();
        CalendarCommand.NotifyCanExecuteChanged();
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed record TicketFolderAction(string Name, IAsyncRelayCommand Command);
