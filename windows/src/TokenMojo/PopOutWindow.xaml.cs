using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;

namespace TokenMojo;

/// <summary>
/// The dashboard window, the Mac app's floating panel. It stays on top unless turned off in its title bar menu,
/// and never while maximized: it then fills the monitor, and would hide the windows opened there, such as a new session.
/// </summary>
public partial class PopOutWindow : Window
{
    // Sent once a move or resize by the user ends, by mouse or keyboard.
    private const int ExitSizeMove = 0x0232;
    private const int SystemCommand = 0x0112;

    // Our item in the title bar menu: below 0xF000, the system's own commands, and a multiple of 16, since
    // Windows uses the low four bits of a system command itself.
    private const uint OnTopCommand = 0x0010;
    private const uint CloseCommand = 0xF060;
    private const uint ByCommand = 0x0000;
    private const uint Separator = 0x0800;
    private const uint Checked = 0x0008;
    private const uint Unchecked = 0x0000;

    // The session rows a resized pop-out always has room for.
    private const int MinimumSessionRows = 3;

    private readonly IntPtr _handle;
    private bool _onTop;

    public PopOutWindow()
    {
        InitializeComponent();
        WindowChrome.Apply(this, round: false);
        _handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_handle).AddHook(OnMessage);
        LayoutUpdated += KeepMinimumSize;
        StateChanged += (_, _) => ApplyOnTop();
        PopOutPlacement.Placement placement = PopOutPlacement.Load();
        AddOnTopMenuItem(placement.OnTop);
        if (placement.Position is not { } position) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Native.SetWindowPos(_handle, IntPtr.Zero, position.X, position.Y, 0, 0, Native.NoSizeNoZOrderNoActivate);
        if (placement.HasSize)
        {
            SizeToContent = SizeToContent.Manual;
            Width = placement.Width;
            Height = placement.Height;
        }
    }

    public DashboardView View => Dashboard;

    public void ShowFront()
    {
        Show();
        Activate();
    }

    // Closing only hides it, so the next Pop Out reopens it where it was. Windows it owns, such as the launcher,
    // are let go first, so they stay open on their own.
    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        foreach (Window owned in OwnedWindows.Cast<Window>().ToList()) owned.Owner = null;
        Hide();
    }

    // "Always on top" goes above Close in the title bar menu, between separators.
    private void AddOnTopMenuItem(bool onTop)
    {
        _onTop = onTop;
        IntPtr menu = Native.GetSystemMenu(_handle, revert: false);
        Native.InsertMenu(menu, CloseCommand, ByCommand | (onTop ? Checked : Unchecked), OnTopCommand, "Always on top");
        Native.InsertMenu(menu, CloseCommand, ByCommand | Separator, 0, null);
        ApplyOnTop();
    }

    private void ToggleOnTop()
    {
        _onTop = !_onTop;
        Native.CheckMenuItem(Native.GetSystemMenu(_handle, revert: false), OnTopCommand, ByCommand | (_onTop ? Checked : Unchecked));
        ApplyOnTop();
        SavePlacement();
    }

    private void ApplyOnTop() => Topmost = _onTop && WindowState != WindowState.Maximized;

    // The window fits its content until the user first resizes it, which turns SizeToContent off; from then on
    // the dashboard fills it, down to a minimum recomputed after every layout, since the rings and the context bar
    // come and go with the data. The window frame is whatever the window has beyond the dashboard.
    private void KeepMinimumSize(object? sender, EventArgs e)
    {
        if (SizeToContent != SizeToContent.Manual) return;
        Dashboard.FillWindow();
        if (Dashboard.MinimumSize(MinimumSessionRows) is not { } content) return;
        MinWidth = content.Width + ActualWidth - Dashboard.ActualWidth;
        MinHeight = content.Height + ActualHeight - Dashboard.ActualHeight;
    }

    // Saved when a move or resize ends or "Always on top" changes, not on close: closing only hides it, and a pop-out left open
    // until Quit or signing out must keep where it was moved.
    private IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == ExitSizeMove) SavePlacement();
        if (message == SystemCommand && ((uint)wParam & 0xFFF0) == OnTopCommand)
        {
            ToggleOnTop();
            handled = true;
        }
        return IntPtr.Zero;
    }

    // A size is saved only once the user has resized it, so a pop-out that was only moved keeps fitting its content.
    // A maximized or minimized pop-out keeps the saved position and size: its own would reopen it covering the monitor.
    private void SavePlacement()
    {
        bool sized = SizeToContent == SizeToContent.Manual;
        try
        {
            PopOutPlacement.Save(WindowState == WindowState.Normal
                ? new(Native.TopLeft(_handle), sized ? ActualWidth : 0, sized ? ActualHeight : 0, _onTop)
                : PopOutPlacement.Load() with { OnTop = _onTop });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("TokenMojo: cannot save the pop-out placement: {0}", e.Message);
        }
    }
}
