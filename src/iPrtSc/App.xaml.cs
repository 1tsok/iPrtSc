using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace iPrtSc;

public partial class App : Application
{
    private Forms.NotifyIcon _tray = null!;
    private HotkeyManager _hotkey = null!;
    private AppSettings _settings = null!;
    private OverlayWindow? _overlay;
    private TrayMenuWindow? _trayMenu;
    private HistoryFlyout? _historyFlyout;
    private Mutex? _singleInstance;
    private UpdateService _updates = null!;
    private DispatcherTimer? _updateTimer;
    private string? _updateNotified;   // version a balloon was already shown for

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Global exception logging.
        DispatcherUnhandledException += (_, args) =>
        {
            Logger.Log("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Logger.Log("AppDomain.UnhandledException: " + args.ExceptionObject);

        // Single instance.
        _singleInstance = new Mutex(initiallyOwned: true, "iPrtSc.SingleInstance", out bool isNew);
        if (!isNew)
        {
            Logger.Log("Another instance is already running. Exiting.");
            Shutdown();
            return;
        }

        Logger.RotateIfLarge();
        Logger.Log("=== iPrtSc starting ===");
        Logger.LogEnvironment(UpdateService.Current.ToString());

        try
        {
            _settings = SettingsStore.Load();
            if (_settings.UiLanguage is null)
            {
                // First run with this setting: follow the installer's language, else Windows.
                _settings.UiLanguage = Localization.ReadInstallerLanguage() ?? "";
                SettingsStore.Save(_settings);
            }
            Localization.Apply(_settings.UiLanguage);
            Logger.Log($"Settings loaded. Hotkey={_settings.HotkeyDisplay}");
            AutoStart.Apply(_settings.AutoStart);

            // An update downloaded last time installs now, before anything is on screen; the
            // setup brings iPrtSc back when it's done.
            if (UpdateService.InstallPendingAtStart(_settings))
            {
                Logger.Log("Exiting for the update.");
                _singleInstance.ReleaseMutex();
                Shutdown();
                return;
            }

            SetupTray();
            SyncPrintScreenOverride();
            SetupHotkey();

            _updates = new UpdateService(() => _settings);
            _updates.Changed += OnUpdateChanged;
            _ = _updates.CheckAsync();
            // Re-check periodically so a long-running session still notices new releases.
            _updateTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromHours(6)
            };
            _updateTimer.Tick += (_, _) => _ = _updates.CheckAsync();
            _updateTimer.Start();
            Task.Run(() => HistoryService.Prune(_settings.HistoryRetentionDays));
            // Load the recording support now, so neither the first capture nor the tray menu waits for it.
            Task.Run(Recording.ScreenRecorder.IsSupported);
            // Same for the overlay itself, once startup has settled (it needs the UI thread).
            Dispatcher.InvokeAsync(PrepareOverlay, DispatcherPriority.ApplicationIdle);
            Logger.Log("Startup complete.");
        }
        catch (Exception ex)
        {
            Logger.Log("OnStartup", ex);
        }
    }

    private void SetupHotkey()
    {
        _hotkey = new HotkeyManager();
        _hotkey.CapturePressed += OnHotkeyPressed;
        _hotkey.HistoryPressed += OnHistoryHotkeyPressed;
        _hotkey.QuickCopyPressed += OnQuickCopyHotkeyPressed;
        _hotkey.FullScreenPressed += OnFullScreenHotkeyPressed;
        _hotkey.RecordPressed += OnRecordHotkeyPressed;

        bool ok = _hotkey.RegisterCapture(_settings);
        Logger.Log($"RegisterHotKey({_settings.HotkeyDisplay}) => {ok}");
        if (!ok)
            WarnHotkeyFailed(_settings.HotkeyDisplay);

        bool histOk = _hotkey.RegisterHistory(_settings);
        Logger.Log($"RegisterHistoryHotKey({_settings.HistoryHotkeyDisplay}) => {histOk}");
        if (!histOk)
            WarnHotkeyFailed(_settings.HistoryHotkeyDisplay);

        bool quickOk = _hotkey.RegisterQuickCopy(_settings);
        Logger.Log($"RegisterQuickCopyHotKey({_settings.QuickCopyHotkeyDisplay}) => {quickOk}");
        if (!quickOk)
            WarnHotkeyFailed(_settings.QuickCopyHotkeyDisplay);

        bool fullOk = _hotkey.RegisterFullScreen(_settings);
        Logger.Log($"RegisterFullScreenHotKey({_settings.FullScreenHotkeyDisplay}) => {fullOk}");
        if (!fullOk)
            WarnHotkeyFailed(_settings.FullScreenHotkeyDisplay);

        bool recOk = _hotkey.RegisterRecord(_settings);
        Logger.Log($"RegisterRecordHotKey({_settings.RecordHotkeyDisplay}) => {recOk}");
        if (!recOk)
            WarnHotkeyFailed(_settings.RecordHotkeyDisplay);
    }

