using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Screengrabber;

public partial class App : Application
{
    private const int CaptureHotkeyId = 1;
    private const int ShareHotkeyId = 2;
    private const int CopyImageHotkeyId = 3;
    private const int DropHotkeyId = 4;
    private const int CopyPathHotkeyId = 5;
    private const int OpenFolderHotkeyId = 6;
    private const int TestHotkeyId = 99;

    private Mutex? _singleInstance;
    private EventWaitHandle? _showSettingsSignal;
    private EventWaitHandle? _quitSignal;
    private HotkeyManager? _hotkeys;
    private TrayIcon? _tray;
    private SnipSession? _session;
    private PostCapturePanel? _panel;
    private SharePickerWindow? _picker;
    private SettingsWindow? _settingsWindow;
    private DropGuideWindow? _dropGuide;
    private Settings _settings = new();
    private UpdateInfo? _update;
    private bool _installingUpdate;
    private DispatcherTimer? _updateTimer;

    /// <summary>A snip is about to start (waiting for the panel or tray menu to disappear first).</summary>
    private bool _startingSnip;
    /// <summary>Counts shots, so that with several saving at once only the newest gets a panel.</summary>
    private int _lastShot;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Diagnostics: log what app detection finds, then exit.
        if (Array.IndexOf(e.Args, "--list-apps") >= 0)
        {
            ListAppsAndExit();
            return;
        }

