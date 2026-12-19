using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace iPrtSc;

/// <summary>
/// In-app updates, the Jotsy way: each GitHub release carries latest.json (version, setup URL,
/// size, SHA-256 and an ECDSA signature over them, written by tools\UpdateSigner). iPrtSc reads
/// it at start and every few hours, downloads the setup in the background, checks it against
/// the signed hash, and runs it silently (per-user install, no UAC) with /RELAUNCH=1.
/// Only a setup signed with the key whose public half is <see cref="PublicKey"/> installs.
///
/// Modes (<see cref="AppSettings.UpdateMode"/>): "auto" downloads by itself and installs at the
/// next start or on Exit; "ask" waits for the tray menu; "off" checks only from Settings.
/// A copy that wasn't installed by the setup (a dev build) only points at the release page.
///
/// All members are used from the UI thread; <see cref="Changed"/> is raised there too.
/// </summary>
public sealed class UpdateService
{
    public const string ReleasesUrl = "https://github.com/1tsok/iPrtSc/releases/latest";
    private const string ManifestUrl = "https://github.com/1tsok/iPrtSc/releases/latest/download/latest.json";

    /// <summary>Public half of the update signing key (tools\UpdateSigner keygen).</summary>
    private const string PublicKey =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEzhgqxz76mKzTBICytIlqsko3yc/tJNXYQLHpHFuPEtXdo586CR5rb6qBiBnqdIGhGwJWGCuSaC6WMomcXpdh6w==";

    // Testing: IPRTSC_UPDATE_MANIFEST points at another latest.json (URL or local path; its
    // "url" may be a local path too), IPRTSC_UPDATE_INSTALLED=1 treats a dev build as installed.
    private static readonly string Manifest =
        Environment.GetEnvironmentVariable("IPRTSC_UPDATE_MANIFEST") is { Length: > 0 } m ? m : ManifestUrl;

    private static readonly HttpClient Http = CreateClient();

    // The app swaps its settings object when the Settings dialog saves: always use the current one.
    private readonly Func<AppSettings> _settingsOf;
    private AppSettings _settings => _settingsOf();
    private ManifestInfo? _found;
    private Task<bool>? _download;

    public UpdateService(Func<AppSettings> settings) => _settingsOf = settings;

    public enum Step { None, Found, Downloading, Ready, Installing }

    /// <summary>Where the newest update is.</summary>
    public Step State { get; private set; }
    /// <summary>The update's version ("1.4.0"); null when there is none.</summary>
    public string? NewVersion => _found?.Version;
    /// <summary>Download progress, 0 to 1.</summary>
    public double Progress { get; private set; }

    /// <summary>Raised (UI thread) whenever <see cref="State"/>, the version or the progress change.</summary>
    public event Action? Changed;

