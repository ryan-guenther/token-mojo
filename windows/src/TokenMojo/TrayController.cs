using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using TokenMojo.Core;
using Forms = System.Windows.Forms;

namespace TokenMojo;

/// <summary>The notification-area icon: polls the bridge files and keeps the icon, flyout and pop-out current.</summary>
internal sealed class TrayController : IDisposable
{
    // The bridge replaces the file via rename, so poll rather than watch it.
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromMinutes(1);
    private const string NoDataMessage =
        "No bridge data yet. Enable the statusline bridge with install.sh, then start a Claude Code session.";

    private static readonly TimeSpan BalloonDuration = TimeSpan.FromSeconds(10);
    // Windows shows at most this much of a balloon's text.
    private const int BalloonTextLimit = 255;
    private const string LinkProblemTitle = "TokenMojo could not follow the link";

    private readonly string _windowsHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TokenMojo", "settings.json");
    private readonly string _sessionsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TokenMojo", "sessions.json");
    private readonly ClaudeDirLocator _locator;
    private readonly Forms.NotifyIcon _notifyIcon = new();
    private readonly Forms.ToolStripMenuItem _launchAtLogin = new("Launch at Login");
    private readonly DispatcherTimer _timer = new() { Interval = RefreshInterval };
    private readonly FlyoutWindow _flyout = new();
    private readonly WslDistros _wsl = new();
    private readonly LinkHandler _links;
    private PopOutWindow? _popOut;
    private LauncherWindow? _launcher;
    private SettingsWindow? _settingsWindow;
    private IReadOnlyList<ClaudeSource> _sources = [];
    private DateTimeOffset _lastDiscovery = DateTimeOffset.MinValue;
    private BridgeSnapshot? _latest;
    private IReadOnlyList<SnapshotSession>? _publishedSessions;
    private DateTimeOffset? _sessionsWrittenAt;
    private IReadOnlyDictionary<string, SeenStatus>? _alertBaseline;
    private string? _balloonSessionId;
    private bool _refreshing;

    public TrayController()
    {
        _locator = new ClaudeDirLocator(_windowsHome, _wsl, new WslAccounts(), Environment.GetEnvironmentVariable);
        _links = new LinkHandler(_settingsPath, _locator, _wsl, ShowLinkProblem);
        _flyout.PopOutRequested += (_, _) => ShowPopOut();
        _flyout.NewSessionRequested += (_, _) => ShowLauncher();
        _flyout.SettingsRequested += (_, _) => ShowSettings();

        _launchAtLogin.Click += (_, _) => StartupRegistration.Toggle();
        Forms.ContextMenuStrip menu = new();
        menu.Items.Add(new Forms.ToolStripMenuItem("Open Dashboard", null, (_, _) => _flyout.Toggle()) { Font = new System.Drawing.Font(menu.Font, System.Drawing.FontStyle.Bold) });
        menu.Items.Add(new Forms.ToolStripMenuItem("New Session…", null, (_, _) => ShowLauncher()));
        menu.Items.Add(new Forms.ToolStripMenuItem("Pop Out Window", null, (_, _) => ShowPopOut()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_launchAtLogin);
        menu.Items.Add(new Forms.ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Quit", null, (_, _) => Application.Current.Shutdown()));
        menu.Opening += (_, _) => _launchAtLogin.Checked = StartupRegistration.IsEnabled;

        _notifyIcon.ContextMenuStrip = menu;
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) _flyout.Toggle();
        };
        _notifyIcon.BalloonTipClicked += async (_, _) => await OnBalloonClickedAsync();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Render(null, DateTimeOffset.Now);
        _notifyIcon.Visible = true;
        TerminalProfileFragment.Ensure();

        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        _ = RefreshAsync();
        if (OpenPopOutAtStart()) ShowPopOut();
    }

    // An unreadable settings file is reported in the dashboard on the first refresh; here it only means no pop-out.
    private bool OpenPopOutAtStart()
    {
        try
        {
            return Settings.Load(_settingsPath).OpenPopOutAtStart;
        }
        catch (SettingsException)
        {
            return false;
        }
    }

