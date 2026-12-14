using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.MediaFoundation;

namespace iPrtSc.Recording;

/// <summary>
/// Turns a span of a recording into an animated GIF, tuned for screen content: frames are
/// decoded losslessly with Media Foundation, unchanged areas are left out of each frame (only
/// the changed rectangle is stored, with untouched pixels transparent), a frame with up to 255
/// colours keeps them exactly, and a still screen becomes one long frame instead of many.
/// </summary>
internal static class GifExport
{
    /// <summary>
    /// Longest side, in pixels, for each quality step (0 = small, 1 = medium, 2 = high). High keeps
    /// the recording's own size: any non-integer downscale softens thin UI text.
    /// </summary>
    public static readonly int[] QualitySides = { 480, 720, int.MaxValue };

    /// <summary>The GIF's picture size for a video of <paramref name="w"/> x <paramref name="h"/> (never upscaled).</summary>
    public static (int w, int h) OutputSize(int w, int h, int maxSide)
    {
        double scale = Math.Min(1.0, (double)maxSide / Math.Max(w, h));
        return (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));
    }

    /// <summary>Writes <paramref name="source"/>[start..end] to <paramref name="target"/> as a looping GIF.</summary>
    public static Task SaveAsync(string source, string target, TimeSpan start, TimeSpan end,
        int maxSide, int fps, IProgress<int>? progress = null, CancellationToken ct = default) =>
        Task.Run(() => Save(source, target, start, end, maxSide, fps, progress, ct), ct);

    private static void Save(string source, string target, TimeSpan start, TimeSpan end, int maxSide, int fps,
        IProgress<int>? progress, CancellationToken ct)
    {
        using var reader = new FrameReader(source);
        var (w, h) = OutputSize(reader.Width, reader.Height, maxSide);
        double scale = (double)w / reader.Width;

        using var fs = File.Create(target);
        var gif = new GifWriter(fs, w, h);

        var step = TimeSpan.FromSeconds(1.0 / Math.Clamp(fps, 1, 50));
        bool started = false;
        long shownCs = 0;               // start of the frame being held, in 1/100 s from the clip start
        int[]? lastFrame = null;        // newest frame looked at (same array => nothing new)
        int[]? pendingFrame = null;     // decoded frame currently on screen at time t
        var next = reader.Read();       // next decoded frame not yet on screen
        int[]? scaledFrom = null, scaled = null;

        for (var t = start; t < end; t += step)
        {
            ct.ThrowIfCancellationRequested();
            while (next != null && next.Value.time <= t)
            {
                pendingFrame = next.Value.pixels;
                next = reader.Read();
            }
            if (pendingFrame == null) continue;

            if (!ReferenceEquals(pendingFrame, scaledFrom))
            {
                scaledFrom = pendingFrame;
                scaled = scale < 1 ? Downscale(pendingFrame, reader.Width, reader.Height, w, h) : pendingFrame;
            }
            var frame = scaled!;
            long cs = (long)Math.Round((t - start).TotalSeconds * 100);
            if (!ReferenceEquals(frame, lastFrame))
            {
                lastFrame = frame;
                if (!started)
                {
                    gif.Begin(frame);
                    started = true;
                    shownCs = cs;
                }
                else if (gif.Differs(frame))
                {
                    gif.Flush(Math.Max(2, (int)(cs - shownCs)));
                    gif.Begin(frame);
                    shownCs = cs;
                }
            }
            progress?.Report((int)Math.Round(100 * (t - start).TotalMilliseconds / Math.Max(1, (end - start).TotalMilliseconds)));
        }

        long endCs = (long)Math.Round((end - start).TotalSeconds * 100);
        if (started) gif.Flush(Math.Max(2, (int)(endCs - shownCs)));
        gif.Finish();
        progress?.Report(100);
    }

    /// <summary>Box-filter downscale (keeps thin text readable, unlike nearest-neighbour).</summary>
    private static int[] Downscale(int[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new int[dw * dh];
        for (int y = 0; y < dh; y++)
        {
            int y0 = y * sh / dh, y1 = Math.Max(y0 + 1, (y + 1) * sh / dh);
            for (int x = 0; x < dw; x++)
            {
                int x0 = x * sw / dw, x1 = Math.Max(x0 + 1, (x + 1) * sw / dw);
                int r = 0, g = 0, b = 0, n = 0;
                for (int yy = y0; yy < y1; yy++)
                {
                    int row = yy * sw;
                    for (int xx = x0; xx < x1; xx++)
                    {
                        int c = src[row + xx];
                        r += (c >> 16) & 0xFF; g += (c >> 8) & 0xFF; b += c & 0xFF; n++;
                    }
                }
                dst[y * dw + x] = ((r / n) << 16) | ((g / n) << 8) | (b / n);
            }
        }
        return dst;
    }

    // ===== Decoding =====

    /// <summary>Reads a video's frames in order as 0xRRGGBB pixels, via the MF source reader.</summary>
    private sealed class FrameReader : IDisposable
    {
        private const int FirstVideoStream = unchecked((int)0xFFFFFFFC);
        private const int AllStreams = unchecked((int)0xFFFFFFFE);
        private static readonly Guid EnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
        private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        private static readonly Guid Rgb32 = new("00000016-0000-0010-8000-00aa00389b71");

        [DllImport("mfreadwrite.dll", ExactSpelling = true, PreserveSig = false)]
        private static extern void MFCreateSourceReaderFromURL(
            [MarshalAs(UnmanagedType.LPWStr)] string url, IMFAttributes? attributes, out IMFSourceReader reader);

        private readonly IMFSourceReader _reader;
        private int _pitch, _bufferHeight;

        /// <summary>Picture size (the decoder's buffers may be larger, padded to 16).</summary>
        public int Width { get; }
        public int Height { get; }

        public FrameReader(string path)
        {
            MediaFoundationApi.Startup();
            var attrs = MediaFoundationApi.CreateAttributes(1);
            attrs.SetUINT32(EnableVideoProcessing, 1);
            MFCreateSourceReaderFromURL(path, attrs, out _reader);
            Marshal.ReleaseComObject(attrs);

            _reader.SetStreamSelection(AllStreams, false);
            _reader.SetStreamSelection(FirstVideoStream, true);
            var type = MediaFoundationApi.CreateMediaType();
            type.SetGUID(MediaFoundationAttributes.MF_MT_MAJOR_TYPE, MediaTypes.MFMediaType_Video);
            type.SetGUID(MediaFoundationAttributes.MF_MT_SUBTYPE, Rgb32);
            _reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, type);
            Marshal.ReleaseComObject(type);

            (Width, Height) = ReadBufferLayout();
        }

        /// <summary>
        /// Reads the current output type: buffer pitch and height for copying, and returns the
        /// frame size. Called again when the decoder switches to padded buffers mid-stream.
        /// </summary>
        private (int w, int h) ReadBufferLayout()
        {
            _reader.GetCurrentMediaType(FirstVideoStream, out var current);
            try
            {
                current.GetUINT64(FrameSize, out long size);
                int w = (int)(size >> 32), h = (int)(size & 0xFFFFFFFF);
                int stride;
                try { current.GetUINT32(DefaultStride, out stride); }
                catch { stride = w * 4; }
                // Bottom-up RGB without a stride attribute would come as a negative default
                // stride; anything else is top-down.
                _pitch = stride;
                _bufferHeight = h;
                return (w, h);
            }
            finally { Marshal.ReleaseComObject(current); }
        }

        /// <summary>The next frame and its time, or null at the end.</summary>
        public (TimeSpan time, int[] pixels)? Read()
        {
            while (true)
            {
                _reader.ReadSample(FirstVideoStream, 0, out _, out var flags, out ulong ts, out var sample);
                if ((flags & MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                {
                    if (sample != null) Marshal.ReleaseComObject(sample);
                    return null;
                }
                if ((flags & MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0)
                    ReadBufferLayout();                     // the decoder settled on padded buffers
                if (sample == null) continue;               // a stream tick (gap), not a frame
                try
                {
                    sample.GetBufferByIndex(0, out var buffer);
                    try
                    {
                        // A 2D buffer knows its real row pitch; otherwise use the media type's.
                        if (buffer is IMF2DBuffer buffer2d)
                        {
                            buffer2d.Lock2D(out var scan0, out int pitch);
                            try { return (TimeSpan.FromTicks((long)ts), Copy(scan0, pitch)); }
                            finally { buffer2d.Unlock2D(); }
                        }
                        buffer.Lock(out var ptr, out _, out _);
                        int p = _pitch;
                        var top = p < 0 ? ptr + (_bufferHeight - 1) * -p : ptr;   // bottom-up: the top row is last
                        try { return (TimeSpan.FromTicks((long)ts), Copy(top, p)); }
                        finally { buffer.Unlock(); }
                    }
                    finally { Marshal.ReleaseComObject(buffer); }
                }
                finally { Marshal.ReleaseComObject(sample); }
            }
        }

        /// <summary>Copies rows from <paramref name="scan0"/> (the top row) with a signed pitch.</summary>
        private int[] Copy(IntPtr scan0, int pitch)
        {
            var pixels = new int[Width * Height];
            for (int y = 0; y < Height; y++)
                Marshal.Copy(scan0 + y * pitch, pixels, y * Width, Width);
            for (int i = 0; i < pixels.Length; i++) pixels[i] &= 0xFFFFFF;   // X8R8G8B8: drop the unused byte
            return pixels;
        }

        public void Dispose() => Marshal.ReleaseComObject(_reader);
    }

    [ComImport, Guid("7DC9D5F9-9ED9-44ec-9BBF-0600BB589FBB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMF2DBuffer
    {
        void Lock2D(out IntPtr scanline0, out int pitch);
        void Unlock2D();
    }

    // ===== Encoding =====

    /// <summary>
    /// Minimal GIF89a writer. A frame is started with <see cref="Begin"/> (which works out the
    /// changed rectangle and palette) and written by <see cref="Flush"/> once its delay is known.
    /// </summary>
    private sealed class GifWriter
    {
        private const int Transparent = 0;

        private readonly Stream _out;
        private readonly int _w, _h;
        private byte[]? _indices;
        private int[]? _palette;
        private int _rx, _ry, _rw, _rh;
        private bool _hasTransparency;

        public GifWriter(Stream output, int w, int h)
        {
            _out = output;
            _w = w;
            _h = h;
            WriteAscii("GIF89a");
            WriteU16(w);
            WriteU16(h);
            _out.WriteByte(0x00);     // no global colour table: each frame carries its own
            _out.WriteByte(0);
            _out.WriteByte(0);
            // Loop forever (NETSCAPE2.0 application extension).
            _out.Write(new byte[] { 0x21, 0xFF, 0x0B });
            WriteAscii("NETSCAPE2.0");
            _out.Write(new byte[] { 0x03, 0x01, 0x00, 0x00, 0x00 });
        }

        /// <summary>
        /// What the GIF shows so far. Frames are compared with it, not with the previous decoded
        /// frame, so the codec's flicker never adds up and a still screen stays one frame.
        /// </summary>
        private int[]? _canvas;

        /// <summary>
        /// Per-channel difference that counts as a real change. Smaller ones are H.264 noise
        /// (a still screen decodes slightly differently from frame to frame).
        /// </summary>
        private const int Tolerance = 10;

        /// <summary>
        /// Smaller difference still worth fixing, averaged over a pixel's 3x3 neighbourhood.
        /// Tolerance alone leaves its size behind (a menu over a similar colour, the end of a
        /// fade: faint ghosts). Codec noise differs from pixel to pixel and averages out; such
        /// leftovers are whole patches shifted the same way, and stay.
        /// </summary>
        private const int Fine = 3;

        /// <summary>How many checks a moving pixel stays open to <see cref="Fine"/> fixes.</summary>
        private const byte SettleChecks = 12;

        /// <summary>Per pixel: checks left during which a small difference is still fixed.</summary>
        private byte[]? _settling;

        private static bool Changed(int a, int b, int tolerance) =>
            Math.Abs(((a >> 16) & 0xFF) - ((b >> 16) & 0xFF)) > tolerance ||
            Math.Abs(((a >> 8) & 0xFF) - ((b >> 8) & 0xFF)) > tolerance ||
            Math.Abs((a & 0xFF) - (b & 0xFF)) > tolerance;

        /// <summary>True when the GIF is off from <paramref name="frame"/> around pixel <paramref name="i"/> by more than <see cref="Fine"/> on average.</summary>
        private bool Residue(int[] frame, int i)
        {
            int px = i % _w, py = i / _w, r = 0, g = 0, b = 0, n = 0;
            for (int y = Math.Max(0, py - 1); y <= Math.Min(_h - 1, py + 1); y++)
                for (int x = Math.Max(0, px - 1); x <= Math.Min(_w - 1, px + 1); x++)
                {
                    int a = frame[y * _w + x], c = _canvas![y * _w + x];
                    r += ((a >> 16) & 0xFF) - ((c >> 16) & 0xFF);
                    g += ((a >> 8) & 0xFF) - ((c >> 8) & 0xFF);
                    b += (a & 0xFF) - (c & 0xFF);
                    n++;
                }
            int limit = Fine * n;
            return Math.Abs(r) > limit || Math.Abs(g) > limit || Math.Abs(b) > limit;
        }

        private bool Changed(int[] frame, int i) =>
            Changed(frame[i], _canvas![i], Tolerance) ||
            (_settling![i] > 0 && Residue(frame, i));

        /// <summary>
        /// True when <paramref name="frame"/> visibly differs from what the GIF shows, or a pixel
        /// that has just moved has not caught up yet. When nothing needs writing, the settling
        /// pixels use up one check, so codec noise on a still screen is never chased for long.
        /// </summary>
        public bool Differs(int[] frame)
        {
            if (_canvas == null) return true;
            for (int i = 0; i < frame.Length; i++)
                if (Changed(frame, i)) return true;
            for (int i = 0; i < _settling!.Length; i++)
                if (_settling[i] > 0) _settling[i]--;
            return false;
        }

        public void Begin(int[] frame)
        {
            var previous = _canvas;

            // Changed rectangle (the whole frame for the first one).
            int x0 = 0, y0 = 0, x1 = _w - 1, y1 = _h - 1;
            if (previous != null)
            {
                x0 = _w; y0 = _h; x1 = -1; y1 = -1;
                for (int y = 0; y < _h; y++)
                {
                    int row = y * _w;
                    for (int x = 0; x < _w; x++)
                    {
                        if (!Changed(frame, row + x)) continue;
                        if (x < x0) x0 = x;
                        if (x > x1) x1 = x;
                        if (y < y0) y0 = y;
                        y1 = y;
                    }
                }
                if (x1 < 0) { x0 = y0 = x1 = y1 = 0; }       // nothing changed: a 1x1 transparent patch
            }
            _rx = x0; _ry = y0; _rw = x1 - x0 + 1; _rh = y1 - y0 + 1;
            _hasTransparency = previous != null;

            // Pixels to encode: inside the changed rectangle, every pixel off by more than Fine on
            // average (see Residue),
            // so a menu that opens or closes is drawn whole, including colours close to what
            // was under it (with Tolerance alone those stayed behind as ghosts). The rest become
            // transparent (old picture shows). A pixel past the coarse tolerance (a real change)
            // keeps settling for a few more checks, which finishes fades.
            _settling ??= new byte[_w * _h];
            var colors = new List<int>(_rw * _rh);
            var mask = new bool[_rw * _rh];
            for (int y = 0; y < _rh; y++)
                for (int x = 0; x < _rw; x++)
                {
                    int i = (_ry + y) * _w + _rx + x;
                    if (previous != null)
                    {
                        bool moved = Changed(frame[i], previous[i], Tolerance);
                        bool settle = !moved && Residue(frame, i);
                        if (moved) _settling[i] = SettleChecks;
                        else if (_settling[i] > 0) _settling[i]--;
                        if (!moved && !settle) continue;
                    }
                    mask[y * _rw + x] = true;
                    colors.Add(frame[i]);
                }
            // Pixels outside the rectangle wait one check too, as in Differs.
            if (previous != null)
                for (int y = 0; y < _h; y++)
                    for (int x = 0; x < _w; x++)
                        if (x < _rx || x >= _rx + _rw || y < _ry || y >= _ry + _rh)
                        {
                            int i = y * _w + x;
                            if (_settling[i] > 0) _settling[i]--;
                        }

            var (palette, map) = Quantizer.Build(colors, _hasTransparency ? 255 : 256);
            int offset = _hasTransparency ? 1 : 0;
            _palette = new int[palette.Length + offset];
            Array.Copy(palette, 0, _palette, offset, palette.Length);

            _canvas ??= new int[_w * _h];
            _indices = new byte[_rw * _rh];
            for (int y = 0; y < _rh; y++)
                for (int x = 0; x < _rw; x++)
                {
                    int k = y * _rw + x;
                    if (!mask[k]) { _indices[k] = Transparent; continue; }
                    int i = (_ry + y) * _w + _rx + x;
                    _indices[k] = (byte)(map(frame[i]) + offset);
                    _canvas[i] = frame[i];
                }
        }

        public void Flush(int delayCs)
        {
            if (_indices == null || _palette == null) return;

            // Graphic control: keep the previous picture underneath (disposal 1), delay, transparency.
            _out.Write(new byte[] { 0x21, 0xF9, 0x04, (byte)((1 << 2) | (_hasTransparency ? 1 : 0)) });
            WriteU16(Math.Min(delayCs, 65535));
            _out.WriteByte(Transparent);
            _out.WriteByte(0);

            int bits = 1;
            while ((1 << bits) < _palette.Length) bits++;
            _out.WriteByte(0x2C);
            WriteU16(_rx); WriteU16(_ry); WriteU16(_rw); WriteU16(_rh);
            _out.WriteByte((byte)(0x80 | (bits - 1)));          // local colour table
            for (int i = 0; i < (1 << bits); i++)
            {
                int c = i < _palette.Length ? _palette[i] : 0;
                _out.WriteByte((byte)(c >> 16)); _out.WriteByte((byte)(c >> 8)); _out.WriteByte((byte)c);
            }
            Lzw.Write(_out, _indices, Math.Max(2, bits));
            _indices = null;
        }

        public void Finish()
        {
            _out.WriteByte(0x3B);
            _out.Flush();
        }

        private void WriteU16(int v) { _out.WriteByte((byte)v); _out.WriteByte((byte)(v >> 8)); }
        private void WriteAscii(string s) { foreach (char ch in s) _out.WriteByte((byte)ch); }
    }

    /// <summary>
    /// Palette for one frame: its exact colours when there are few enough (the usual case for
    /// UI), otherwise a weighted median cut over a 15-bit colour histogram.
    /// </summary>
    private static class Quantizer
    {
        public static (int[] palette, Func<int, int> map) Build(List<int> colors, int max)
        {
            var exact = new Dictionary<int, int>();
            foreach (int c in colors)
            {
                if (exact.ContainsKey(c)) continue;
                if (exact.Count == max) { exact = null!; break; }
                exact[c] = exact.Count;
            }
            if (exact != null)
            {
                var pal = new int[Math.Max(1, exact.Count)];
                foreach (var kv in exact) pal[kv.Value] = kv.Key;
                return (pal, c => exact[c]);
            }

            // Histogram on 5:5:5 bins, with the true colour sums for good averages.
            var count = new int[32768];
            var sumR = new long[32768]; var sumG = new long[32768]; var sumB = new long[32768];
            foreach (int c in colors)
            {
                int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                int bin = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
                count[bin]++; sumR[bin] += r; sumG[bin] += g; sumB[bin] += b;
            }
            var bins = new List<int>();
            for (int i = 0; i < count.Length; i++) if (count[i] > 0) bins.Add(i);

            var boxes = new List<List<int>> { bins };
            while (boxes.Count < max)
            {
                // Split the box with the widest channel range (weighted by pixel count).
                int best = -1; long bestScore = 0; int bestAxis = 0;
                for (int i = 0; i < boxes.Count; i++)
                {
                    var box = boxes[i];
                    if (box.Count < 2) continue;
                    var (axis, range) = WidestAxis(box);
                    long pixels = 0; foreach (int b in box) pixels += count[b];
                    long score = range * (long)Math.Sqrt(pixels);
                    if (score > bestScore) { bestScore = score; best = i; bestAxis = axis; }
                }
                if (best < 0) break;
                var split = boxes[best];
                int shift = bestAxis * 5;
                split.Sort((a, b) => ((a >> shift) & 31).CompareTo((b >> shift) & 31));
                long total = 0; foreach (int b in split) total += count[b];
                long acc = 0; int cut = 1;
                for (int i = 0; i < split.Count - 1; i++)
                {
                    acc += count[split[i]];
                    if (acc * 2 >= total) { cut = i + 1; break; }
                }
                boxes[best] = split.GetRange(0, cut);
                boxes.Add(split.GetRange(cut, split.Count - cut));
            }

            var palette = new int[boxes.Count];
            var binToIndex = new int[32768];
            for (int i = 0; i < boxes.Count; i++)
            {
                long n = 0, r = 0, g = 0, bl = 0;
                foreach (int b in boxes[i]) { n += count[b]; r += sumR[b]; g += sumG[b]; bl += sumB[b]; binToIndex[b] = i; }
                palette[i] = (int)((r / n) << 16 | (g / n) << 8 | (bl / n));
            }
            return (palette, c =>
            {
                int bin = (((c >> 16) & 0xFF) >> 3 << 10) | (((c >> 8) & 0xFF) >> 3 << 5) | ((c & 0xFF) >> 3);
                return binToIndex[bin];
            });
        }

        private static (int axis, int range) WidestAxis(List<int> box)
        {
            int best = 0, bestRange = -1;
            for (int axis = 0; axis < 3; axis++)
            {
                int shift = axis * 5, lo = 31, hi = 0;
                foreach (int b in box) { int v = (b >> shift) & 31; if (v < lo) lo = v; if (v > hi) hi = v; }
                if (hi - lo > bestRange) { bestRange = hi - lo; best = axis; }
            }
            return (best, bestRange);
        }
    }

    /// <summary>GIF's variable-width LZW, written as 255-byte sub-blocks.</summary>
    private static class Lzw
    {
        public static void Write(Stream output, byte[] data, int minCodeSize)
        {
            output.WriteByte((byte)minCodeSize);
            var blocks = new SubBlockWriter(output);

            int clear = 1 << minCodeSize, eoi = clear + 1;
            int codeSize = minCodeSize + 1, nextCode = eoi + 1;
            var table = new Dictionary<int, int>(4096);

            blocks.WriteCode(clear, codeSize);
            if (data.Length == 0) { blocks.WriteCode(eoi, codeSize); blocks.Finish(); return; }

            int prefix = data[0];
            for (int i = 1; i < data.Length; i++)
            {
                int k = data[i];
                int key = (prefix << 8) | k;
                if (table.TryGetValue(key, out int code)) { prefix = code; continue; }

                blocks.WriteCode(prefix, codeSize);
                if (nextCode < 4096)
                {
                    table[key] = nextCode++;
                    if (nextCode > (1 << codeSize) && codeSize < 12) codeSize++;
                }
                else
                {
                    blocks.WriteCode(clear, codeSize);
                    table.Clear();
                    codeSize = minCodeSize + 1;
                    nextCode = eoi + 1;
                }
                prefix = k;
            }
            blocks.WriteCode(prefix, codeSize);
            blocks.WriteCode(eoi, codeSize);
            blocks.Finish();
        }

        private sealed class SubBlockWriter
        {
            private readonly Stream _out;
            private readonly byte[] _block = new byte[255];
            private int _len, _bitBuf, _bitCount;

            public SubBlockWriter(Stream output) => _out = output;

            public void WriteCode(int code, int size)
            {
                _bitBuf |= code << _bitCount;
                _bitCount += size;
                while (_bitCount >= 8)
                {
                    Put((byte)_bitBuf);
                    _bitBuf >>= 8;
                    _bitCount -= 8;
                }
            }

            public void Finish()
            {
                if (_bitCount > 0) Put((byte)_bitBuf);
                _bitBuf = 0; _bitCount = 0;
                FlushBlock();
                _out.WriteByte(0);                  // block terminator
            }

            private void Put(byte b)
            {
                _block[_len++] = b;
                if (_len == 255) FlushBlock();
            }

            private void FlushBlock()
            {
                if (_len == 0) return;
                _out.WriteByte((byte)_len);
                _out.Write(_block, 0, _len);
                _len = 0;
            }
        }
    }
}
