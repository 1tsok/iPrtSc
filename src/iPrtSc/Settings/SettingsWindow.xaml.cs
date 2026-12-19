using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace iPrtSc;

public partial class SettingsWindow : Window
{
    private static readonly string[] AccentPresets =
    {
        "#FF0A84FF", // blue
        "#FF30D158", // green
        "#FF5E5CE6", // indigo
        "#FFFF375F", // pink
        "#FFFF9F0A", // orange
        "#FF64D2FF"  // cyan
    };

    private readonly AppSettings _working;
    private Dictionary<string, FrameworkElement> _panels = null!;
    private string _hkKey;
    private string _hkMods;
    private string _histKey;     // "" => no History hotkey
    private string _histMods;
    private string _quickKey;    // "" => no Quick copy hotkey
    private string _quickMods;
    private string _fullKey;     // "" => no Copy full screen hotkey
    private string _fullMods;
    private string _recKey;
    private string _recMods;
    private string? _videoFolder;   // null => Videos\iPrtSc
    private string? _folder;     // null => default
    private string _accent;

    private readonly UpdateService? _updates;
    private bool _checking;

    public SettingsWindow(AppSettings working, UpdateService? updates = null)
    {
        InitializeComponent();
        _updates = updates;

        // Never let the auto-sized window grow past the screen, so the pinned Save/Cancel
        // bar stays on-screen and the body scrolls instead.
        MaxHeight = SystemParameters.WorkArea.Height - 48;

        _working = working;

        _hkKey = working.HotkeyKey;
        _hkMods = working.HotkeyModifiers;
        _histKey = working.HistoryHotkeyKey;
        _histMods = working.HistoryHotkeyModifiers;
        _quickKey = working.QuickCopyHotkeyKey;
        _quickMods = working.QuickCopyHotkeyModifiers;
        _fullKey = working.FullScreenHotkeyKey;
        _fullMods = working.FullScreenHotkeyModifiers;
        _recKey = working.RecordHotkeyKey;
        _recMods = working.RecordHotkeyModifiers;
        _videoFolder = working.VideoFolder;
        _folder = working.SaveFolder;
        _accent = working.AccentColor;
        Resources["Accent"] = ToBrush(_accent); // live-tint the active controls

        ShowHotkey(HotkeyButton, _hkKey, _hkMods);
        ShowHotkey(HistoryHotkeyButton, _histKey, _histMods);
        ShowHotkey(QuickCopyHotkeyButton, _quickKey, _quickMods);
        ShowHotkey(FullScreenHotkeyButton, _fullKey, _fullMods);
        ShowHotkey(RecordHotkeyButton, _recKey, _recMods);
        AskWhereSwitch.IsChecked = working.AskWhereToSave;
        CopyOnSaveSwitch.IsChecked = working.CopyToClipboardAlways;
        AutoStartSwitch.IsChecked = working.AutoStart;
        FolderButton.Content = FolderDisplay();
        VideoFolderButton.Content = VideoFolderDisplay();

        bool jpg = working.SaveFormat.Equals("Jpeg", StringComparison.OrdinalIgnoreCase)
                || working.SaveFormat.Equals("Jpg", StringComparison.OrdinalIgnoreCase);
        FmtJpg.IsChecked = jpg;
        FmtPng.IsChecked = !jpg;

        _panels = new Dictionary<string, FrameworkElement>
        {
            ["Hotkey"] = PanelHotkey,
            ["Saving"] = PanelSaving,
            ["Clipboard"] = PanelClipboard,
            ["History"] = PanelHistory,
            ["Appearance"] = PanelAppearance,
            ["System"] = PanelSystem,
            ["Language"] = PanelLanguage,
            ["Diagnostics"] = PanelDiagnostics
        };
        NavList.SelectedIndex = 0;

        (working.HistoryRetentionDays switch
        {
            1 => Hist1,
            3 => Hist3,
            7 => Hist7,
            _ => HistOff
        }).IsChecked = true;

        BuildAccentSwatches();
        BuildLanguageList(working.UiLanguage);

        (working.UpdateMode switch
        {
            "ask" => UpdAsk,
            "off" => UpdOff,
            _ => UpdAuto
        }).IsChecked = true;
        if (_updates != null)
        {
            _updates.Changed += ShowUpdateStatus;
            Closed += (_, _) => _updates.Changed -= ShowUpdateStatus;
        }
        ShowUpdateStatus();
    }