    /// <summary>Follows a tokenmojo:// link; its problems are shown as a balloon. Call on the UI thread.</summary>
    public Task FollowLinkAsync(string link) => _links.HandleAsync(link);

    // A click on this balloon opens the dashboard, as one about no particular session does.
    private void ShowLinkProblem(string problem)
    {
        _balloonSessionId = null;
        string text = problem.Length > BalloonTextLimit ? problem[..(BalloonTextLimit - 1)] + "…" : problem;
        _notifyIcon.ShowBalloonTip((int)BalloonDuration.TotalMilliseconds, LinkProblemTitle, text, Forms.ToolTipIcon.Warning);
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _timer.Stop();
        // Hide first, or the icon lingers in the tray until the mouse passes over it.
        _notifyIcon.Visible = false;
        _notifyIcon.Icon?.Dispose();
        _notifyIcon.Dispose();
    }

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            // WSL shares are network paths, so read them off the UI thread.
            BridgeSnapshot snapshot = await Task.Run(() =>
            {
                BridgeSnapshot loaded = Load();
                PublishSessions(loaded);
                return loaded;
            });
            _latest = snapshot;
            Render(snapshot, DateTimeOffset.Now);
            RaiseAlerts(snapshot);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private BridgeSnapshot Load()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        if (now - _lastDiscovery >= DiscoveryInterval)
        {
            _sources = _locator.Locate();
            _lastDiscovery = now;
        }
        try
        {
            // Read every refresh, so fixing a broken file takes effect without a restart.
            Settings settings = Settings.Load(_settingsPath);
            LoadedState? current = SessionStore.LoadCurrent(_sources);
            bool skipped = false;
            IReadOnlyList<SessionSnapshot> sessions =
                current is null ? [] : SessionStore.LoadSessions(_sources, now, settings.SessionWindow, out skipped);
            return new BridgeSnapshot(current, sessions, null, settings, skipped);
        }
        catch (SettingsException e)
        {
            return new BridgeSnapshot(null, [], e.Message, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // The newest state file was replaced or its distro stopped mid-read; rediscover on the next tick.
            _lastDiscovery = DateTimeOffset.MinValue;
            Trace.TraceWarning("TokenMojo: cannot read bridge files: {0}", e.Message);
            return new BridgeSnapshot(null, [], e.Message, null);
        }
    }

    // Off the UI thread, one refresh at a time. A refresh that could not read everything leaves the last file alone, so
    // a reader never sees an open session vanish for one refresh; a failed write is retried on the next refresh.
    private void PublishSessions(BridgeSnapshot snapshot)
    {
        if (snapshot.Settings is null || snapshot.Skipped) return;
        DateTimeOffset now = DateTimeOffset.Now;
        IReadOnlyList<SnapshotSession> entries = SessionSnapshotFile.Entries(snapshot.Sessions, now);
        if (!SessionSnapshotFile.ShouldWrite(_publishedSessions, entries, _sessionsWrittenAt, now)) return;
        try
        {
            SessionSnapshotFile.Write(_sessionsPath, SessionSnapshotFile.Build(entries, now));
            _publishedSessions = entries;
            _sessionsWrittenAt = now;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("TokenMojo: cannot write {0}: {1}", _sessionsPath, e.Message);
        }
    }

    private void RaiseAlerts(BridgeSnapshot snapshot)
    {
        // Without data or settings there is nothing to compare, so keep the last baseline.
        if (snapshot.Current is null || snapshot.Settings is null) return;
        // The user is already looking at this session's window.
        IReadOnlyList<StatusAlert> alerts = StatusAlerts.Diff(_alertBaseline, snapshot.Sessions, snapshot.Settings.LongTurn)
            .Where(alert => !SessionControl.IsForeground(alert.SessionId))
            .ToList();
        _alertBaseline = StatusAlerts.Advance(
            _alertBaseline, snapshot.Sessions, DateTimeOffset.Now, snapshot.Settings.LongTurn, snapshot.Settings.SessionWindow);
        if (alerts.Count == 0) return;
        AlertBalloon balloon = StatusAlerts.Balloon(alerts);
        // A balloon listing several sessions leads to the first.
        _balloonSessionId = alerts[0].SessionId;
        _notifyIcon.ShowBalloonTip((int)BalloonDuration.TotalMilliseconds, balloon.Title, balloon.Text, Forms.ToolTipIcon.Info);
    }

