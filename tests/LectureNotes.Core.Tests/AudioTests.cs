using System.Buffers.Binary;
using LectureNotes.Core.Audio;

namespace LectureNotes.Core.Tests;

public sealed class WavWriterTests
{
    [Fact]
    public void WritesAndFinalizesRiffHeaderAndLittleEndianSamples()
    {
        using var stream = new MemoryStream();
        using (var writer = new WavWriter(stream, leaveOpen: true))
            writer.WriteSamples([short.MinValue, 1, short.MaxValue]);
        var data = stream.ToArray().AsSpan();
        Assert.True(data[..4].SequenceEqual("RIFF"u8));
        Assert.True(data[8..16].SequenceEqual("WAVEfmt "u8));
        Assert.Equal(42u, BinaryPrimitives.ReadUInt32LittleEndian(data[4..]));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(data[22..]));
        Assert.Equal(24_000u, BinaryPrimitives.ReadUInt32LittleEndian(data[24..]));
        Assert.Equal(48_000u, BinaryPrimitives.ReadUInt32LittleEndian(data[28..]));
        Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(data[34..]));
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(data[40..]));
        Assert.Equal(short.MinValue, BinaryPrimitives.ReadInt16LittleEndian(data[44..]));
        Assert.Equal(short.MaxValue, BinaryPrimitives.ReadInt16LittleEndian(data[48..]));
    }

    [Fact]
    public void ChunkerRespectsUploadBudgetAndPreservesEvenPcmPayloads()
    {
        using var stream = new MemoryStream();
        using (var writer = new WavWriter(stream, true))
            writer.WriteSamples([1, 2, 3, 4, 5]);
        var original = stream.ToArray();
        stream.Position = 0;
        var chunks = AudioChunker.SplitWav(stream, maxBytes: 49).ToArray();
        Assert.Equal(new[] { 48, 48, 46 }, chunks.Select(x => x.Length));
        Assert.Equal(original[44..], chunks.SelectMany(x => x[44..]).ToArray());
    }

    [Fact]
    public void RejectsIncompleteSamples()
    {
        using var writer = new WavWriter(new MemoryStream());
        Assert.Throws<ArgumentException>(() => writer.WritePcm([1]));
    }
}

public sealed class PcmAudioMixerTests
{
    [Fact]
    public void FiveMinuteAutoPauseDefaultsTreatDigitalSilenceAsSilentAtZeroThreshold()
    {
        var settings = new AppSettings();
        Assert.True(settings.AutoPauseEnabled);
        Assert.Equal(5, settings.AutoPauseMinutes);
        var mixer = new PcmAudioMixer(CaptureSourceMode.SystemAudio);
        Assert.True(Assert.Single(mixer.PushSystemAudio(new short[PcmAudioMixer.PacketFrames], 0)).IsSilent);
    }

    [Fact]
    public void MixesTwoSourcesInTwentyMillisecondPackets()
    {
        var mixer = new PcmAudioMixer();
        Assert.Empty(mixer.PushMicrophone(Enumerable.Repeat((short)1000, 480).ToArray()));
        var packet = Assert.Single(mixer.PushSystemAudio(Enumerable.Repeat((short)-600, 480).ToArray()));
        Assert.Equal(480, packet.Samples.Length);
        Assert.All(packet.Samples, sample => Assert.Equal((short)200, sample));
        Assert.Equal(packet.Level * 0.35, packet.Meter, 9);
    }

    [Fact]
    public void PassesLoneSignalAfterBufferCapAndFlushesTail()
    {
        var mixer = new PcmAudioMixer();
        Assert.Empty(mixer.PushSystemAudio(new short[4799]));
        var packet = Assert.Single(mixer.PushSystemAudio([777]));
        Assert.True(packet.IsSilent);
        var tail = mixer.Flush();
        Assert.Equal(9, tail.Count);
        Assert.Equal((short)777, tail[^1].Samples[^1]);
        Assert.Empty(mixer.Flush());
    }

    [Fact]
    public void ImmediateSingleSourceAndSilenceMeterUseUnsmoothedLevel()
    {
        var mixer = new PcmAudioMixer(CaptureSourceMode.Microphone);
        Assert.Empty(mixer.PushSystemAudio(new short[480]));
        var loud = Assert.Single(mixer.PushMicrophone(Enumerable.Repeat(short.MinValue, 480).ToArray()));
        Assert.Equal(1, loud.Level);
        Assert.False(loud.IsSilent);
        var silent = Assert.Single(mixer.PushMicrophone(new short[480]));
        Assert.True(silent.IsSilent);
        Assert.Equal(0, silent.Level);
        Assert.Equal(0.65 * loud.Meter, silent.Meter, 9);
    }
}
