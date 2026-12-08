using LectureNotes.Core.Audio;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LectureNotes.App.Services;

internal static class PcmConversion
{
    public static WaveFormat Format => new(WavWriter.SampleRate, 16, 1);

    public static IWaveProvider Convert(ISampleProvider input)
    {
        ISampleProvider mono = input.WaveFormat.Channels == 1 ? input : new MonoProvider(input);
        if (mono.WaveFormat.SampleRate != WavWriter.SampleRate)
            mono = new WdlResamplingSampleProvider(mono, WavWriter.SampleRate);
        return new SampleToWaveProvider16(mono);
    }

    private sealed class MonoProvider(ISampleProvider source) : ISampleProvider
    {
        private readonly int _channels = source.WaveFormat.Channels;
        private float[] _input = [];
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            var requested = count * _channels;
            if (_input.Length < requested)
                _input = new float[requested];

            var frames = source.Read(_input, 0, requested) / _channels;
            for (var frame = 0; frame < frames; frame++)
            {
                float sum = 0;
                for (var channel = 0; channel < _channels; channel++)
                    sum += _input[frame * _channels + channel];
                buffer[offset + frame] = sum / _channels;
            }
            return frames;
        }
    }
}