    private async Task OnBalloonClickedAsync()
    {
        SessionSnapshot? session = _latest?.Sessions.FirstOrDefault(candidate => candidate.Id == _balloonSessionId);
        if (session is null)
            _flyout.Toggle();
        else
            await SessionControl.ActivateAsync(SessionTarget.From(session));
    }

    private void Render(BridgeSnapshot? snapshot, DateTimeOffset now)
    {
        System.Drawing.Icon? previous = _notifyIcon.Icon;
        if (snapshot?.Current is not { } current)
        {
            _notifyIcon.Icon = TrayIcon.Render(new GlanceGauge("", null), Theme.TaskbarUsesLightTheme, waitingCount: 0);
            _notifyIcon.Text = "TokenMojo: no bridge data yet";
            string message = snapshot?.Error ?? NoDataMessage;
            _flyout.View.ShowMessage(message);
            _popOut?.View.ShowMessage(message);
        }
        else
        {
            IReadOnlyList<GlanceGauge> gauges = Gauges.Glance(current.State, now);
            DashboardModel model = Dashboard.Build(current, snapshot.Sessions, now, _windowsHome, snapshot.Settings!);
            _notifyIcon.Icon = TrayIcon.Render(Gauges.Worst(gauges), Theme.TaskbarUsesLightTheme, model.WaitingCount);
            _notifyIcon.Text = Gauges.Summary(gauges, current.State, model.WaitingCount);
            _flyout.View.Show(model);
            _popOut?.View.Show(model);
        }
        previous?.Dispose();
    }

    private void ShowPopOut()
    {
        if (_popOut is null)
        {
            _popOut = new PopOutWindow();
            _popOut.View.NewSessionRequested += (_, _) => ShowLauncher();
            Render(_latest, DateTimeOffset.Now);
        }
        _popOut.ShowFront();
    }

    // One launcher at a time: asking again brings the open one forward. An open pop-out owns it, which keeps it
    // in front of the pop-out while that is on top. A minimized owner hides the windows it owns, so it is restored first.
    private void ShowLauncher()
    {
        if (_launcher is null)
        {
            _launcher = new LauncherWindow(_settingsPath, _locator, _wsl);
            _launcher.Closed += (_, _) => _launcher = null;
            _launcher.Show();
        }
        if (_popOut is { IsVisible: true, WindowState: not WindowState.Minimized } && _launcher.Owner is null) _launcher.Owner = _popOut;
        if (_launcher.Owner is { WindowState: WindowState.Minimized } owner)
            Native.ShowWindow(new WindowInteropHelper(owner).Handle, Native.ShowRestore);
        _launcher.Bring();
    }

    // One settings window at a time, like the launcher.
    private void ShowSettings()
    {
        if (_settingsWindow is null)
        {
            // Sources are found in the background; until the first discovery the list holds only what is configured.
            IReadOnlyList<ClaudeSource> sources = _sources;
            IReadOnlyList<string> running = sources.Select(source => source.Distro).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _settingsWindow = new SettingsWindow(
                _settingsPath, LaunchTargets.Targets(running, sources, sources.Any(source => source.Distro is null)));
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Saved += async (_, _) => await RefreshAsync();
            _settingsWindow.Show();
        }
        _settingsWindow.Bring();
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General) return;
        Theme.Apply(Application.Current.Resources);
        WindowChrome.Apply(_flyout, round: true);
        if (_popOut is not null) WindowChrome.Apply(_popOut, round: false);
        if (_launcher is not null) WindowChrome.Apply(_launcher, round: false);
        if (_settingsWindow is not null) WindowChrome.Apply(_settingsWindow, round: false);
        Render(_latest, DateTimeOffset.Now);
    }

    // Skipped: a source or session could not be read this time, so Sessions may be missing some that are still there.
    private sealed record BridgeSnapshot(
        LoadedState? Current, IReadOnlyList<SessionSnapshot> Sessions, string? Error, Settings? Settings, bool Skipped = false);
}
