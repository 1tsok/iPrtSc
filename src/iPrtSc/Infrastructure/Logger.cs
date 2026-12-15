using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace iPrtSc;

/// <summary>Minimal file logger at %AppData%\iPrtSc\log.txt for diagnostics.</summary>
public static class Logger
{
    private static readonly object Gate = new();
    private static readonly string Path =
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "iPrtSc", "log.txt");

    /// <summary>Full path of the log file (it may not exist yet).</summary>
    public static string FilePath => Path;

    /// <summary>Above this size the log is rotated at startup.</summary>
    private const long MaxBytes = 1024 * 1024;

    /// <summary>
    /// Keeps the log from growing for years: once it passes 1 MB it becomes log.old.txt
    /// (replacing the previous one) and a fresh log starts, so at most ~2 MB stay on disk.
    /// Call once at startup, from the single running instance.
    /// </summary>
    public static void RotateIfLarge()
    {
        try
        {
            lock (Gate)
            {
                var info = new FileInfo(Path);
                if (!info.Exists || info.Length <= MaxBytes) return;
                string old = System.IO.Path.Combine(info.DirectoryName!, "log.old.txt");
                File.Move(Path, old, overwrite: true);
            }
            Log($"Log rotated: the previous {MaxBytes / 1024 / 1024} MB is in log.old.txt.");
        }
        catch
        {
            // Logging must never throw; a locked file just rotates next time.
        }
    }

    public static void Log(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never throw.
        }
    }

    /// <summary>
    /// Logs the exception with its HRESULT (COM/Media Foundation errors often carry an empty
    /// message, so the code is the only clue) and every inner exception.
    /// </summary>
    public static void Log(string context, Exception ex)
    {
        var sb = new StringBuilder(context).Append(": ");
        bool first = true;
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (!first) sb.Append("\n  ---> ");
            first = false;
            sb.Append(e.GetType().Name).Append(" 0x").Append(e.HResult.ToString("X8"));
            string? known = KnownHResult(e.HResult);
            if (known != null) sb.Append(" (").Append(known).Append(')');
            sb.Append(": ").Append(string.IsNullOrWhiteSpace(e.Message) ? "<no message>" : e.Message.Trim());
        }
        sb.Append('\n').Append(ex.StackTrace);
        Log(sb.ToString());
    }

    /// <summary>Names of the HRESULTs a recording failure usually comes down to.</summary>
    private static string? KnownHResult(int hr) => unchecked((uint)hr) switch
    {
        0xC00D5212 => "MF_E_TOPO_CODEC_NOT_FOUND: no suitable encoder, e.g. Windows N without Media Feature Pack",
        0xC00D36B4 => "MF_E_INVALIDMEDIATYPE: encoder rejected the format or frame size",
        0xC00D36B3 => "MF_E_INVALIDSTREAMNUMBER",
        0xC00D36B2 => "MF_E_INVALIDREQUEST",
        0xC00D36B0 => "MF_E_PLATFORM_NOT_INITIALIZED",
        0xC00D36B6 => "MF_E_NOT_INITIALIZED",
        0xC00D36BB => "MF_E_UNEXPECTED",
        0xC00D6D60 => "MF_E_TRANSFORM_TYPE_NOT_SET",
        0x887A0005 => "DXGI_ERROR_DEVICE_REMOVED: GPU driver reset",
        0x887A0006 => "DXGI_ERROR_DEVICE_HUNG",
        0x887A0004 => "DXGI_ERROR_UNSUPPORTED",
        0x80070005 => "E_ACCESSDENIED",
        0x80004005 => "E_FAIL",
        0x80070057 => "E_INVALIDARG",
        0x8007000E => "E_OUTOFMEMORY",
        0x80040154 => "REGDB_E_CLASSNOTREG: component not registered",
        0x80004002 => "E_NOINTERFACE",
        _ => null
    };

    /// <summary>
    /// One line about the machine at startup: Windows edition and build (an "N" edition has no
    /// H.264/AAC encoders), remote session, GPUs and their driver versions.
    /// </summary>
    public static void LogEnvironment(string appVersion)
    {
        try
        {
            string os = "?";
            using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                if (k != null)
                {
                    // ProductName still says "Windows 10" on Windows 11 (build 22000 and up).
                    string product = k.GetValue("ProductName") as string ?? "Windows";
                    if (int.TryParse(k.GetValue("CurrentBuildNumber") as string, out int build) && build >= 22000)
                        product = product.Replace("Windows 10", "Windows 11");
                    os = $"{product} ({k.GetValue("EditionID")}) {k.GetValue("DisplayVersion")} " +
                         $"build {k.GetValue("CurrentBuildNumber")}.{k.GetValue("UBR")}";
                }
            }
            bool remote = GetSystemMetrics(SM_REMOTESESSION) != 0;
            Log($"Environment: iPrtSc {appVersion}, {os}, {(Environment.Is64BitOperatingSystem ? "x64" : "x86")}, " +
                $"remote session={remote}, GPU: {Gpus()}");
        }
        catch (Exception ex) { Log("LogEnvironment", ex); }
    }

    private static string Gpus()
    {
        const string displayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        var sb = new StringBuilder();
        using var cls = Registry.LocalMachine.OpenSubKey(displayClass);
        if (cls == null) return "?";
        foreach (var name in cls.GetSubKeyNames())
        {
            if (name.Length != 4 || !char.IsDigit(name[0])) continue;   // 0000, 0001, ...
            try
            {
                using var k = cls.OpenSubKey(name);
                if (k?.GetValue("DriverDesc") is not string desc) continue;
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(desc).Append(" (driver ").Append(k.GetValue("DriverVersion") ?? "?").Append(')');
            }
            catch { /* key not readable */ }
        }
        return sb.Length > 0 ? sb.ToString() : "?";
    }

    private const int SM_REMOTESESSION = 0x1000;
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
