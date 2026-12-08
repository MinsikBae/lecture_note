namespace LectureNotes.Core.Audio;

public sealed record PcmPacket(short[] Samples, double Level, double Meter, bool IsSilent);

public sealed class PcmAudioMixer(CaptureSourceMode mode = CaptureSourceMode.Both)
{
    public const int PacketFrames = 480;
    public const int MaximumBufferedFrames = 4800;
    private readonly Queue<short> _microphone = new();
    private readonly Queue<short> _system = new();
    private readonly object _gate = new();
    private double _meter;

    public IReadOnlyList<PcmPacket> PushMicrophone(ReadOnlySpan<short> samples, double silenceThreshold = 0.15) =>
        Push(samples, _microphone, mode != CaptureSourceMode.SystemAudio, silenceThreshold);

    public IReadOnlyList<PcmPacket> PushSystemAudio(ReadOnlySpan<short> samples, double silenceThreshold = 0.15) =>
        Push(samples, _system, mode != CaptureSourceMode.Microphone, silenceThreshold);

    public IReadOnlyList<PcmPacket> Flush(double silenceThreshold = 0.15)
    {
        lock (_gate)
            return Drain(silenceThreshold, flush: true);
    }

    private IReadOnlyList<PcmPacket> Push(ReadOnlySpan<short> samples, Queue<short> source, bool enabled, double threshold)
    {
        if (!enabled)
            return [];
        lock (_gate)
        {
            foreach (var sample in samples)
                source.Enqueue(sample);
            return Drain(threshold, flush: false);
        }
    }

    private List<PcmPacket> Drain(double threshold, bool flush)
    {
        var packets = new List<PcmPacket>();
        while (true)
        {
            var available = Math.Max(_microphone.Count, _system.Count);
            var ready = mode == CaptureSourceMode.Both
                ? Math.Min(_microphone.Count, _system.Count) >= PacketFrames || available >= MaximumBufferedFrames
                : available >= PacketFrames;
            if (!ready && (!flush || available == 0))
                return packets;

            var samples = new short[Math.Min(PacketFrames, available)];
            for (var i = 0; i < samples.Length; i++)
            {
                var hasMic = _microphone.TryDequeue(out var mic);
                var hasSystem = _system.TryDequeue(out var system);
                samples[i] = hasMic && hasSystem ? (short)((mic + system) / 2) : hasMic ? mic : system;
            }

            var level = CalculateLevel(samples);
            _meter = 0.65 * _meter + 0.35 * level;
            packets.Add(new PcmPacket(samples, level, _meter, level <= threshold));
        }
    }

    public static double CalculateLevel(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty)
            return 0;
        double sum = 0;
        foreach (var sample in samples)
        {
            var normalized = sample / 32768.0;
            sum += normalized * normalized;
        }

        var rms = Math.Sqrt(sum / samples.Length);
        return Math.Clamp((20 * Math.Log10(Math.Max(rms, 0.00001)) + 50) / 50, 0, 1);
    }
}
