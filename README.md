<p align="center">
  <img src="src/iPrtSc/Assets/icon-256.png" alt="iPrtSc logo" width="140"/>
</p>

<h1 align="center">iPrtSc</h1>

<p align="center">
  <b>Screenshots that do more than screenshots.</b><br>
  <br>
  Press a hotkey, select an area, annotate, grab text or record a video,<br>
  then copy or save - all from the system tray.
</p>

<p align="center">
  <a href="https://github.com/1tsok/iPrtSc/releases/latest"><img src="https://img.shields.io/github/v/release/1tsok/iPrtSc?sort=semver&cacheSeconds=3600" alt="Latest release"/></a>
  <a href="https://github.com/1tsok/iPrtSc/releases"><img src="https://img.shields.io/github/downloads/1tsok/iPrtSc/total?cacheSeconds=3600" alt="Downloads"/></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="License: MIT"/></a>
  <img src="https://img.shields.io/badge/platform-Windows%2011-0078D6" alt="Platform"/>
</p>

<p align="center">
  <a href="https://github.com/1tsok/iPrtSc/releases/latest">Download</a>
</p>

<p align="center">
  <img width="462" height="405" alt="iPrtSc capture overlay with annotations" src="https://github.com/user-attachments/assets/0919999e-b025-4b72-b429-ad0ac5b17758" />
</p>

---

### Why iPrtSc?

- **Capture and annotate in one flow** - one hotkey freezes the screen, drag a region, draw on it, press Enter. Nothing to open first.
- **Text recognition on device** - drag over words in the selection and copy them. English and Ukrainian, mixed text supported, no cloud involved.
- **Quick copy** - an optional hotkey that skips the tool bar entirely: release the mouse and the image is already on the clipboard.
- **Screen recording** - record any region to MP4 with sound, trim it on the spot, save it as a GIF. Built on Windows' own capture and encoder: no extra downloads.
- **Native and small** - C# and WPF, no browser engine inside. Lives in the tray, starts instantly.
- **Multi-monitor and DPI-aware** - PerMonitor V2, mixed-scaling setups included.
- **Free and open source** - MIT, no account, no telemetry, no upsell.

---

## Install

