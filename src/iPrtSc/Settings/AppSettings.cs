using System;

namespace iPrtSc;

public class AppSettings
{
    /// <summary>Virtual key name (System.Windows.Forms.Keys), e.g. "Home", "PrintScreen".</summary>
    public string HotkeyKey { get; set; } = "Home";

    /// <summary>Comma-separated modifiers: "None", "Control", "Alt", "Shift", "Win" (combinable).</summary>
    public string HotkeyModifiers { get; set; } = "None";

    /// <summary>Optional global hotkey that opens the History flyout. Empty => no hotkey.</summary>
    public string HistoryHotkeyKey { get; set; } = "";

    /// <summary>Modifiers for the History hotkey; same format as <see cref="HotkeyModifiers"/>.</summary>
    public string HistoryHotkeyModifiers { get; set; } = "None";

    /// <summary>Optional global hotkey for a quick capture: pick a region, release the mouse and
    /// the shot goes straight to the clipboard with no editing panel. Empty => no hotkey.</summary>
    public string QuickCopyHotkeyKey { get; set; } = "";

    /// <summary>Modifiers for the Quick copy hotkey; same format as <see cref="HotkeyModifiers"/>.</summary>
    public string QuickCopyHotkeyModifiers { get; set; } = "None";

    /// <summary>Optional global hotkey that copies the whole monitor under the cursor with no
    /// selection and no overlay. Empty => no hotkey.</summary>
    public string FullScreenHotkeyKey { get; set; } = "";

    /// <summary>Modifiers for the Copy full screen hotkey; same format as <see cref="HotkeyModifiers"/>.</summary>
    public string FullScreenHotkeyModifiers { get; set; } = "None";

    /// <summary>UI language: "" = follow Windows, otherwise a culture code ("en", "uk", ...).
    /// null = never chosen; the first run seeds it from the installer language.</summary>
    public string? UiLanguage { get; set; }

    /// <summary>"Png" or "Jpeg".</summary>
    public string SaveFormat { get; set; } = "Png";

    /// <summary>Target folder for saved shots; null => Pictures\iPrtSc.</summary>
    public string? SaveFolder { get; set; }

    /// <summary>Also copy to clipboard when saving to a file.</summary>
    public bool CopyToClipboardAlways { get; set; } = false;

    /// <summary>Show a "Save as" dialog (true) or quick-save to the default folder (false).</summary>
    public bool AskWhereToSave { get; set; } = true;

    /// <summary>Launch with Windows.</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>Selection-frame accent color (ARGB hex).</summary>
    public string AccentColor { get; set; } = "#FF0A84FF";

    /// <summary>Drawing color used in the last capture (ARGB hex), restored by the next one.</summary>
    public string LastColor { get; set; } = "#FFE81123";

    /// <summary>Auto-archive captures to %APPDATA%\iPrtSc\history and delete files older than
    /// this many days. 0 => history disabled (no archiving, no submenu). Allowed: 0/1/3/7.</summary>
    public int HistoryRetentionDays { get; set; } = 7;

    /// <summary>Seconds of 3-2-1 countdown before a screen recording starts; 0 => start at once.</summary>
    public int RecordCountdownSeconds { get; set; } = 3;

    /// <summary>Folder for screen recordings; null =&gt; Videos\iPrtSc.</summary>
    public string? VideoFolder { get; set; }

    /// <summary>Record what the computer plays (WASAPI loopback) into the video.</summary>
    public bool RecordSystemAudio { get; set; } = true;

    /// <summary>Record the default microphone into the video.</summary>
    public bool RecordMicrophone { get; set; } = false;

    /// <summary>Video frame rate: 12, 24, 30 or 60 frames per second.</summary>
    public int RecordFps { get; set; } = 30;

    /// <summary>Optional hotkey that goes straight to picking a region to record; "" =&gt; none.</summary>
    public string RecordHotkeyKey { get; set; } = "";

    /// <summary>Modifiers for the Record hotkey; same format as <see cref="HotkeyModifiers"/>.</summary>
    public string RecordHotkeyModifiers { get; set; } = "None";

    /// <summary>GIF size step: 0 small (480 px), 1 medium (720 px), 2 high (full recording size).</summary>
    public int GifQuality { get; set; } = 1;

    /// <summary>GIF frame rate: 12 or 24.</summary>
    public int GifFps { get; set; } = 12;

    /// <summary>True when iPrtSc turned off Windows' "Print Screen opens Snipping Tool" shortcut
    /// to claim the Print Screen hotkey, so it owes a restore when that hotkey is released.</summary>
    public bool RestoreSnippingToolWhenReleased { get; set; } = false;