        // Launching again (e.g. from the Start menu) while running opens Settings in the running copy;
        // "--quit" (used by the installer and uninstaller) closes it instead.
        bool quit = Array.IndexOf(e.Args, "--quit") >= 0;
        _showSettingsSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Screengrabber.ShowSettings");
        _quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Screengrabber.Quit");
        _singleInstance = new Mutex(true, @"Local\Screengrabber.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance || quit)
        {
            if (!isFirstInstance)
                (quit ? _quitSignal : _showSettingsSignal).Set();
            Shutdown();
            return;
        }
        ThreadPool.RegisterWaitForSingleObject(_showSettingsSignal,
            (_, _) => Dispatcher.BeginInvoke(OpenSettings), null, Timeout.Infinite, executeOnlyOnce: false);
        ThreadPool.RegisterWaitForSingleObject(_quitSignal,
            (_, _) => Dispatcher.BeginInvoke(Shutdown), null, Timeout.Infinite, executeOnlyOnce: true);

        DispatcherUnhandledException += OnUnhandledException;
        _settings = Settings.Load(Log.Error);

        _tray = new TrayIcon();
        _tray.SetHotkey(_settings.CaptureHotkey);
        _tray.SnipRequested += (_, _) =>
        {
            if (_session == null)
                StartSnip(TimeSpan.FromMilliseconds(200)); // let the tray menu fade out first
        };
        _tray.OpenFolderRequested += (_, _) => ScreenshotStore.OpenFolder(_settings.ResolvedSaveFolder);
        _tray.SettingsRequested += (_, _) => OpenSettings();
        _tray.PauseToggled += (_, _) => RegisterCaptureHotkey();
        _tray.QuitRequested += (_, _) => Shutdown();
        _tray.CheckForUpdatesRequested += (_, _) => CheckForUpdates(manual: true);
        _tray.InstallUpdateRequested += (_, _) => InstallUpdate();

        _hotkeys = new HotkeyManager();
        RegisterCaptureHotkey();
        ApplyStartWithWindows();
        StartUpdateChecks();

        if (_settings.IsFirstRun)
            ShowWelcome();
        else if (Array.IndexOf(e.Args, "--updated") >= 0)
            _tray.ShowInfo("Screengrabber updated", $"You're now on version {UpdateChecker.CurrentVersion}.");
        else if (Array.IndexOf(e.Args, "--settings") >= 0)
            OpenSettings();
        else if (Array.IndexOf(e.Args, StartupRegistration.StartupArg) < 0)
            _tray.ShowInfo("Screengrabber is running", $"Press {_settings.CaptureHotkey.DisplayText} to take a screenshot.");

        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            try
            {
                SnipSession.WarmUp(_settings.CaptureHotkey);
            }
            catch (Exception ex)
            {
                Log.Error(ex);
            }
            MemoryTrim.Schedule();
        });
    }

    /// <summary>Checks GitHub for a newer release about a minute after startup, then once a day.</summary>
    private void StartUpdateChecks()
    {
        TimeSpan firstCheck = TimeSpan.FromMinutes(1);
#if DEBUG
        // Development builds only check when pretending to be an older version (see UpdateChecker).
        if (Environment.GetEnvironmentVariable("SG_PRETEND_VERSION") == null)
            return;
        firstCheck = TimeSpan.FromSeconds(5);
#endif
        _updateTimer = new DispatcherTimer { Interval = firstCheck };
        _updateTimer.Tick += (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(24);
            if (_settings.CheckForUpdates)
                CheckForUpdates(manual: false);
        };
        _updateTimer.Start();
    }

    /// <param name="manual">From the tray menu: also report "up to date" and errors.</param>
    private async void CheckForUpdates(bool manual)
    {
        try
        {
            UpdateInfo? update = await UpdateChecker.CheckAsync();
            if (update == null)
            {
                if (manual)
                    _tray?.ShowInfo("Screengrabber is up to date", $"You have the latest version ({UpdateChecker.CurrentVersion}).");
                return;
            }
            // Notify once per new version; the tray menu item stays until it's installed.
            bool isNew = _update?.Version != update.Version;
            _update = update;
            Log.Info($"Update available: {update.Version}");
            _tray?.ShowUpdate(update.Version, notify: manual || isNew);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            if (manual)
                _tray?.ShowError("Couldn't check for updates", ex.Message);
        }
    }

    private async void InstallUpdate()
    {
        if (_update == null || _installingUpdate)
            return;
        _installingUpdate = true;
        try
        {
            _tray?.ShowInfo("Downloading update", $"Screengrabber {_update.Version}…");
            string setup = await UpdateChecker.DownloadAsync(_update);
            Log.Info($"Update: running {setup}");
            // The installer closes this app (--quit), upgrades it and starts it again.
            UpdateChecker.RunInstaller(setup);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _tray?.ShowError("Couldn't install the update", $"{ex.Message} You can download it from {UpdateChecker.ReleasesPage}.");
        }
        finally
        {
            _installingUpdate = false;
        }
    }

    private void ShowWelcome()
    {
        var welcome = new WelcomeWindow(_settings);
        welcome.Finished += (_, choice) =>
        {
            _settings.ShareTargets = choice.Targets;
            _settings.StartWithWindows = choice.StartWithWindows;
            try
            {
                _settings.Save();
            }
            catch (Exception ex)
            {
                Log.Error(ex);
            }
            ApplyStartWithWindows();
            _tray?.ShowInfo("Screengrabber is ready", $"Press {_settings.CaptureHotkey.DisplayText} to take a screenshot.");
            MemoryTrim.Schedule();
        };
        welcome.Show();
        welcome.Activate();
    }

    private async void ListAppsAndExit()
    {
        var apps = await InstalledApps.ListAsync();
        Log.Info($"--list-apps: {apps.Count} apps");
        foreach (var app in InstalledApps.Suggested(apps))
        {
            ShareTarget t = InstalledApps.ToShareTarget(app);
            Log.Info($"  suggested: {t.Label} | launch={t.Launch} | process={t.FocusProcess ?? "(unknown)"} | keys={t.KeysAfterOpening}");
        }
        Shutdown();
    }

    /// <summary>
    /// (Re)registers the capture hotkey, unless hotkeys are paused or the settings window is open
    /// (it needs the keys to record new hotkeys).
    /// </summary>
    private void RegisterCaptureHotkey()
    {
        if (_hotkeys == null)
            return;
        _hotkeys.Unregister(CaptureHotkeyId);
        if (_tray?.Paused == true || _settingsWindow != null)
            return;

        Hotkey hotkey = _settings.CaptureHotkey;
        if (!_hotkeys.Register(CaptureHotkeyId, hotkey.Win32Modifiers, hotkey.VirtualKey, OnCaptureHotkey))
        {
            _tray?.ShowError("Hotkey unavailable",
                $"{hotkey.DisplayText} is already in use by another app. Pick another in Settings, or click the tray icon to snip.");
        }
    }

    /// <summary>True if no other app owns this combination right now.</summary>
    private bool IsHotkeyAvailable(Hotkey hotkey)
    {
        if (_hotkeys == null || !_hotkeys.Register(TestHotkeyId, hotkey.Win32Modifiers, hotkey.VirtualKey, () => { }))
            return false;
        _hotkeys.Unregister(TestHotkeyId);
        return true;
    }

    /// <summary>Registers or removes the sign-in task in the background (it runs schtasks.exe).</summary>
    private void ApplyStartWithWindows()
    {
        bool enabled = _settings.StartWithWindows;
        Task.Run(() =>
        {
            try
            {
                StartupRegistration.Apply(enabled);
            }
            catch (Exception ex)
            {
                Log.Error(ex);
            }
        });
    }

    private void OpenSettings()
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }

        _picker?.Close();
        _panel?.Close();
        _dropGuide?.Close();

        var window = new SettingsWindow(_settings, IsHotkeyAvailable);
        window.Saved += (_, saved) =>
        {
            _settings = saved;
            try
            {
                _settings.Save();
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                _tray?.ShowError("Couldn't save settings", ex.Message);
            }
            _tray?.SetHotkey(_settings.CaptureHotkey);
            ApplyStartWithWindows();
        };
        window.Closed += (_, _) =>
        {
            _settingsWindow = null;
            RegisterCaptureHotkey();
            MemoryTrim.Schedule();
        };

        // Hotkeys are off while the window is open, so pressing the current ones can record them.
        _settingsWindow = window;
        RegisterCaptureHotkey();
        window.Show();
        window.Activate();
    }

    /// <summary>
    /// The capture hotkey only ever captures: it starts a snip, or during one grabs the whole screen. That holds
    /// while the last shot is still saving or its panel is up, so shots can be taken in quick succession.
    /// </summary>
    private void OnCaptureHotkey()
    {
        if (_session != null)
            _session.CaptureWholeScreen();
        else
            StartSnip(TimeSpan.Zero);
    }

    private async void StartSnip(TimeSpan delay)
    {
        if (_startingSnip)
            return;
        _startingSnip = true;
        try
        {
            await ClearScreen(delay);
            MemoryTrim.Cancel();
            _session = SnipSession.Start(_settings.CaptureHotkey);
            _session.Finished += OnSessionFinished;
        }
        finally
        {
            _startingSnip = false;
        }
    }

    /// <summary>Closes our own windows and waits until they're off the screen, so they aren't in the screenshot.</summary>
    private async Task ClearScreen(TimeSpan delay)
    {
        _picker?.Close();
        _dropGuide?.Close();
        if (_panel != null)
        {
            _panel.Close();
            // Give the compositor a moment to remove the panel so it isn't in the frozen screenshot.
            delay = TimeSpan.FromMilliseconds(Math.Max(delay.TotalMilliseconds, 60));
        }
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay);
    }

    private async void OnSessionFinished(object? sender, Bitmap? shot)
    {
        _session = null;
        if (shot == null)
        {
            MemoryTrim.Schedule();
            return;
        }

        // The panel goes on the monitor where the snip happened, which is where the cursor still is.
        Rectangle workArea = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
        string folder = _settings.ResolvedSaveFolder;
        int shotNumber = ++_lastShot;
        try
        {
            int width = shot.Width;
            byte[] png;
            string path;
            using (shot)
                png = await Task.Run(() => ScreenshotStore.EncodePng(shot));
            path = await Task.Run(() => ScreenshotStore.Save(png, folder));

            // Already on to the next shot? Then this one's panel would only get in the way (or in the picture).
            if (shotNumber == _lastShot && _session == null && !_startingSnip)
                ShowPanel(path, png, width, workArea);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _tray?.ShowError("Couldn't save screenshot", ex.Message);
        }
    }

    private void ShowPanel(string path, byte[] png, int imageWidth, Rectangle workArea)
    {
        _panel?.Close();
        var panel = new PostCapturePanel(path, png, imageWidth, workArea, _settings.PanelTimeout,
            _settings.OpenFolderHotkey, _settings.CopyPathHotkey, _settings.CopyImageHotkey, _settings.ShareHotkey);
        panel.OpenFolderRequested += (_, _) => OpenFolder(panel);
        panel.CopyPathRequested += (_, _) => CopyPath(panel);
        panel.CopyImageRequested += (_, _) => CopyImage(panel);
        panel.ShareRequested += (_, _) => OpenSharePicker();
        panel.Closed += (_, _) =>
        {
            if (_panel != panel)
                return;
            _panel = null;
            _hotkeys?.Unregister(OpenFolderHotkeyId);
            _hotkeys?.Unregister(CopyPathHotkeyId);
            _hotkeys?.Unregister(CopyImageHotkeyId);
            _hotkeys?.Unregister(ShareHotkeyId);
            MemoryTrim.Schedule();
        };
        _panel = panel;
        panel.ShowInCorner();

        // These hotkeys are only ours while the panel is up, so e.g. Ctrl+1 keeps working everywhere else.
        // If another app owns one, the panel's buttons still work.
        if (_tray?.Paused != true && _hotkeys != null)
        {
            RegisterPanelHotkey(OpenFolderHotkeyId, _settings.OpenFolderHotkey, () => OpenFolder(panel));
            RegisterPanelHotkey(CopyPathHotkeyId, _settings.CopyPathHotkey, () => CopyPath(panel));
            RegisterPanelHotkey(CopyImageHotkeyId, _settings.CopyImageHotkey, () => CopyImage(panel));
            RegisterPanelHotkey(ShareHotkeyId, _settings.ShareHotkey, OpenSharePicker);

            void RegisterPanelHotkey(int id, Hotkey key, Action action) =>
                _hotkeys.Register(id, key.Win32Modifiers, key.VirtualKey, action);
        }
    }

    private void OpenSharePicker()
    {
        if (_panel == null || _picker != null)
            return;

        // Re-read share targets so hand edits to settings.json apply without a restart.
        var targets = Settings.Load(Log.Error, writeBack: false).ShareTargets;
        var picker = new SharePickerWindow(_panel.ImagePath, targets, _panel.WorkArea, BeginPointerDrop);
        picker.ShareFailed += (_, ex) =>
        {
            Log.Error(ex);
            _tray?.ShowError("Couldn't share screenshot", ex.Message);
        };
        picker.Closed += (_, _) =>
        {
            if (_picker == picker)
                _picker = null;
            MemoryTrim.Schedule();
        };
        _picker = picker;

        // The picker takes over from the panel.
        _panel.Close();
        picker.ShowCentered();
    }

    /// <summary>
    /// Point-and-drop: the app is in front; wait while the user picks the chat, channel, thread or email,
    /// then drop the file wherever they point when they press the share hotkey again.
    /// </summary>
    /// <param name="targetWindow">The app's window, or zero if it couldn't be identified.</param>
    private void BeginPointerDrop(ShareTarget target, string imagePath, IntPtr targetWindow)
    {
        _dropGuide?.Close();
        Hotkey key = _settings.ShareHotkey;
        var screen = targetWindow != IntPtr.Zero ? Forms.Screen.FromHandle(targetWindow) : Forms.Screen.FromPoint(Forms.Cursor.Position);
        string instruction = target.Method == ShareMethod.Email
            ? "Find the new email that just opened (your mail app couldn't attach the file itself)."
            : $"In {target.Label}, open the chat, channel or thread it should go to.";
        var guide = new DropGuideWindow($"Share to {target.Label}", instruction, key, screen.WorkingArea);
        guide.Closed += (_, _) =>
        {
            if (_dropGuide != guide)
                return;
            _dropGuide = null;
            _hotkeys?.Unregister(DropHotkeyId);
            MemoryTrim.Schedule();
        };
        _dropGuide = guide;
        guide.ShowAtTop();

        // Run the drop after the hotkey message is handled: a drag's modal loop shouldn't start inside a window procedure.
        if (_hotkeys?.Register(DropHotkeyId, key.Win32Modifiers, key.VirtualKey,
                () => Dispatcher.BeginInvoke(() => DropAtPointer(target, imagePath, guide))) != true)
            guide.ShowProblem($"{key.DisplayText} is in use by another app. Drag the panel's thumbnail in instead.");
    }

    private async void DropAtPointer(ShareTarget target, string imagePath, DropGuideWindow guide)
    {
        System.Drawing.Point point = Forms.Cursor.Position;
        IntPtr window = AppWindows.RootWindowAt(point);
        bool wrongApp = target.FocusProcess != null &&
            !string.Equals(AppWindows.ProcessNameOf(window), target.FocusProcess, StringComparison.OrdinalIgnoreCase);
        if (window == IntPtr.Zero || AppWindows.IsOurs(window) || wrongApp)
        {
            guide.ShowProblem($"The pointer isn't over {target.Label}. Point at where it should go, then press {_settings.ShareHotkey.DisplayText}.");
            return;
        }

        // Ignore repeat presses while this drop is running.
        _hotkeys?.Unregister(DropHotkeyId);
        guide.Hide();
        bool dropped;
        try
        {
            dropped = await FileDropper.DropAt(imagePath, point.X, point.Y);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            dropped = false;
        }
        guide.Close();

        if (dropped)
            AppWindows.BringToFront(window);
        else
            _tray?.ShowError("Couldn't drop the screenshot", $"{target.Label} didn't accept it there. Drag the panel's thumbnail in instead.");
    }

    private void OpenFolder(PostCapturePanel panel)
    {
        ScreenshotStore.OpenFolder(Path.GetDirectoryName(panel.ImagePath)!, panel.ImagePath);
        panel.MarkFolderOpened();
    }

    private void CopyPath(PostCapturePanel panel)
    {
        if (TryClipboard(() => ClipboardHelper.SetText(panel.ImagePath)))
            panel.MarkPathCopied();
    }

    private void CopyImage(PostCapturePanel panel)
    {
        if (TryClipboard(() => ClipboardHelper.SetImageFromFile(panel.ImagePath)))
            panel.MarkImageCopied();
    }

    private bool TryClipboard(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            // Clipboard locked by another app even after retries. The file is still saved.
            Log.Error(ex);
            _tray?.ShowError("Clipboard busy", "Couldn't copy to the clipboard. The screenshot is still saved.");
            return false;
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // A tray app shouldn't die silently: log it, reset any half-finished snip, keep running.
        Log.Error(e.Exception);
        e.Handled = true;
        try { _session?.Cancel(); } catch { }
        _session = null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _session?.Cancel();
        _picker?.Close();
        _dropGuide?.Close();
        _panel?.Close();
        _settingsWindow?.Close();
        _hotkeys?.Dispose();
        _tray?.Dispose();
        _singleInstance?.Dispose();
        _showSettingsSignal?.Dispose();
        _quitSignal?.Dispose();
        base.OnExit(e);
    }
}