    /// <summary>The version of the running assembly as Major.Minor.Build.</summary>
    public static Version Current
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? new Version(0, 0, 0) : new Version(v.Major, v.Minor, v.Build);
        }
    }

    /// <summary>
    /// True for a copy put there by the setup (its uninstaller sits next to the exe): only that
    /// one updates itself. A dev build or a copied folder just links to the release page.
    /// </summary>
    public static bool IsInstalled =>
        Environment.GetEnvironmentVariable("IPRTSC_UPDATE_INSTALLED") == "1"
        || File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    public bool AutoMode => _settings.UpdateMode == "auto";

    public static string ReleaseUrl(string version) => $"https://github.com/1tsok/iPrtSc/releases/tag/v{version}";

    private static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iPrtSc", "updates");

    private static string SetupPath(string version) => Path.Combine(Folder, $"iPrtSc-Setup-{version}.exe");

    // ===== At start =====

    /// <summary>Set at start when this run is the update that was just installed ("1.4.0").</summary>
    public static string? JustUpdatedTo { get; private set; }

    /// <summary>
    /// Called first thing at start, before any UI. In "auto" mode, a downloaded update that
    /// still checks out is installed now: the setup starts (and brings iPrtSc back when done)
    /// and true is returned, so the caller exits. Each version is tried once on its own; if
    /// iPrtSc then starts still older, the install failed and the tray menu offers it instead.
    /// Also clears out setups that are no longer needed.
    /// </summary>
    public static bool InstallPendingAtStart(AppSettings settings)
    {
        try
        {
            if (!TryParse(settings.PendingUpdateVersion, out var pending) || pending <= Current)
            {
                if (settings.PendingUpdateVersion != null)
                {
                    Logger.Log($"Update: now on {Current}; {settings.PendingUpdateVersion} done.");
                    if (pending == Current) JustUpdatedTo = Current.ToString();
                    settings.PendingUpdateVersion = settings.PendingUpdateSha256 = settings.UpdateInstallTried = null;
                    settings.FullUpdateFor = null;
                    SettingsStore.Save(settings);
                }
                CleanUp(keep: null);
                return false;
            }
            CleanUp(keep: settings.PendingUpdateVersion);
            if (settings.UpdateMode != "auto" || !IsInstalled) return false;
            if (settings.UpdateInstallTried == settings.PendingUpdateVersion)
            {
                Logger.Log($"Update: {settings.PendingUpdateVersion} was started before and iPrtSc is still {Current}; not retrying on its own.");
                return false;
            }
            string path = SetupPath(settings.PendingUpdateVersion!);
            if (!File.Exists(path) || !string.Equals(HashOf(path), settings.PendingUpdateSha256, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Log("Update: the downloaded setup is missing or changed; dropping it.");
                settings.PendingUpdateVersion = settings.PendingUpdateSha256 = null;
                SettingsStore.Save(settings);
                CleanUp(keep: null);
                return false;
            }
            settings.UpdateInstallTried = settings.PendingUpdateVersion;
            SettingsStore.Save(settings);
            return StartSetup(path, relaunch: true, settings);
        }
        catch (Exception ex)
        {
            Logger.Log("Update at start", ex);
            return false;
        }
    }

    /// <summary>Deletes downloaded setups other than <paramref name="keep"/>'s.</summary>
    private static void CleanUp(string? keep)
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            string? keepPath = keep == null ? null : SetupPath(keep);
            foreach (var f in Directory.GetFiles(Folder))
                if (!string.Equals(f, keepPath, StringComparison.OrdinalIgnoreCase))
                    File.Delete(f);
        }
        catch (Exception ex) { Logger.Log("Update clean-up", ex); }
    }

    // ===== Checking =====

    /// <summary>
    /// Looks for a newer version: at start, every few hours, and from Settings
    /// (<paramref name="manual"/>, which also shows a skipped version again). In "off" mode only
    /// the manual check runs. Returns false when there was no answer (offline, no latest.json,
    /// bad signature); what was known before stays then. In "auto" mode a find starts downloading.
    /// </summary>
    public async Task<bool> CheckAsync(bool manual = false)
    {
        if (!manual && _settings.UpdateMode == "off") return true;
        if (State is Step.Downloading or Step.Installing) return true;

        ManifestInfo? latest;
        try
        {
            latest = await FetchManifestAsync(_settings.FullUpdateFor);
        }
        catch (Exception ex)
        {
            Logger.Log("Update check", ex);
            return false;
        }
        if (latest == null) return false;

        _settings.LastUpdateCheckUtc = DateTime.UtcNow;
        _settings.LatestVersionSeen = latest.Version;
        if (manual) _settings.SkippedUpdateVersion = null;
        SettingsStore.Save(_settings);

        if (!TryParse(latest.Version, out var v) || v <= Current)
        {
            Set(null, Step.None);
            return true;
        }
        if (_settings.SkippedUpdateVersion == latest.Version) return true;

        // An install of this version was started and iPrtSc is still older: if that was the
        // small patch, from now on this version comes as the full setup.
        if (latest.IsPatch && _settings.UpdateInstallTried == latest.Version)
        {
            Logger.Log($"Update: the patch to {latest.Version} didn't install; using the full setup.");
            _settings.FullUpdateFor = latest.Version;
            SettingsStore.Save(_settings);
            if (State is Step.Found or Step.Ready) Set(null, Step.None);
            latest = await FetchManifestAsync(latest.Version);
            if (latest == null) return false;
        }
        if (_found?.Version == latest.Version && _found.Sha256 == latest.Sha256 && State != Step.None) return true;   // known already

        Logger.Log($"Update: {latest.Version} available (current {Current}), {(latest.IsPatch ? "patch" : "full setup")} of {latest.Size} bytes.");
        // Downloaded earlier (and still intact): ready at once.
        bool ready = _settings.PendingUpdateVersion == latest.Version
                     && string.Equals(_settings.PendingUpdateSha256, latest.Sha256, StringComparison.OrdinalIgnoreCase)
                     && File.Exists(SetupPath(latest.Version))
                     && string.Equals(await Task.Run(() => HashOf(SetupPath(latest.Version))), latest.Sha256, StringComparison.OrdinalIgnoreCase);
        Set(latest, ready ? Step.Ready : Step.Found);
        if (!ready && AutoMode && IsInstalled) _ = DownloadAsync();
        return true;
    }

    /// <summary>
    /// Reads and checks latest.json. When it carries a patch from the running version (only the
    /// files that changed: a few MB instead of the ~80 MB setup) whose signature checks out, the
    /// patch is what gets downloaded, unless <paramref name="fullFor"/> names that version.
    /// </summary>
    private static async Task<ManifestInfo?> FetchManifestAsync(string? fullFor)
    {
        string json;
        if (File.Exists(Manifest)) json = await File.ReadAllTextAsync(Manifest);
        else
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var resp = await Http.GetAsync(Manifest, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                Logger.Log($"Update check: {(int)resp.StatusCode} for latest.json.");
                return null;
            }
            json = await resp.Content.ReadAsStringAsync(cts.Token);
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? Str(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        string? version = Str("version"), url = Str("url"), sha = Str("sha256"), sig = Str("signature");
        long size = root.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : -1;
        if (version == null || url == null || sha == null || sig == null || size <= 0)
        {
            Logger.Log("Update check: latest.json is incomplete.");
            return null;
        }
        if (!Verify(SignedText(version, sha, size), sig))
        {
            Logger.Log($"Update check: latest.json for {version} has no valid signature; ignored.");
            return null;
        }
        var full = new ManifestInfo(version, url, sha.ToLowerInvariant(), size, IsPatch: false);

        // "patches": [{ "from", "url", "size", "sha256", "signature" }], each signed on its own.
        if (fullFor == version || !root.TryGetProperty("patches", out var patches) || patches.ValueKind != JsonValueKind.Array)
            return full;
        foreach (var p in patches.EnumerateArray())
        {
            string? PStr(string name) => p.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            string? from = PStr("from"), pUrl = PStr("url"), pSha = PStr("sha256"), pSig = PStr("signature");
            long pSize = p.TryGetProperty("size", out var ps) && ps.TryGetInt64(out var pn) ? pn : -1;
            if (!TryParse(from, out var fromVersion) || fromVersion != Current) continue;
            if (pUrl == null || pSha == null || pSig == null || pSize <= 0) continue;
            if (!Verify(PatchSignedText(from!, version, pSha, pSize), pSig))
            {
                Logger.Log($"Update check: the patch {from} > {version} has no valid signature; using the full setup.");
                break;
            }
            return new ManifestInfo(version, pUrl, pSha.ToLowerInvariant(), pSize, IsPatch: true);
        }
        return full;
    }

    /// <summary>The text latest.json's signature covers; must match tools\UpdateSigner.</summary>
    private static string SignedText(string version, string sha256, long size) =>
        $"iPrtSc update\n{version}\n{sha256}\n{size}";

    /// <summary>The text a patch's signature covers; must match tools\UpdateSigner.</summary>
    private static string PatchSignedText(string from, string version, string sha256, long size) =>
        $"iPrtSc patch\n{from}\n{version}\n{sha256}\n{size}";

    private static bool Verify(string text, string signature)
    {
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
            return ec.VerifyData(Encoding.UTF8.GetBytes(text), Convert.FromBase64String(signature), HashAlgorithmName.SHA256);
        }
        catch (Exception ex)
        {
            Logger.Log("Update signature", ex);
            return false;
        }
    }

    // ===== Downloading =====

    /// <summary>
    /// Downloads the update next to the others in %LocalAppData%\iPrtSc\updates and checks its
    /// size and hash against the signed manifest. False when that failed (it can be tried again).
    /// </summary>
    public Task<bool> DownloadAsync()
    {
        if (_found == null || !IsInstalled) return Task.FromResult(false);
        if (State == Step.Ready) return Task.FromResult(true);
        return _download ??= DownloadCoreAsync(_found);
    }

    private async Task<bool> DownloadCoreAsync(ManifestInfo update)
    {
        string target = SetupPath(update.Version), part = target + ".part";
        try
        {
            Set(update, Step.Downloading);
            Directory.CreateDirectory(Folder);
            CleanUp(keep: null);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                // A connection that stops sending for a minute counts as failed.
                using var stall = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                Stream input;
                HttpResponseMessage? resp = null;
                if (File.Exists(update.Url)) input = File.OpenRead(update.Url);
                else
                {
                    resp = await Http.GetAsync(update.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                    resp.EnsureSuccessStatusCode();
                    input = await resp.Content.ReadAsStreamAsync(stall.Token);
                }
                using (resp)
                await using (input)
                {
                    var buffer = new byte[1 << 16];
                    int read, lastPercent = -1;
                    while (true)
                    {
                        stall.CancelAfter(TimeSpan.FromMinutes(1));
                        read = await input.ReadAsync(buffer, stall.Token);
                        if (read == 0) break;
                        if (_found != update) return false;   // skipped or replaced meanwhile
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read));
                        done += read;
                        if (done > update.Size) throw new InvalidDataException("The download is larger than latest.json says.");
                        int percent = (int)(done * 100 / update.Size);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            Progress = done / (double)update.Size;
                            Changed?.Invoke();
                        }
                    }
                }
            }

            string sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (done != update.Size || sha != update.Sha256)
                throw new InvalidDataException($"The download doesn't match latest.json ({done} bytes, sha256 {sha}).");

            File.Move(part, target, overwrite: true);
            _settings.PendingUpdateVersion = update.Version;
            _settings.PendingUpdateSha256 = update.Sha256;
            _settings.UpdateInstallTried = null;
            SettingsStore.Save(_settings);
            Logger.Log($"Update: {update.Version} downloaded and verified ({done} bytes).");
            if (_found == update) Set(update, Step.Ready);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"Update download ({update.Version})", ex);
            try { File.Delete(part); } catch { /* best effort */ }
            if (_found == update) Set(update, Step.Found);
            return false;
        }
        finally
        {
            _download = null;
        }
    }

    // ===== Installing =====

    /// <summary>
    /// Starts the silent setup for the ready update. With <paramref name="relaunch"/> the setup
    /// starts iPrtSc again when done. True when it started: the caller must exit at once (the
    /// setup waits for iPrtSc to close, and would otherwise end it).
    /// </summary>
    public bool Install(bool relaunch)
    {
        if (State != Step.Ready || _found == null) return false;
        _settings.UpdateInstallTried = _found.Version;
        SettingsStore.Save(_settings);
        if (!StartSetup(SetupPath(_found.Version), relaunch, _settings)) return false;
        Set(_found, Step.Installing);
        return true;
    }

    /// <summary>
    /// Runs the setup without its wizard. It shows a small progress plate over the tray in
    /// iPrtSc's language and accent colour, and with <paramref name="relaunch"/> starts iPrtSc again.
    /// </summary>
    private static bool StartSetup(string path, bool relaunch, AppSettings settings)
    {
        try
        {
            var args = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /RELAUNCH=" + (relaunch ? "1" : "0");
            // The interface language as the setup names it (en, uk, pl, de, es, fr).
            string lang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            if (lang is "en" or "uk" or "pl" or "de" or "es" or "fr") args += " /LANG=" + lang;
            if (System.Text.RegularExpressions.Regex.IsMatch(settings.AccentColor ?? "", "^#[0-9A-Fa-f]{6}([0-9A-Fa-f]{2})?$"))
                args += " /ACCENT=" + settings.AccentColor;
            Process.Start(new ProcessStartInfo(path, args) { UseShellExecute = false });
            Logger.Log($"Update: started {Path.GetFileName(path)} {args}.");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log("Update setup start", ex);
            return false;
        }
    }

    /// <summary>No offer for this version; a newer one shows again, and so does Check now.</summary>
    public void Skip()
    {
        if (_found == null || State is Step.Downloading or Step.Installing) return;
        _settings.SkippedUpdateVersion = _found.Version;
        SettingsStore.Save(_settings);
        Logger.Log($"Update: {_found.Version} skipped.");
        Set(null, Step.None);
    }

    /// <summary>Applies a changed mode: "auto" starts a pending download, "off" drops an offer not yet acted on.</summary>
    public void ModeChanged()
    {
        if (_settings.UpdateMode == "off" && State == Step.Found) Set(null, Step.None);
        else if (AutoMode && State == Step.Found && IsInstalled) _ = DownloadAsync();
    }

    // ===== Helpers =====

    private void Set(ManifestInfo? update, Step step)
    {
        _found = update;
        State = update == null ? Step.None : step;
        if (step != Step.Downloading) Progress = step == Step.Ready ? 1 : 0;
        Changed?.Invoke();
    }

    private static string HashOf(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>Parses "v1.4.0" or "1.4.0" into Major.Minor.Build.</summary>
    public static bool TryParse(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;
        if (!System.Version.TryParse(tag.Trim().TrimStart('v', 'V'), out var parsed)) return false;
        version = new Version(parsed.Major, Math.Max(parsed.Minor, 0), Math.Max(parsed.Build, 0));
        return true;
    }

    private static HttpClient CreateClient()
    {
        // No overall timeout: the setup is ~80 MB. The manifest fetch has its own.
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("iPrtSc", Current.ToString()));
        return c;
    }

    /// <summary>What to download for an update: the full setup, or a patch from the running version.</summary>
    private sealed record ManifestInfo(string Version, string Url, string Sha256, long Size, bool IsPatch);
}