    /// <summary>UTC of the last successful update check; null => never checked.</summary>
    public DateTime? LastUpdateCheckUtc { get; set; }

    /// <summary>Latest release version seen, e.g. "1.4.0"; null => unknown.</summary>
    public string? LatestVersionSeen { get; set; }

    /// <summary>Updates: "auto" downloads in the background and installs at the next start
    /// (or on Exit), "ask" waits for the tray menu, "off" checks only from Settings.</summary>
    public string UpdateMode { get; set; } = "auto";

    /// <summary>Version "Skip this version" was used on: not offered until a newer one comes.</summary>
    public string? SkippedUpdateVersion { get; set; }

    /// <summary>A downloaded, verified update waiting to install: its version and SHA-256.</summary>
    public string? PendingUpdateVersion { get; set; }
    public string? PendingUpdateSha256 { get; set; }

    /// <summary>The pending version an automatic install was already started for; if iPrtSc
    /// starts again still older, that install failed and isn't retried on its own.</summary>
    public string? UpdateInstallTried { get; set; }

    /// <summary>A version whose small patch didn't take: that version comes as the full setup.</summary>
    public string? FullUpdateFor { get; set; }

    public string HotkeyDisplay => Display(HotkeyKey, HotkeyModifiers);

    /// <summary>Human-readable History hotkey, or "" when none is set.</summary>
    public string HistoryHotkeyDisplay => Display(HistoryHotkeyKey, HistoryHotkeyModifiers);

    /// <summary>Human-readable Quick copy hotkey, or "" when none is set.</summary>
    public string QuickCopyHotkeyDisplay => Display(QuickCopyHotkeyKey, QuickCopyHotkeyModifiers);

    /// <summary>Human-readable Copy full screen hotkey, or "" when none is set.</summary>
    public string FullScreenHotkeyDisplay => Display(FullScreenHotkeyKey, FullScreenHotkeyModifiers);

    /// <summary>Human-readable Record hotkey, or "" when none is set.</summary>
    public string RecordHotkeyDisplay => Display(RecordHotkeyKey, RecordHotkeyModifiers);

    /// <summary>Formats a key + modifiers as "Ctrl + Alt + Home"; returns "" for an unset key.</summary>
    public static string Display(string key, string mods) =>
        string.IsNullOrWhiteSpace(key) ? ""
        : (!string.IsNullOrWhiteSpace(mods) && !mods.Equals("None", StringComparison.OrdinalIgnoreCase))
            ? mods.Replace(",", " + ") + " + " + key
            : key;

    public AppSettings Clone() => new()
    {
        HotkeyKey = HotkeyKey,
        HotkeyModifiers = HotkeyModifiers,
        HistoryHotkeyKey = HistoryHotkeyKey,
        HistoryHotkeyModifiers = HistoryHotkeyModifiers,
        QuickCopyHotkeyKey = QuickCopyHotkeyKey,
        QuickCopyHotkeyModifiers = QuickCopyHotkeyModifiers,
        FullScreenHotkeyKey = FullScreenHotkeyKey,
        FullScreenHotkeyModifiers = FullScreenHotkeyModifiers,
        UiLanguage = UiLanguage,
        SaveFormat = SaveFormat,
        SaveFolder = SaveFolder,
        CopyToClipboardAlways = CopyToClipboardAlways,
        AskWhereToSave = AskWhereToSave,
        AutoStart = AutoStart,
        AccentColor = AccentColor,
        LastColor = LastColor,
        HistoryRetentionDays = HistoryRetentionDays,
        RecordCountdownSeconds = RecordCountdownSeconds,
        VideoFolder = VideoFolder,
        RecordSystemAudio = RecordSystemAudio,
        RecordMicrophone = RecordMicrophone,
        RecordFps = RecordFps,
        RecordHotkeyKey = RecordHotkeyKey,
        RecordHotkeyModifiers = RecordHotkeyModifiers,
        GifQuality = GifQuality,
        GifFps = GifFps,
        RestoreSnippingToolWhenReleased = RestoreSnippingToolWhenReleased,
        LastUpdateCheckUtc = LastUpdateCheckUtc,
        LatestVersionSeen = LatestVersionSeen,
        UpdateMode = UpdateMode,
        SkippedUpdateVersion = SkippedUpdateVersion,
        PendingUpdateVersion = PendingUpdateVersion,
        PendingUpdateSha256 = PendingUpdateSha256,
        UpdateInstallTried = UpdateInstallTried,
        FullUpdateFor = FullUpdateFor
    };
}