Download the latest `iPrtSc-Setup-x.y.z.exe` from [Releases](https://github.com/1tsok/iPrtSc/releases) and run it. It installs for the current user (no admin rights, listed in Windows Settings > Installed apps) and bundles the .NET runtime - nothing else to install. From then on iPrtSc updates itself. Upgrading from 1.3.x removes the old Program Files copy once (one UAC prompt); your settings stay.

---

## Quick Start

1. Launch iPrtSc - it appears in the system tray
2. Press `Home` (or `Print Screen`) to capture
3. Drag to select, annotate with the tool bar, press `Enter` to copy
4. Press `Esc` to cancel

---

<details>
<summary><b>All Features</b></summary>

### Capture
- **Global hotkey** - configurable, default `Home`. Freezes the screen so the shot never moves under you.
- **Print Screen support** - reclaims the Print Screen key on Windows 11 so it triggers iPrtSc instead of the built-in capture.
- **Quick copy** - optional hotkey that goes straight to the clipboard with no editing step.
- **Copy full screen** - optional hotkey that grabs the monitor under the cursor with no selection at all.
- **Adjustable selection** - drag the dot handles to resize, drag inside to reposition, `Ctrl+A` to take everything.
- **Multi-monitor and DPI-aware** - PerMonitor V2, correct on mixed-scaling setups.

### Annotation Tools
- **Pen and highlighter** - freeform strokes with smoothing; hold `Shift` for a straight line.
- **Shapes** - arrow, line, rectangle and ellipse; hold `Shift` for a square or circle.
- **Text** - click to type, click again to re-edit, with native text selection.
- **Numbered steps** - auto-incrementing markers for walkthroughs.
- **Stamps** - 14 rubber-print stamps (APPROVED, REJECTED, DRAFT, TOP SECRET, BUG, DONE, …) with light/dark/auto ink.
- **Pixelate** - blur out anything sensitive; the block pattern re-samples when you move it.
- **Color picker** - sample any pixel through a magnifier and copy its hex.
- **Color palette** - a 30-colour grid that recolours any annotation.
- **Move tool** - click an object to select it, then drag, resize, rotate, or `Del` to remove it.
- **Mouse wheel** - adjusts brush, text and step size on the fly.
- **Undo / redo** - `Ctrl+Z` and `Ctrl+Y`.

### Grab Text (OCR)
- Recognises text inside the selection, then drag across the words you want and press `Ctrl+C`.
- **English and Ukrainian** out of the box, mixed text supported.
- **Fully on device** - PP-OCRv5 models on ONNX Runtime, nothing leaves the machine.

### Screen Recording
- **Record any region** - press **Record** on the capture tool bar or pick **Record video** in the tray: adjust the frame with its handles or the **16:9**, **1:1** and **Screen** presets, then press **Record** (or `Enter`).
- **Quick video** - the optional hotkey, like quick copy: select an area, release the mouse, and the countdown starts at once.
- **3-2-1 countdown** - a small ring in the middle of the region (the region itself stays clear); `Esc` cancels, `Space` starts at once.
- **Sound** - what the computer plays and, optionally, the microphone, mixed into the video. The microphone is only opened when you switch it on.
- **Clean video** - the recording outline and controls are never captured; the cursor is.
- **Small files** - H.264 on the GPU's hardware encoder; a still screen costs almost nothing yet keeps its full length.
- **Trim right away** - after Stop the video opens in its own window (resizable, fitted to the screen) with a timeline: drag the handles, then copy the file, save it, or delete it (always asked first).
- **Retake** - **New** records the same area again (`N`) or lets you pick another one.
- **GIF** - the **GIF** button saves the trimmed clip as a looping GIF: pick small (480 px), medium (720 px) or high (the recording's full size) and 12 or 24 frames per second. Tuned for screen content (only changed areas are stored).
- Recordings go to `Videos\iPrtSc` unless you choose another folder, and show up in History.

### Output
- **Copy or save** - clipboard, quick-save to a default folder, or a save dialog.
- **PNG or JPEG**, with an optional "copy to clipboard when saving" mode.
- **History** - every capture and recording is archived with thumbnails in the tray, an optional hotkey to open it, a pin to keep the flyout open, and automatic cleanup after a chosen period.

### Interface
- **Runs in the tray** with optional autostart at sign-in.
- **Dark, Fluent-style UI** throughout, with a configurable accent colour.
- **Six interface languages** - English, Ukrainian, Polish, German, Spanish and French. Follows Windows by default; change it in Settings. Translations were written without native review, so corrections are welcome via issues or pull requests.
- **Updates itself** - new versions download in the background and install the next time iPrtSc starts (or right away from the tray menu). Settings > System switches this to "Ask first" or "Off". Only setups signed with the project key install.
- **Diagnostics** - Settings > Diagnostics copies the log as a file, ready to paste into a chat or bug report, or opens it.

</details>

<details>
<summary><b>Keyboard Shortcuts</b></summary>

**Global** (configurable in Settings)

| Shortcut | Action |
|---|---|
| `Home` | Capture |
| `Print Screen` | Capture (when Print Screen support is on) |
| _unset_ | Quick copy - select and copy, no editing |
| _unset_ | Copy the monitor under the cursor |
| _unset_ | Open the History flyout |
| _unset_ | Quick video - select and record, no frame editing (press again to stop) |

**While recording**

| Shortcut | Action |
|---|---|
| Capture hotkey (`Home`) | Stop recording and open the trim view |
| `Esc` / `Space` | Cancel / skip the countdown |

**Trim view**

| Shortcut | Action |
|---|---|
| `Space` | Play / pause |
| `Enter` | Copy the video file |
| `Ctrl+S` | Save |
| `N` | Record the same area again |
| `Ctrl+G` | GIF options |
| `Esc` | Delete (asks first) |

**During a capture**

| Shortcut | Action |
|---|---|
| `Enter` | Copy to clipboard (copies the text in Grab text mode) |
| `Ctrl+S` | Save to file |
| `Ctrl+C` | Copy recognised text (Grab text mode) |
| `Ctrl+A` | Select everything / full screen |
| `Ctrl+Z` / `Ctrl+Y` | Undo / redo |
| `Del` | Delete the selected object |
| `Esc` | Deselect, then cancel the capture |
| `Shift` (while drawing) | Straight lines, squares and circles |
| Mouse wheel | Brush, text and step size |

**Tools** (available once a selection exists)

| Key | Tool |
|---|---|
| `C` | Select area |
| `V` | Move objects |
| `P` | Pen |
| `M` | Highlighter |
| `A` | Arrow |
| `L` | Line |
| `R` | Rectangle |
| `E` | Ellipse |
| `T` | Text |
| `N` | Numbered step |
| `S` | Stamps |
| `B` | Pixelate |
| `I` | Color picker |
| `G` | Grab text (OCR) |

</details>

<details>
<summary><b>Configuration</b></summary>

Settings live in `%AppData%\iPrtSc\settings.json` and are editable from the in-app Settings window (tray → Settings).

- `HotkeyKey` - a key name from `System.Windows.Forms.Keys` (e.g. `Home`, `PrintScreen`, `F9`).
- `HotkeyModifiers` - `None`, or a comma-separated combination of `Control,Alt,Shift,Win`.
- `QuickCopyHotkeyKey` / `QuickCopyHotkeyModifiers` - optional hotkey for a capture that goes straight to the clipboard; leave the key empty for none.
- `FullScreenHotkeyKey` / `FullScreenHotkeyModifiers` - optional hotkey that copies the monitor under the cursor; leave the key empty for none.
- `HistoryHotkeyKey` / `HistoryHotkeyModifiers` - optional hotkey that opens the History flyout; leave the key empty for none.
- `RecordHotkeyKey` / `RecordHotkeyModifiers` - optional quick video hotkey: select an area and recording starts at once (press again to stop); leave the key empty for none.
- `GifQuality` / `GifFps` - last GIF choice: 0 small (480 px), 1 medium (720 px), 2 high (full size); 12 or 24 frames per second.
- `VideoFolder` - where recordings are saved; empty for `Videos\iPrtSc`.
- `RecordSystemAudio` / `RecordMicrophone` - record the computer's sound and/or the microphone.
- `RecordFps` - video frame rate: 12, 24, 30 (default) or 60; picked on the record bar before recording.
- `UpdateMode` - `auto` (default), `ask` or `off`.

> A hotkey without a modifier (e.g. `Home`) is captured globally, so that key won't perform its normal function in other apps while iPrtSc is running.

</details>

<details>
<summary><b>Build from source</b></summary>

```powershell
dotnet build
dotnet run --project src/iPrtSc
```

To produce the installer (requires Inno Setup 6):

```powershell
.\installer\build-installer.ps1
```

It also writes `installer\Output\latest.json`, signed with the update key (`%USERPROFILE%\.iprtsc\update-signing-key.pem`, made once with `dotnet run --project tools\UpdateSigner -- keygen <path>`; keep it safe and out of the repo). It also makes `iPrtSc-Patch-<previous>-to-<version>.exe`: only the files that changed since the previous release (usually a few MB, not ~80), which copies on that version download instead. For that it records each release's file hashes in `installer\release-files\` - commit that folder with the release. Attach the setup, the patch and `latest.json` to the GitHub release `v<version>`: installed copies read `releases/latest/download/latest.json`.

</details>

---

## Requirements

Windows 11. The installer bundles the .NET runtime, so no separate install is needed.

## Translations

UI text lives in `src/iPrtSc/Resources/`: `Strings.resx` is the English source, and each `Strings.<lang>.resx` is a translation. To fix a string, edit the matching file and open a pull request. To add a language, copy `Strings.resx` to `Strings.<code>.resx`, translate it, and add the language to `Localization.Languages` and the installer's `[Languages]`. `tools/check-locales.ps1` lists missing keys; untranslated ones fall back to English.

## License

[MIT](LICENSE)

Icons are from [Lucide](https://lucide.dev) (ISC License); text recognition uses PaddleOCR PP-OCRv5 models on ONNX Runtime; screen recording uses Vortice.Windows and NAudio (MIT). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for full third-party notices.
