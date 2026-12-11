using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace JiraTaskBar.App.Interop;

/// <summary>Lets a second launch ask the running process to show its bar.</summary>
internal sealed class LaunchActivation : IDisposable
{
    private const string WindowName = "JiraTaskBar.LaunchActivation";
    private const int ShowBarMessage = 0x8001; // WM_APP + 1, private to this window
    private const uint AbortIfHung = 0x0002;
    private static readonly IntPtr MessageOnlyWindow = new(-3);
    private readonly HwndSource _source;
    private readonly Action _showBar;

    public LaunchActivation(Action showBar)
    {
        _showBar = showBar;
        var parameters = new HwndSourceParameters(WindowName) { ParentWindow = MessageOnlyWindow, WindowStyle = 0 };
        _source = new HwndSource(parameters);
        _source.AddHook(OnMessage);
    }

    public static bool TryShowRunningBar()
    {
        var window = FindWindowEx(MessageOnlyWindow, IntPtr.Zero, null, WindowName);
        return window != IntPtr.Zero && SendMessageTimeout(window, ShowBarMessage, IntPtr.Zero, IntPtr.Zero,
            AbortIfHung, 1500, out var result) != IntPtr.Zero && result == new IntPtr(1);
    }

    private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != ShowBarMessage) return IntPtr.Zero;
        _ = _source.Dispatcher.InvokeAsync(_showBar, DispatcherPriority.Normal);
        handled = true;
        return new IntPtr(1);
    }

    public void Dispose() => _source.Dispose();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? className, string windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeoutMs, out IntPtr result);
}
