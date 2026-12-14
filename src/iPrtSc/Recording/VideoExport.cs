using System;
using System.IO;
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
        var clip = await MediaClip.CreateFromFileAsync(src);
        clip.TrimTimeFromStart = start;
        clip.TrimTimeFromEnd = clip.OriginalDuration - end;
        var composition = new MediaComposition();
        composition.Clips.Add(clip);

        // MediaComposition wants a complete profile (a bare one fails with
        // MF_E_ATTRIBUTENOTFOUND): start from the stock MP4 template, then apply our
        // screen-content video settings. No audio track: recordings have none.
        var props = clip.GetVideoEncodingProperties();
        var ours = ScreenRecorder.BuildProfile((int)props.Width, (int)props.Height, 30).Video;
        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
        profile.Video.Width = ours.Width;
        profile.Video.Height = ours.Height;
        profile.Video.Bitrate = ours.Bitrate;
        profile.Video.FrameRate.Numerator = ours.FrameRate.Numerator;
        profile.Video.FrameRate.Denominator = ours.FrameRate.Denominator;
        profile.Video.PixelAspectRatio.Numerator = 1;
        profile.Video.PixelAspectRatio.Denominator = 1;
        profile.Audio = null;

        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(target)!);
        var file = await folder.CreateFileAsync(Path.GetFileName(target), CreationCollisionOption.ReplaceExisting);
        var op = composition.RenderToFileAsync(file, MediaTrimmingPreference.Precise, profile);
        if (progress != null) op.Progress = (_, p) => progress.Report((int)Math.Round(p));
        var result = await op;
        if (result != TranscodeFailureReason.None)
            throw new InvalidOperationException($"Trim failed: {result}.");
    }
}
