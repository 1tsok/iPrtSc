using System;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace iPrtSc.Recording;

/// <summary>
/// The recording's sound: system output (WASAPI loopback) and the default microphone,
/// each converted to 48 kHz stereo float and mixed. Either source can be muted live; a
/// missing device simply contributes silence, so the video always gets a steady track.
/// </summary>
public sealed class AudioCapture : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;

    private readonly object _gate = new();
    private readonly Source? _system;
    private Source? _mic;
    private bool _micOn, _started, _disposed;

    public AudioCapture(bool systemOn, bool micOn)
    {
        _system = Source.TryCreate(() => new WasapiLoopbackCapture(), "system audio");
        SystemOn = systemOn;
        MicOn = micOn;
    }

    public bool SystemOn { get; set; }

    /// <summary>
    /// The microphone is opened only when first switched on, so Windows doesn't show its
    /// "microphone in use" indicator for recordings that never use it.
    /// </summary>
    public bool MicOn
    {
        get => _micOn;
        set
        {
            lock (_gate)
            {
                _micOn = value;
                if (!value || _mic != null || _disposed) return;
                _mic = Source.TryCreate(() => new WasapiCapture(), "microphone");
                if (_started) _mic?.Start();
            }
        }
    }

    /// <summary>True when the system has a microphone (the toggle is pointless otherwise).</summary>
    public static bool MicrophoneAvailable()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            return en.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        }
        catch { return false; }
    }

    public void Start()
    {
        lock (_gate)
        {
            _started = true;
            _system?.Start();
            _mic?.Start();
        }
    }

    /// <summary>
    /// Fills <paramref name="buffer"/> with the next interleaved stereo samples. Sources that
    /// have no data yet (or are muted) add silence, so this always returns the full count.
    /// </summary>
    public void Read(float[] buffer, int count)
    {
        Array.Clear(buffer, 0, count);
        Source? mic;
        lock (_gate) mic = _mic;
        _system?.MixInto(buffer, count, SystemOn);
        mic?.MixInto(buffer, count, _micOn);
        for (int i = 0; i < count; i++)
            buffer[i] = Math.Clamp(buffer[i], -1f, 1f);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _system?.Dispose();
            _mic?.Dispose();
        }
    }

    /// <summary>One capture device, buffered and converted to the common format.</summary>
    private sealed class Source : IDisposable
    {
        private readonly WasapiCapture _capture;
        private readonly BufferedWaveProvider _buffer;
        private readonly ISampleProvider _out;
        private float[] _scratch = Array.Empty<float>();

        private Source(WasapiCapture capture)
        {
            _capture = capture;
            _buffer = new BufferedWaveProvider(capture.WaveFormat)
            {
                BufferDuration = TimeSpan.FromSeconds(5),
                DiscardOnBufferOverflow = true,
                ReadFully = true          // silence when the device has nothing (loopback during quiet)
            };
            _capture.DataAvailable += (_, e) => _buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);

            ISampleProvider p = _buffer.ToSampleProvider();
            p = p.WaveFormat.Channels switch
            {
                1 => new MonoToStereoSampleProvider(p),
                2 => p,
                _ => new FirstTwoChannels(p)                     // 5.1/7.1 output: front left/right
            };
            if (p.WaveFormat.SampleRate != SampleRate)
                p = new WdlResamplingSampleProvider(p, SampleRate);
            _out = p;
        }

        public static Source? TryCreate(Func<WasapiCapture> make, string what)
        {
            try { return new Source(make()); }
            catch (Exception ex)
            {
                Logger.Log($"Recording without {what}", ex);
                return null;
            }
        }

        public void Start()
        {
            try { _capture.StartRecording(); }
            catch (Exception ex) { Logger.Log("Audio capture start", ex); }
        }

        public void MixInto(float[] dest, int count, bool on)
        {
            if (_scratch.Length < count) _scratch = new float[count];
            // Always drain, even when muted, so un-muting doesn't replay stale sound.
            int n = _out.Read(_scratch, 0, count);
            if (!on) return;
            for (int i = 0; i < n; i++) dest[i] += _scratch[i];
        }

        public void Dispose()
        {
            try { _capture.StopRecording(); } catch { /* already stopped */ }
            _capture.Dispose();
        }
    }

    /// <summary>Keeps the first two channels of a multichannel stream.</summary>
    private sealed class FirstTwoChannels : ISampleProvider
    {
        private readonly ISampleProvider _src;
        private readonly int _inCh;
        private float[] _tmp = Array.Empty<float>();

        public FirstTwoChannels(ISampleProvider src)
        {
            _src = src;
            _inCh = src.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(src.WaveFormat.SampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / 2;
            int need = frames * _inCh;
            if (_tmp.Length < need) _tmp = new float[need];
            int got = _src.Read(_tmp, 0, need) / _inCh;
            for (int f = 0; f < got; f++)
            {
                buffer[offset + 2 * f] = _tmp[f * _inCh];
                buffer[offset + 2 * f + 1] = _tmp[f * _inCh + 1];
            }
            return got * 2;
        }
    }
}