    private void WarnHotkeyFailed(string display) =>
        _tray.ShowBalloonTip(3500, "iPrtSc",
            string.Format(Strings.Balloon_HotkeyFailed, display),
            Forms.ToolTipIcon.Warning);

    private void OnRecordHotkeyPressed()
    {
        Logger.Log("Record hotkey pressed.");
        BeginCapture(record: true, quickRecord: true);   // "quick video", like quick copy
    }

    private void OnHotkeyPressed()
    {
        Logger.Log("Hotkey pressed.");
        BeginCapture();
    }

    private void OnHistoryHotkeyPressed()
    {
        Logger.Log("History hotkey pressed.");
        if (_settings.HistoryRetentionDays > 0)
            ShowHistoryFlyout();
    }

    private void OnQuickCopyHotkeyPressed()
    {
        Logger.Log("Quick copy hotkey pressed.");
        BeginCapture(quickCopy: true);
    }

    private void OnFullScreenHotkeyPressed()
    {
        Logger.Log("Full screen hotkey pressed.");
        CopyFullScreen();
    }

    private void SetupTray()
    {
        _tray = new Forms.NotifyIcon
        {
            Icon = IconFactory.CreateAppIcon(),
            Visible = true,
            Text = TrayTooltip()
        };

        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) BeginCapture();
            else if (e.Button == Forms.MouseButtons.Right) ShowTrayMenu();
        };
        // A balloon may carry a link (the "updated" note opens What's new); others don't.
        _tray.BalloonTipClicked += (_, _) => { if (_balloonUrl is { } url) OpenUrl(url); _balloonUrl = null; };
        _tray.BalloonTipClosed += (_, _) => _balloonUrl = null;

        // First run after an update: say it's done, with what's new a click away.
        if (UpdateService.JustUpdatedTo is { } updated)
        {
            _tray.ShowBalloonTip(6000, "iPrtSc", string.Format(Strings.Balloon_Updated, updated), Forms.ToolTipIcon.Info);
            _balloonUrl = UpdateService.ReleaseUrl(updated);
        }
    }

    private string? _balloonUrl;

    /// <summary>Tray hover text: app version, plus where a pending update is.</summary>
    private string TrayTooltip()
    {
        var cur = UpdateService.Current;
        if (_updates?.NewVersion is not { } v) return string.Format(Strings.Tray_Tooltip, cur);
        return _updates.State switch
        {
            UpdateService.Step.Downloading => string.Format(Strings.Tray_TooltipUpdateDownloading, cur, v, (int)(_updates.Progress * 100)),
            UpdateService.Step.Ready or UpdateService.Step.Installing => string.Format(Strings.Tray_TooltipUpdateReady, cur, v),
            _ => string.Format(Strings.Tray_TooltipUpdate, cur, v)
        };
    }

    private void ShowTrayMenu()
    {
        _trayMenu?.Close();

        var menu = new TrayMenuWindow();
        if (_updates?.NewVersion is { } newVersion)
        {
            AddUpdateItems(menu, newVersion);
            menu.AddSeparator();
        }
        menu.AddItem(Strings.Tray_Menu_Capture, _settings.HotkeyDisplay, () => BeginCapture());
        if (!string.IsNullOrWhiteSpace(_settings.QuickCopyHotkeyKey))
            menu.AddItem(Strings.Tray_Menu_QuickCopy, _settings.QuickCopyHotkeyDisplay, () => BeginCapture(quickCopy: true));
        if (_recording != null)
            menu.AddItem(Strings.Tray_Menu_StopRecording, _settings.RecordHotkeyDisplay, () => _ = _recording?.StopAsync());
        else if (Recording.ScreenRecorder.IsSupported())
        {
            menu.AddItem(Strings.Tray_Menu_Record, "", () => BeginCapture(record: true));
            if (!string.IsNullOrWhiteSpace(_settings.RecordHotkeyKey))
                menu.AddItem(Strings.Tray_Menu_QuickVideo, _settings.RecordHotkeyDisplay, () => BeginCapture(record: true, quickRecord: true));
        }
        if (_settings.HistoryRetentionDays > 0)
            menu.AddItem(Strings.Tray_Menu_History, _settings.HistoryHotkeyDisplay, ShowHistoryFlyout);
        menu.AddItem(Strings.Tray_Menu_Settings, "", OpenSettings);
        menu.AddItem(Strings.Tray_Menu_About, "", OpenAbout);
        menu.AddSeparator();
        menu.AddItem(Strings.Tray_Menu_Exit, "", ExitApp);
        menu.Closed += (_, _) => { if (ReferenceEquals(_trayMenu, menu)) _trayMenu = null; };

        _trayMenu = menu;
        menu.ShowAtCursor();
    }

    private void ShowHistoryFlyout()
    {
        try
        {
            _historyFlyout?.Close();
            var files = HistoryService.Recent(12);
            var fly = new HistoryFlyout(files, _settings.AccentColor) { VideoFolder = SaveService.DefaultVideoFolder(_settings) };
            fly.Closed += (_, _) => { if (ReferenceEquals(_historyFlyout, fly)) _historyFlyout = null; };
            _historyFlyout = fly;
            fly.ShowAtCursor();
        }
        catch (Exception ex) { Logger.Log("ShowHistoryFlyout", ex); }
    }

    // ===== Print Screen key override (Windows 11 Snipping Tool shortcut) =====

    /// <summary>
    /// On startup: if the hotkey is the bare Print Screen key and Windows still steals it for
    /// Snipping Tool, turn that shortcut off once so our global hotkey can fire. Idempotent —
    /// the flag means we only claim it a single time, never fighting a user who re-enables it.
    /// </summary>
    private void SyncPrintScreenOverride()
    {
        try
        {
            if (PrintScreenKey.IsBarePrintScreen(_settings)
                && !_settings.RestoreSnippingToolWhenReleased
                && PrintScreenKey.SnippingEnabled())
            {
                PrintScreenKey.SetSnipping(false);
                _settings.RestoreSnippingToolWhenReleased = true;
                SettingsStore.Save(_settings);
                Logger.Log("Print Screen claimed at startup; Snipping Tool shortcut disabled.");
            }
        }
        catch (Exception ex) { Logger.Log("SyncPrintScreenOverride", ex); }
    }

    /// <summary>
    /// Settles the Snipping Tool shortcut after the Settings dialog closes. The dialog runs with
    /// the shortcut temporarily disabled (so Print Screen can be pressed into the capture field);
    /// here we decide the lasting state from the final hotkey:
    ///  • Print Screen is the hotkey  → keep it disabled; remember to restore later iff it was on.
    ///  • anything else               → restore it to its pre-dialog state (or to on if we owed it).
    /// <paramref name="snippingWasOn"/> is the real state captured before the dialog opened.
    /// </summary>
    private void FinalizePrintScreen(bool snippingWasOn, bool wasBarePrtSc, bool nowBarePrtSc)
    {
        try
        {
            if (nowBarePrtSc)
            {
                // Snipping stays off (already disabled for the dialog). We owe a restore if it was on.
                if (snippingWasOn) _settings.RestoreSnippingToolWhenReleased = true;
                SettingsStore.Save(_settings);

                if (snippingWasOn && !wasBarePrtSc)
                    _tray.ShowBalloonTip(6000, "iPrtSc",
                        Strings.Balloon_PrtScClaimed,
                        Forms.ToolTipIcon.Info);
            }
            else
            {
                // Restore Snipping to its pre-dialog state, and honour any owed restore.
                bool owed = _settings.RestoreSnippingToolWhenReleased;
                if (snippingWasOn || owed) PrintScreenKey.SetSnipping(true);
                _settings.RestoreSnippingToolWhenReleased = false;
                SettingsStore.Save(_settings);

                if (owed && wasBarePrtSc)
                    _tray.ShowBalloonTip(4000, "iPrtSc",
                        Strings.Balloon_PrtScReleased,
                        Forms.ToolTipIcon.Info);
            }
        }
        catch (Exception ex) { Logger.Log("FinalizePrintScreen", ex); }
    }

    // ===== Updates (UpdateService) =====

    /// <summary>
    /// The update's line in the tray menu, which follows its state: Update to v… →
    /// Downloading… N% → Restart to update; then What's new and Skip this version.
    /// A copy not installed by the setup (dev build) just links to the release page.
    /// </summary>
    private void AddUpdateItems(TrayMenuWindow menu, string version)
    {
        if (!UpdateService.IsInstalled)
        {
            menu.AddItem(string.Format(Strings.Tray_Menu_Update, version), "", OpenReleasesPage, badge: true);
            return;
        }
        switch (_updates.State)
        {
            case UpdateService.Step.Downloading:
                menu.AddItem(string.Format(Strings.Tray_Menu_UpdateDownloading, (int)(_updates.Progress * 100)), "", () => { }, badge: true);
                break;
            case UpdateService.Step.Ready:
                menu.AddItem(Strings.Tray_Menu_UpdateRestart, version, InstallUpdateNow, badge: true);
                break;
            case UpdateService.Step.Installing:
                menu.AddItem(Strings.Tray_Menu_UpdateInstalling, "", () => { }, badge: true);
                break;
            default:
                menu.AddItem(string.Format(Strings.Tray_Menu_UpdateNow, version), "", () => _ = UpdateNowAsync(), badge: true);
                break;
        }
        menu.AddItem(string.Format(Strings.Tray_Menu_UpdateWhatsNew, version), "", () => OpenUrl(UpdateService.ReleaseUrl(version)));
        if (_updates.State is UpdateService.Step.Found or UpdateService.Step.Ready)
            menu.AddItem(Strings.Tray_Menu_UpdateSkip, "", _updates.Skip);
    }

    /// <summary>"Update to v…": download if needed, then restart into the new version.</summary>
    private async Task UpdateNowAsync()
    {
        if (!await _updates.DownloadAsync())
        {
            _tray.ShowBalloonTip(4000, "iPrtSc", Strings.Balloon_UpdateFailed, Forms.ToolTipIcon.Warning);
            return;
        }
        InstallUpdateNow();
    }

    /// <summary>Starts the downloaded update and exits; the setup starts iPrtSc again.</summary>
    private void InstallUpdateNow()
    {
        // Never in the middle of a recording or a capture: the menu still offers it afterwards.
        if (_recording != null || _overlay != null)
        {
            _tray.ShowBalloonTip(4000, "iPrtSc", Strings.Balloon_UpdateBusy, Forms.ToolTipIcon.Info);
            return;
        }
        if (_updates.Install(relaunch: true)) ExitApp(forUpdate: true);
        else _tray.ShowBalloonTip(4000, "iPrtSc", Strings.Balloon_UpdateFailed, Forms.ToolTipIcon.Warning);
    }

    /// <summary>Keeps the tray badge and tooltip in step with the update, and says so once per step.</summary>
    private void OnUpdateChanged()
    {
        try
        {
            bool badge = _updates.NewVersion != null;
            var old = _tray.Icon;
            _tray.Icon = IconFactory.CreateAppIcon(updateBadge: badge);
            old?.Dispose();
            _tray.Text = TrayTooltip();

            if (_updates.NewVersion is not { } v) return;
            // Found: say so unless it downloads by itself. Ready (by itself): say when it installs.
            string? note = null;
            if (_updates.State == UpdateService.Step.Found && !(_updates.AutoMode && UpdateService.IsInstalled))
                note = string.Format(Strings.Balloon_UpdateAvailable, v);
            else if (_updates.State == UpdateService.Step.Ready && _updates.AutoMode)
                note = string.Format(Strings.Balloon_UpdateReady, v);
            if (note == null || _updateNotified == v + _updates.State) return;
            _updateNotified = v + _updates.State;
            _tray.ShowBalloonTip(4000, "iPrtSc", note, Forms.ToolTipIcon.Info);
        }
        catch (Exception ex) { Logger.Log("OnUpdateChanged", ex); }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { Logger.Log("OpenUrl", ex); }
    }

    private void OpenSettings()
    {
        // Release the global hotkeys while the dialog is open, otherwise pressing one
        // into a capture field fires the action instead of being recorded.
        _hotkey.UnregisterAll();

        // Disable the Snipping Tool Print Screen shortcut while Settings is open, otherwise pressing
        // Print Screen into the capture field would launch Snipping Tool over the dialog instead of
        // being recorded. FinalizePrintScreen settles the lasting state from the chosen hotkey.
        bool snippingWasOn = PrintScreenKey.SnippingEnabled();
        bool wasBarePrtSc = PrintScreenKey.IsBarePrintScreen(_settings);
        if (snippingWasOn) PrintScreenKey.SetSnipping(false);

        try
        {
            var working = _settings.Clone();
            var win = new SettingsWindow(working, _updates);
            if (win.ShowDialog() == true)
            {
                // Update state may have moved on while the dialog was open (Check now works
                // on the live settings): keep it; only the mode comes from the dialog.
                working.LastUpdateCheckUtc = _settings.LastUpdateCheckUtc;
                working.LatestVersionSeen = _settings.LatestVersionSeen;
                working.SkippedUpdateVersion = _settings.SkippedUpdateVersion;
                working.PendingUpdateVersion = _settings.PendingUpdateVersion;
                working.PendingUpdateSha256 = _settings.PendingUpdateSha256;
                working.UpdateInstallTried = _settings.UpdateInstallTried;
                working.FullUpdateFor = _settings.FullUpdateFor;
                _settings = working;
                _updates?.ModeChanged();
                SettingsStore.Save(_settings);
                AutoStart.Apply(_settings.AutoStart);
                Localization.Apply(_settings.UiLanguage);
            }
            FinalizePrintScreen(snippingWasOn, wasBarePrtSc, PrintScreenKey.IsBarePrintScreen(_settings));
        }
        catch (Exception ex)
        {
            Logger.Log("OpenSettings", ex);
        }
        finally
        {
            // Re-register whether saved or cancelled, so the hotkeys are always live again.
            bool ok = _hotkey.RegisterCapture(_settings);
            bool histOk = _hotkey.RegisterHistory(_settings);
            bool quickOk = _hotkey.RegisterQuickCopy(_settings);
            bool fullOk = _hotkey.RegisterFullScreen(_settings);
            bool recOk = _hotkey.RegisterRecord(_settings);
            Logger.Log($"Settings closed. Re-register capture({_settings.HotkeyDisplay})={ok} " +
                       $"history({_settings.HistoryHotkeyDisplay})={histOk} " +
                       $"quick({_settings.QuickCopyHotkeyDisplay})={quickOk} " +
                       $"full({_settings.FullScreenHotkeyDisplay})={fullOk}");
            _tray.Text = TrayTooltip();
            if (!ok) WarnHotkeyFailed(_settings.HotkeyDisplay);
            if (!histOk) WarnHotkeyFailed(_settings.HistoryHotkeyDisplay);
            if (!quickOk) WarnHotkeyFailed(_settings.QuickCopyHotkeyDisplay);
            if (!fullOk) WarnHotkeyFailed(_settings.FullScreenHotkeyDisplay);
            if (!recOk) WarnHotkeyFailed(_settings.RecordHotkeyDisplay);
        }
    }

    private void OpenAbout()
    {
        try { new AboutWindow(_updates?.NewVersion).ShowDialog(); }
        catch (Exception ex) { Logger.Log("OpenAbout", ex); }
    }

    /// <summary>Opens the GitHub releases page (a copy that can't update itself, e.g. a dev build).</summary>
    private void OpenReleasesPage() => OpenUrl(UpdateService.ReleasesUrl);

    /// <summary>
    /// Copies the monitor under the cursor straight to the clipboard (and to History) with no
    /// overlay and no selection. Skipped while the overlay is open, so it can't shoot itself.
    /// </summary>
    private void CopyFullScreen()
    {
        if (_overlay != null)
        {
            Logger.Log("CopyFullScreen skipped: overlay is open.");
            return;
        }

        try
        {
            var cap = ScreenCapture.CaptureMonitorAtCursor();
            Logger.Log($"Full screen copy {cap.bounds.Width}x{cap.bounds.Height} at ({cap.bounds.Left},{cap.bounds.Top}).");
            ClipboardService.CopyImage(cap.src);
            HistoryService.Archive(cap.src, _settings);
            cap.bmp.Dispose();
            _tray.ShowBalloonTip(1500, "iPrtSc", Strings.Balloon_ScreenCopied, Forms.ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            Logger.Log("CopyFullScreen", ex);
        }
    }

    // ===== Screen recording =====
    private Recording.RecordingSession? _recording;

    /// <summary>Starts recording a region picked in the capture overlay.</summary>
    private async void StartRecording(System.Drawing.Rectangle region)
    {
        if (_recording != null) return;
        var session = new Recording.RecordingSession(_settings);
        _recording = session;
        session.Saved += (path, copied) =>
            _tray.ShowBalloonTip(3000, "iPrtSc",
                string.Format(copied ? Strings.Balloon_VideoCopied : Strings.Balloon_VideoSaved, path),
                Forms.ToolTipIcon.Info);
        session.Failed += _ =>
            _tray.ShowBalloonTip(4000, "iPrtSc", Strings.Balloon_RecordFailed, Forms.ToolTipIcon.Warning);
        session.Ended += () => { if (ReferenceEquals(_recording, session)) _recording = null; };
        // "New" in the trim view: record the same area again, or pick a new one first.
        session.RetakeRequested += async area =>
        {
            if (area is { } same) { StartRecording(same); return; }
            // The frozen shot must not catch the trim view on its way out.
            await Task.Delay(150);
            BeginCapture(record: true);
        };

        // Let the desktop compositor drop the frozen overlay before the first live frame.
        await Task.Delay(150);
        await session.StartAsync(region);
    }

    private void PrepareOverlay()
    {
        if (_overlay != null) return;   // a capture got there first
        try { OverlayWindow.Prepare(_settings); }
        catch (Exception ex) { Logger.Log("PrepareOverlay", ex); }
    }

    private void BeginCapture(bool quickCopy = false, bool record = false, bool quickRecord = false)
    {
        // While recording, the capture hotkey (or a tray click) stops and saves instead.
        if (_recording != null)
        {
            _ = _recording.StopAsync();
            return;
        }

        if (_overlay != null)
        {
            Logger.Log("BeginCapture skipped: overlay already open.");
            return;
        }

        try
        {
            Logger.Log($"Capturing virtual screen... quickCopy={quickCopy}");
            var cap = ScreenCapture.CaptureVirtualScreen();
            Logger.Log($"Captured {cap.bounds.Width}x{cap.bounds.Height} at ({cap.bounds.Left},{cap.bounds.Top}).");

            _overlay = new OverlayWindow(cap.bmp, cap.src, cap.bounds, _settings, quickCopy, record, quickRecord);
            _overlay.Saved += path =>
                _tray.ShowBalloonTip(2500, "iPrtSc", string.Format(Strings.Balloon_Saved, path), Forms.ToolTipIcon.Info);
            _overlay.TextCopied += _ =>
                _tray.ShowBalloonTip(2000, "iPrtSc", Strings.Balloon_TextCopied, Forms.ToolTipIcon.Info);
            _overlay.RecordRequested += StartRecording;
            // Once per run, in the background, and only after the overlay has been drawn.
            _overlay.ContentRendered += (_, _) => Recording.ScreenRecorder.WarmUp();
            _overlay.Closed += (_, _) =>
            {
                cap.bmp.Dispose();
                _overlay = null;
                Logger.Log("Overlay closed.");
            };
            _overlay.Show();
            Logger.Log("Overlay shown.");
        }
        catch (Exception ex)
        {
            Logger.Log("BeginCapture", ex);
            _overlay = null;
        }
    }

    /// <param name="forUpdate">The update's setup is already running (it brings iPrtSc back).</param>
    private void ExitApp() => ExitApp(forUpdate: false);

    private void ExitApp(bool forUpdate)
    {
        Logger.Log(forUpdate ? "Exiting for the update." : "Exiting via tray.");
        // Updating by itself: a downloaded update installs as iPrtSc closes (no restart after).
        if (!forUpdate && _updates is { AutoMode: true, State: UpdateService.Step.Ready })
            _updates.Install(relaunch: false);
        _tray.Visible = false;
        _tray.Dispose();
        _hotkey.Dispose();
        _singleInstance?.ReleaseMutex();
        Shutdown();
    }
}