    // ---- Updates ----

    private string SelectedUpdateMode =>
        UpdAsk.IsChecked == true ? "ask" : UpdOff.IsChecked == true ? "off" : "auto";

    private void OnUpdateModeChanged(object sender, RoutedEventArgs e)
    {
        if (UpdateModeHelp == null) return;   // still loading
        UpdateModeHelp.Text = SelectedUpdateMode switch
        {
            "ask" => Strings.Settings_Updates_AskHelp,
            "off" => Strings.Settings_Updates_OffHelp,
            _ => Strings.Settings_Updates_AutoHelp
        };
    }

    /// <summary>"Version 1.3.5 · checked 14:02", or what a check or download is doing now.</summary>
    private void ShowUpdateStatus()
    {
        OnUpdateModeChanged(this, new RoutedEventArgs());
        string text;
        if (_checking) text = Strings.Settings_Updates_Checking;
        else if (_updates?.NewVersion is { } v)
            text = _updates.State switch
            {
                UpdateService.Step.Downloading => string.Format(Strings.Settings_Updates_Downloading, v, (int)(_updates.Progress * 100)),
                UpdateService.Step.Ready or UpdateService.Step.Installing => string.Format(Strings.Settings_Updates_Ready, v),
                _ => string.Format(Strings.Settings_Updates_Available, v)
            };
        else if (_working.LastUpdateCheckUtc is { } last)
            text = string.Format(Strings.Settings_Updates_UpToDate, UpdateService.Current,
                last.ToLocalTime().ToString(last.ToLocalTime().Date == DateTime.Today ? "t" : "g"));
        else text = string.Format(Strings.About_Version, UpdateService.Current);
        UpdateStatusText.Text = text;
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        if (_updates == null || _checking) return;
        _checking = true;
        CheckUpdatesButton.IsEnabled = false;
        ShowUpdateStatus();
        bool ok = await _updates.CheckAsync(manual: true);
        _checking = false;
        CheckUpdatesButton.IsEnabled = true;
        // The check stamps the live settings; show that here too.
        _working.LastUpdateCheckUtc = ok ? DateTime.UtcNow : _working.LastUpdateCheckUtc;
        ShowUpdateStatus();
        if (!ok) UpdateStatusText.Text = Strings.Settings_Updates_Failed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int on = 1;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
    }

