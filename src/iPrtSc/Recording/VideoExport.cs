using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace iPrtSc.Recording;

/// <summary>Writes a finished recording to its destination, cut to the kept range if needed.</summary>
internal static class VideoExport
{
    /// <summary>Trims closer than this to an end count as "no trim" (no re-encode).</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(50);

    public static bool IsTrimmed(TimeSpan start, TimeSpan end, TimeSpan duration) =>
        start > Slack || end < duration - Slack;

    /// <summary>A still of the video's first frame (for the history tile) and its length.</summary>
    public static async Task<(System.Windows.Media.Imaging.BitmapSource still, TimeSpan duration)> StillAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        var clip = await MediaClip.CreateFromFileAsync(file);
        var composition = new MediaComposition();
        composition.Clips.Add(clip);
        var props = clip.GetVideoEncodingProperties();
        // Twice the tile width is plenty; keep the aspect ratio.
        int w = (int)Math.Min(props.Width, 448);
        int h = (int)Math.Max(1, props.Height * w / Math.Max(1, props.Width));
        using var stream = await composition.GetThumbnailAsync(TimeSpan.Zero, w, h, VideoFramePrecision.NearestFrame);
        using var net = stream.AsStreamForRead();
        var bmp = new System.Windows.Media.Imaging.BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        bmp.StreamSource = net;
        bmp.EndInit();
        bmp.Freeze();
        return (bmp, clip.OriginalDuration);
    }

    /// <summary>
    /// Moves <paramref name="source"/> to <paramref name="target"/>, or, when a range was cut,
    /// re-encodes just that range there (MediaComposition, frame-accurate). The source is
    /// left in place; the caller owns it.
    /// </summary>
    public static async Task SaveAsync(string source, string target, TimeSpan start, TimeSpan end,
                                       TimeSpan duration, IProgress<int>? progress = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        if (!IsTrimmed(start, end, duration))
        {
            File.Copy(source, target, overwrite: true);
            return;
        }

        var src = await StorageFile.GetFileFromPathAsync(source);
        if (!ScreenRecorder.UseHardwareEncoder)
        {
            await SaveSoftwareAsync(src, target, start, end, duration, progress);
            return;
        }
        try
        {
            await SaveCompositionAsync(src, target, start, end, progress);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Logger.Log("Trim with MediaComposition", ex);
            // MediaComposition always picks the GPU's encoder; where that one fails, cut the
            // range with MediaTranscoder on the software encoder instead.
            ScreenRecorder.MarkHardwareEncoderFailed("trim", ex);
            await SaveSoftwareAsync(src, target, start, end, duration, progress);
        }
    }

    /// <summary>The recording's frame rate (as it was recorded), so a cut keeps it.</summary>
    private static int FpsOf(VideoEncodingProperties? video)
    {
        if (video == null || video.FrameRate.Numerator == 0 || video.FrameRate.Denominator == 0)
            return ScreenRecorder.DefaultFps;
        return ScreenRecorder.NormalizeFps((int)Math.Round((double)video.FrameRate.Numerator / video.FrameRate.Denominator));
    }

    /// <summary>Cuts the range on the software encoder (MediaTranscoder's trim, no GPU encoder).</summary>
    private static async Task SaveSoftwareAsync(StorageFile src, string target, TimeSpan start, TimeSpan end,
                                                TimeSpan duration, IProgress<int>? progress)
    {
        var props = await src.Properties.GetVideoPropertiesAsync();
        var info = await MediaEncodingProfile.CreateFromFileAsync(src);
        bool hasAudio = info.Audio != null;
        int w = (int)(info.Video?.Width ?? props.Width), h = (int)(info.Video?.Height ?? props.Height);
        int fps = FpsOf(info.Video);

        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(target)!);
        var file = await folder.CreateFileAsync(Path.GetFileName(target), CreationCollisionOption.ReplaceExisting);
        var transcoder = new MediaTranscoder
        {
            HardwareAccelerationEnabled = false,
            TrimStartTime = start,
            // Unlike MediaClip.TrimTimeFromEnd, this is the position to stop at (measured:
            // start 1 s, stop 3.5 s gives 2.5 s), not the amount cut off the end.
            TrimStopTime = end < duration ? end : duration
        };
        var prep = await transcoder.PrepareFileTranscodeAsync(src, file, ScreenRecorder.BuildProfile(w, h, hasAudio, fps));
        if (!prep.CanTranscode)
            throw new InvalidOperationException($"Trim failed: {prep.FailureReason}.");
        var op = prep.TranscodeAsync();
        if (progress != null) op.Progress = (_, p) => progress.Report((int)Math.Round(p));
        await op;
    }

    /// <summary>Cuts the range frame-accurately with MediaComposition (GPU encoder).</summary>
    private static async Task SaveCompositionAsync(StorageFile src, string target, TimeSpan start, TimeSpan end,
                                                   IProgress<int>? progress)
    {
        var clip = await MediaClip.CreateFromFileAsync(src);
        clip.TrimTimeFromStart = start;
        clip.TrimTimeFromEnd = clip.OriginalDuration - end;
        var composition = new MediaComposition();
        composition.Clips.Add(clip);

        // MediaComposition wants a complete profile (a bare one fails with
        // MF_E_ATTRIBUTENOTFOUND): start from the stock MP4 template, then apply our
        // screen-content video settings. The sound track, when the recording has one, is re-encoded as AAC.
        var props = clip.GetVideoEncodingProperties();
        bool hasAudio = clip.EmbeddedAudioTracks.Count > 0;
        var ourProfile = ScreenRecorder.BuildProfile((int)props.Width, (int)props.Height, hasAudio, FpsOf(props));
        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
        var ours = ourProfile.Video;
        profile.Video.Width = ours.Width;
        profile.Video.Height = ours.Height;
        profile.Video.Bitrate = ours.Bitrate;
        profile.Video.FrameRate.Numerator = ours.FrameRate.Numerator;
        profile.Video.FrameRate.Denominator = ours.FrameRate.Denominator;
        profile.Video.PixelAspectRatio.Numerator = 1;
        profile.Video.PixelAspectRatio.Denominator = 1;
        profile.Audio = ourProfile.Audio;

        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(target)!);
        var file = await folder.CreateFileAsync(Path.GetFileName(target), CreationCollisionOption.ReplaceExisting);
        var op = composition.RenderToFileAsync(file, MediaTrimmingPreference.Precise, profile);
        if (progress != null) op.Progress = (_, p) => progress.Report((int)Math.Round(p));
        var result = await op;
        if (result != TranscodeFailureReason.None)
            throw new InvalidOperationException($"Trim failed: {result}.");
    }
}
