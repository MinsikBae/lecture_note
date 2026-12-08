using System.Diagnostics;
using System.Runtime.InteropServices;
using LectureNotes.Core;
using LectureNotes.Core.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LectureNotes.App.Services;

public sealed class WasapiAudioCaptureService : IDisposable
{
    private readonly List<Input> _inputs = [];
    private readonly object _gate = new();
    private readonly Stopwatch _clock = new();
    private readonly PcmAudioMixer _mixer;
    private readonly WavWriter _writer;
    private readonly double _threshold;
    private System.Threading.Timer? _timer;
    private bool _paused;
    private bool _disposed;
    private long _segmentFrames;
    private long _frames;
    private long _lastSound;
    private double _level;
    private Exception? _failure;

    public event Action<byte[], bool>? PcmAvailable;
    public double Level => Volatile.Read(ref _level);
    public TimeSpan Duration => TimeSpan.FromSeconds(Interlocked.Read(ref _frames) / (double)WavWriter.SampleRate);
    public TimeSpan Silence => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastSound));
    public Exception? Failure => Volatile.Read(ref _failure);

    public WasapiAudioCaptureService(string path, CaptureSourceMode mode, double threshold)
    {
        _mixer = new PcmAudioMixer(mode);
        _writer = new WavWriter(new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read));
        _threshold = threshold;
    }

    public void Start(CaptureSourceMode mode)
    {
        try
        {
            if (mode != CaptureSourceMode.SystemAudio)
                _inputs.Add(new Input(new WasapiCapture(), true, ReportFailure));
            if (mode != CaptureSourceMode.Microphone)
                _inputs.Add(new Input(new WasapiLoopbackCapture(), false, ReportFailure));
            Resume();
            foreach (var input in _inputs)
                input.Device.StartRecording();
            _timer = new System.Threading.Timer(_ => Pump(), null, 20, 20);
        }
        catch (Exception error)
        {
            Dispose();
            throw new InvalidOperationException("오디오 장치를 시작할 수 없습니다. Windows의 기본 입력·출력 장치와 마이크 권한을 확인하세요.", error);
        }
    }

    public bool TryPause(TimeSpan? minimumSilence = null)
    {
        lock (_gate)
        {
            if (_disposed || _paused || Failure is not null) return false;
            Drain(0);
            if (minimumSilence is { } minimum && Silence < minimum) return false;

            _paused = true;
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            Volatile.Write(ref _level, 0);
            _writer.FlushCheckpoint();
            return true;
        }
    }

    public void ResetSilenceTimer() =>
        Interlocked.Exchange(ref _lastSound, Stopwatch.GetTimestamp());

    public void Resume()
    {
        lock (_gate)
        {
            foreach (var input in _inputs)
                input.Reset();
            _segmentFrames = 0;
            Interlocked.Exchange(ref _lastSound, Stopwatch.GetTimestamp());
            _clock.Restart();
            _paused = false;
            _timer?.Change(20, 20);
        }
    }

    private void ReportFailure(Exception error) =>
        Interlocked.CompareExchange(ref _failure, error, null);

    private void Pump()
    {
        lock (_gate)
        {
            if (_disposed || _paused || Failure is not null)
                return;
            try { Drain(0.15); }
            catch (Exception error) { ReportFailure(error); }
        }
    }

    private void Drain(double latency)
    {
        if (_paused || Failure is not null)
            return;

        var target = (long)((_clock.Elapsed.TotalSeconds - latency) * WavWriter.SampleRate);
        while (target - _segmentFrames >= PcmAudioMixer.PacketFrames)
        {
            foreach (var input in _inputs)
            {
                var samples = input.Read();
                var packets = input.IsMicrophone
                    ? _mixer.PushMicrophone(samples, _threshold)
                    : _mixer.PushSystemAudio(samples, _threshold);
                foreach (var packet in packets)
                {
                    _writer.WriteSamples(packet.Samples);
                    Interlocked.Add(ref _frames, packet.Samples.Length);
                    Volatile.Write(ref _level, packet.Meter);
                    if (!packet.IsSilent)
                        Interlocked.Exchange(ref _lastSound, Stopwatch.GetTimestamp());
                    if (PcmAvailable is { } publish)
                        publish(MemoryMarshal.AsBytes(packet.Samples.AsSpan()).ToArray(), packet.IsSilent);
                }
            }
            _segmentFrames += PcmAudioMixer.PacketFrames;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _timer?.Dispose();
            try { Drain(0); }
            catch (Exception error) { ReportFailure(error); }
        }
        try
        {
            foreach (var input in _inputs)
                input.Device.Dispose();
        }
        finally { _writer.Dispose(); }
    }

    private sealed class Input
    {
        private readonly BufferedWaveProvider _buffer;
        private readonly byte[] _bytes = new byte[PcmAudioMixer.PacketFrames * sizeof(short)];
        private IWaveProvider _pcm;

        public Input(WasapiCapture device, bool isMicrophone, Action<Exception> fail)
        {
            Device = device;
            IsMicrophone = isMicrophone;
            try
            {
                _buffer = new BufferedWaveProvider(device.WaveFormat)
                {
                    BufferDuration = TimeSpan.FromSeconds(2),
                    DiscardOnBufferOverflow = true
                };
                _pcm = PcmConversion.Convert(_buffer.ToSampleProvider());
                device.DataAvailable += (_, args) =>
                {
                    try { _buffer.AddSamples(args.Buffer, 0, args.BytesRecorded); }
                    catch (Exception error) { fail(error); }
                };
                device.RecordingStopped += (_, args) =>
                    fail(args.Exception ?? new IOException("오디오 장치가 중지되었습니다."));
            }
            catch
            {
                device.Dispose();
                throw;
            }
        }

        public WasapiCapture Device { get; }
        public bool IsMicrophone { get; }

        public void Reset()
        {
            _buffer.ClearBuffer();
            _pcm = PcmConversion.Convert(_buffer.ToSampleProvider());
        }

        public ReadOnlySpan<short> Read()
        {
            var count = _pcm.Read(_bytes, 0, _bytes.Length);
            _bytes.AsSpan(count).Clear();
            return MemoryMarshal.Cast<byte, short>(_bytes);
        }
    }
}