    // ---- Sidebar navigation ----
    private void OnCategorySelected(object sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedItem is ListBoxItem { Tag: string key })
        {
            foreach (var (k, panel) in _panels)
                panel.Visibility = k == key ? Visibility.Visible : Visibility.Collapsed;
            if (key == "Diagnostics") ShowLogInfo();
        }
    }

    // ---- Diagnostics ----

    /// <summary>Path and size of the log, refreshed each time the section opens.</summary>
    private void ShowLogInfo()
    {
        var info = new FileInfo(Logger.FilePath);
        string size = info.Exists
            ? string.Format(Strings.Settings_Diag_SizeKb, Math.Max(1, (info.Length + 1023) / 1024))
            : Strings.Settings_Diag_NoLog;
        LogInfoText.Text = $"%AppData%\\iPrtSc\\log.txt · {size}";
        LogInfoText.ToolTip = Logger.FilePath;
    }

    /// <summary>
    /// Puts a snapshot of the log on the clipboard as a file, named so it is recognisable once
    /// pasted into a chat or email (and unaffected by lines logged afterwards).
    /// </summary>
    private void OnCopyLog(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(Logger.FilePath)) { ShowLogInfo(); return; }
            string dir = Path.Combine(Path.GetTempPath(), "iPrtSc");
            Directory.CreateDirectory(dir);
            string copy = Path.Combine(dir, $"iPrtSc-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.Copy(Logger.FilePath, copy, overwrite: true);
            ClipboardService.CopyFile(copy);

            CopyLogButton.Content = Strings.Settings_Diag_Copied;
            var reset = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            reset.Tick += (_, _) => { reset.Stop(); CopyLogButton.Content = Strings.Settings_Diag_Copy; };
            reset.Start();
        }
        catch (Exception ex) { Logger.Log("OnCopyLog", ex); }
    }

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(Logger.FilePath)) { ShowLogInfo(); return; }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Logger.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex) { Logger.Log("OnOpenLog", ex); }
    }

    /// <summary>Opens Explorer with the log selected (or just its folder if there is no log yet).</summary>
    private void OnOpenLogFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Path.GetDirectoryName(Logger.FilePath)!;
            Directory.CreateDirectory(dir);
            string args = File.Exists(Logger.FilePath) ? $"/select,\"{Logger.FilePath}\"" : $"\"{dir}\"";
            System.Diagnostics.Process.Start("explorer.exe", args);
        }
        catch (Exception ex) { Logger.Log("OnOpenLogFolder", ex); }
    }

    // ---- Hotkey capture (shared by the Capture and History fields) ----

    /// <summary>Shows a binding in a field, dimming the text when there is none ("None").</summary>
    private void ShowHotkey(Button field, string key, string mods)
    {
        field.Content = DisplayOf(key, mods);
        field.Foreground = (Brush)FindResource(string.IsNullOrWhiteSpace(key) ? "Fg3" : "Fg");
    }

    private void EnterListening(Button field)
    {
        field.Content = Strings.Settings_Hotkey_Listening;
        field.Foreground = (Brush)FindResource("Fg3"); // placeholder reads as muted
    }

    private static Key KeyOf(KeyEventArgs e) => e.Key == Key.System ? e.SystemKey : e.Key;

    /// <summary>
    /// Reads a complete key combination from the event into <paramref name="key"/> +
    /// <paramref name="mods"/>. Returns false for a lone modifier (keep listening).
    /// </summary>
    private static bool ReadCombo(KeyEventArgs e, out string key, out string mods)
    {
        e.Handled = true;
        key = ""; mods = "None";

        var k = KeyOf(e);
        if (k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.None)
            return false; // modifier alone — wait for the real key

        int vk = KeyInterop.VirtualKeyFromKey(k);
        key = ((Forms.Keys)vk).ToString();

        var m = new List<string>();
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) m.Add("Control");
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) m.Add("Alt");
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) m.Add("Shift");
        if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) m.Add("Win");
        mods = m.Count > 0 ? string.Join(",", m) : "None";
        return true;
    }

    private static string DisplayOf(string key, string mods) =>
        string.IsNullOrWhiteSpace(key) ? Strings.Common_None
        : (!string.IsNullOrWhiteSpace(mods) && !mods.Equals("None", StringComparison.OrdinalIgnoreCase))
            ? mods.Replace(",", " + ") + " + " + key
            : key;

    // -- Capture hotkey --
    private void OnHotkeyFocus(object sender, RoutedEventArgs e) => EnterListening(HotkeyButton);

    private void OnHotkeyClick(object sender, MouseButtonEventArgs e)
    {
        // GotFocus only fires on the focus transition, so clicking an already-focused
        // field would otherwise do nothing — re-enter listening mode on every click.
        if (HotkeyButton.IsKeyboardFocused)
            EnterListening(HotkeyButton);
    }

    private void OnHotkeyBlur(object sender, RoutedEventArgs e) => ShowHotkey(HotkeyButton, _hkKey, _hkMods);

    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (ReadCombo(e, out var key, out var mods))
        {
            _hkKey = key; _hkMods = mods;
            ShowHotkey(HotkeyButton, _hkKey, _hkMods);
        }
    }

    private void OnHotkeyKeyUp(object sender, KeyEventArgs e)
    {
        // The Print Screen key never raises KeyDown in Win32/WPF — only KeyUp — so it
        // must be captured here, otherwise it can't be bound as a hotkey.
        if (KeyOf(e) == Key.Snapshot && ReadCombo(e, out var key, out var mods))
        {
            _hkKey = key; _hkMods = mods;
            ShowHotkey(HotkeyButton, _hkKey, _hkMods);
        }
    }

    // -- History hotkey (optional; Backspace or Delete clears it) --
    private void OnHistoryHotkeyFocus(object sender, RoutedEventArgs e) => EnterListening(HistoryHotkeyButton);

    private void OnHistoryHotkeyClick(object sender, MouseButtonEventArgs e)
    {
        if (HistoryHotkeyButton.IsKeyboardFocused)
            EnterListening(HistoryHotkeyButton);
    }

    private void OnHistoryHotkeyBlur(object sender, RoutedEventArgs e)
    {
        if (HistoryHotkeyButton.IsEnabled) ShowHotkey(HistoryHotkeyButton, _histKey, _histMods);
    }

    /// <summary>The History hotkey only does anything while History is on, so disable its field
    /// (and let it explain itself) whenever retention is set to Off.</summary>
    /// <summary>Every hotkey back to its default (only Capture has one; the rest are unset).</summary>
    private void OnResetHotkeys(object sender, RoutedEventArgs e)
    {
        var d = new AppSettings();
        _hkKey = d.HotkeyKey; _hkMods = d.HotkeyModifiers;
        _histKey = d.HistoryHotkeyKey; _histMods = d.HistoryHotkeyModifiers;
        _quickKey = d.QuickCopyHotkeyKey; _quickMods = d.QuickCopyHotkeyModifiers;
        _fullKey = d.FullScreenHotkeyKey; _fullMods = d.FullScreenHotkeyModifiers;
        _recKey = d.RecordHotkeyKey; _recMods = d.RecordHotkeyModifiers;
        ShowHotkey(HotkeyButton, _hkKey, _hkMods);
        ShowHotkey(QuickCopyHotkeyButton, _quickKey, _quickMods);
        ShowHotkey(FullScreenHotkeyButton, _fullKey, _fullMods);
        ShowHotkey(RecordHotkeyButton, _recKey, _recMods);
        UpdateHistoryHotkeyEnabled();
    }

    private void OnRetentionChanged(object sender, RoutedEventArgs e) => UpdateHistoryHotkeyEnabled();

    private void UpdateHistoryHotkeyEnabled()
    {
        bool enabled = HistOff.IsChecked != true;
        HistoryHotkeyButton.IsEnabled = enabled;
        if (enabled)
        {
            ShowHotkey(HistoryHotkeyButton, _histKey, _histMods);
        }
        else
        {
            HistoryHotkeyButton.Content = Strings.Settings_Hotkey_EnableHistoryFirst;
            HistoryHotkeyButton.Foreground = (Brush)FindResource("Fg3");
        }
    }

    private void OnHistoryHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (KeyOf(e) is Key.Back or Key.Delete) // clear the binding
        {
            e.Handled = true;
            _histKey = ""; _histMods = "None";
            ShowHotkey(HistoryHotkeyButton, _histKey, _histMods);
            return;
        }
        if (ReadCombo(e, out var key, out var mods))
        {
            _histKey = key; _histMods = mods;
            ShowHotkey(HistoryHotkeyButton, _histKey, _histMods);
        }
    }

    private void OnHistoryHotkeyKeyUp(object sender, KeyEventArgs e)
    {
        if (KeyOf(e) == Key.Snapshot && ReadCombo(e, out var key, out var mods))
        {
            _histKey = key; _histMods = mods;
            ShowHotkey(HistoryHotkeyButton, _histKey, _histMods);
        }
    }

    // -- Quick copy and Copy full screen hotkeys (optional; Backspace or Delete clears them) --
    private void OnQuickCopyHotkeyFocus(object sender, RoutedEventArgs e) => EnterListening(QuickCopyHotkeyButton);

    private void OnQuickCopyHotkeyClick(object sender, MouseButtonEventArgs e)
    {
        if (QuickCopyHotkeyButton.IsKeyboardFocused)
            EnterListening(QuickCopyHotkeyButton);
    }

    private void OnQuickCopyHotkeyBlur(object sender, RoutedEventArgs e) =>
        ShowHotkey(QuickCopyHotkeyButton, _quickKey, _quickMods);

    private void OnQuickCopyHotkeyKeyDown(object sender, KeyEventArgs e) =>
        OptionalKeyDown(e, QuickCopyHotkeyButton, ref _quickKey, ref _quickMods);

    private void OnQuickCopyHotkeyKeyUp(object sender, KeyEventArgs e) =>
        OptionalKeyUp(e, QuickCopyHotkeyButton, ref _quickKey, ref _quickMods);

    private void OnFullScreenHotkeyFocus(object sender, RoutedEventArgs e) => EnterListening(FullScreenHotkeyButton);

    private void OnFullScreenHotkeyClick(object sender, MouseButtonEventArgs e)
    {
        if (FullScreenHotkeyButton.IsKeyboardFocused)
            EnterListening(FullScreenHotkeyButton);
    }

    private void OnFullScreenHotkeyBlur(object sender, RoutedEventArgs e) =>
        ShowHotkey(FullScreenHotkeyButton, _fullKey, _fullMods);

    private void OnFullScreenHotkeyKeyDown(object sender, KeyEventArgs e) =>
        OptionalKeyDown(e, FullScreenHotkeyButton, ref _fullKey, ref _fullMods);

    private void OnFullScreenHotkeyKeyUp(object sender, KeyEventArgs e) =>
        OptionalKeyUp(e, FullScreenHotkeyButton, ref _fullKey, ref _fullMods);

    private void OnRecordHotkeyFocus(object sender, RoutedEventArgs e) => EnterListening(RecordHotkeyButton);

    private void OnRecordHotkeyClick(object sender, MouseButtonEventArgs e)
    {
        if (RecordHotkeyButton.IsKeyboardFocused)
            EnterListening(RecordHotkeyButton);
    }

    private void OnRecordHotkeyBlur(object sender, RoutedEventArgs e) =>
        ShowHotkey(RecordHotkeyButton, _recKey, _recMods);

    private void OnRecordHotkeyKeyDown(object sender, KeyEventArgs e) =>
        OptionalKeyDown(e, RecordHotkeyButton, ref _recKey, ref _recMods);

    private void OnRecordHotkeyKeyUp(object sender, KeyEventArgs e) =>
        OptionalKeyUp(e, RecordHotkeyButton, ref _recKey, ref _recMods);

    /// <summary>Records a combination into an optional binding; Backspace/Delete clears it.</summary>
    private void OptionalKeyDown(KeyEventArgs e, Button field, ref string key, ref string mods)
    {
        if (KeyOf(e) is Key.Back or Key.Delete)
        {
            e.Handled = true;
            key = ""; mods = "None";
            ShowHotkey(field, key, mods);
            return;
        }
        if (ReadCombo(e, out var k, out var m))
        {
            key = k; mods = m;
            ShowHotkey(field, key, mods);
        }
    }

    /// <summary>Print Screen only ever raises KeyUp, so it has to be recorded here.</summary>
    private void OptionalKeyUp(KeyEventArgs e, Button field, ref string key, ref string mods)
    {
        if (KeyOf(e) == Key.Snapshot && ReadCombo(e, out var k, out var m))
        {
            key = k; mods = m;
            ShowHotkey(field, key, mods);
        }
    }

    // ---- Folder ----
    private string FolderDisplay() =>
        string.IsNullOrWhiteSpace(_folder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "iPrtSc") + "  " + Strings.Settings_Saving_FolderDefaultSuffix
            : _folder!;

    private void OnBrowseFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Strings.Settings_Saving_FolderDialogTitle,
            InitialDirectory = string.IsNullOrWhiteSpace(_folder)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "iPrtSc")
                : _folder!
        };
        if (dlg.ShowDialog() == true)
        {
            _folder = dlg.FolderName;
            FolderButton.Content = FolderDisplay();
        }
    }

    private string VideoFolderDisplay() =>
        string.IsNullOrWhiteSpace(_videoFolder)
            ? SaveService.DefaultVideoFolderPath + "  " + Strings.Settings_Saving_FolderDefaultSuffix
            : _videoFolder!;

    private void OnBrowseVideoFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Strings.Settings_Saving_VideoFolderDialogTitle,
            InitialDirectory = string.IsNullOrWhiteSpace(_videoFolder) ? SaveService.DefaultVideoFolderPath : _videoFolder!
        };
        if (dlg.ShowDialog() == true)
        {
            _videoFolder = dlg.FolderName;
            VideoFolderButton.Content = VideoFolderDisplay();
        }
    }

    // ---- Language ----
    /// <summary>Fills the picker: "Auto" first, then each language under its native name.</summary>
    private void BuildLanguageList(string? current)
    {
        LanguageBox.Items.Add(new ComboBoxItem { Content = Strings.Settings_Language_Auto, Tag = "" });
        foreach (var (code, name) in Localization.Languages)
            LanguageBox.Items.Add(new ComboBoxItem { Content = name, Tag = code });

        string selected = current ?? "";
        LanguageBox.SelectedItem = LanguageBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => ((string)i.Tag).Equals(selected, StringComparison.OrdinalIgnoreCase))
            ?? LanguageBox.Items[0];
    }

    // ---- Accent ----
    private void BuildAccentSwatches()
    {
        var colors = AccentPresets.ToList();
        if (!colors.Any(c => c.Equals(_accent, StringComparison.OrdinalIgnoreCase)))
            colors.Insert(0, _accent);

        AccentRow.Children.Clear();
        foreach (var hex in colors)
        {
            var swatch = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                Margin = new Thickness(0, 0, 10, 0),
                Cursor = Cursors.Hand,
                Tag = hex,
                Background = ToBrush(hex),
                BorderBrush = Brushes.White,
                BorderThickness = new Thickness(0)
            };
            swatch.MouseLeftButtonDown += OnAccentClick;
            AccentRow.Children.Add(swatch);
        }
        RefreshAccentSelection();
    }

    private void OnAccentClick(object sender, MouseButtonEventArgs e)
    {
        _accent = (string)((Border)sender).Tag;
        Resources["Accent"] = ToBrush(_accent); // update the live preview
        RefreshAccentSelection();
    }

    private void RefreshAccentSelection()
    {
        foreach (var child in AccentRow.Children.OfType<Border>())
        {
            bool selected = ((string)child.Tag).Equals(_accent, StringComparison.OrdinalIgnoreCase);
            child.BorderThickness = new Thickness(selected ? 2.5 : 0);
        }
    }

    private static Brush ToBrush(string hex)
    {
        try { return (Brush)new BrushConverter().ConvertFromString(hex)!; }
        catch { return Brushes.DodgerBlue; }
    }

    // ---- History ----
    private void OnOpenHistory(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(HistoryService.HistoryFolder);
            // Launch Explorer with the path as an argument rather than ShellExecuting the
            // folder directly: the latter can race the shell namespace on a just-created
            // folder and fail with "Location is not available".
            System.Diagnostics.Process.Start("explorer.exe", $"\"{HistoryService.HistoryFolder}\"");
        }
        catch (Exception ex) { Logger.Log("OnOpenHistory", ex); }
    }

    // ---- Buttons ----
    private void OnSave(object sender, RoutedEventArgs e)
    {
        _working.HotkeyKey = _hkKey;
        _working.HotkeyModifiers = _hkMods;
        _working.HistoryHotkeyKey = _histKey;
        _working.HistoryHotkeyModifiers = _histMods;
        _working.QuickCopyHotkeyKey = _quickKey;
        _working.QuickCopyHotkeyModifiers = _quickMods;
        _working.FullScreenHotkeyKey = _fullKey;
        _working.FullScreenHotkeyModifiers = _fullMods;
        _working.RecordHotkeyKey = _recKey;
        _working.RecordHotkeyModifiers = _recMods;
        _working.AskWhereToSave = AskWhereSwitch.IsChecked == true;
        _working.SaveFolder = _folder;
        _working.VideoFolder = _videoFolder;
        _working.SaveFormat = FmtJpg.IsChecked == true ? "Jpeg" : "Png";
        _working.CopyToClipboardAlways = CopyOnSaveSwitch.IsChecked == true;
        _working.AutoStart = AutoStartSwitch.IsChecked == true;
        _working.UpdateMode = SelectedUpdateMode;
        _working.UiLanguage = (LanguageBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        _working.AccentColor = _accent;
        _working.HistoryRetentionDays =
            Hist7.IsChecked == true ? 7 :
            Hist3.IsChecked == true ? 3 :
            Hist1.IsChecked == true ? 1 : 0;

        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
