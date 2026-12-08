using System.Buffers.Binary;

namespace LectureNotes.Core.Audio;

public static class AudioChunker
{
    public const int UploadLimitBytes = 25 * 1024 * 1024;

    public static IEnumerable<byte[]> SplitWav(Stream input, int maxSeconds = 300, int maxBytes = UploadLimitBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSeconds);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, WavWriter.HeaderSize + 2);
        var budget = (int)Math.Min((long)maxSeconds * WavWriter.BytesPerSecond, maxBytes - WavWriter.HeaderSize);
        budget -= budget % 2;
        var dataLength = ReadPcmLength(input);
        while (dataLength > 0)
        {
            var buffer = new byte[(int)Math.Min(dataLength, budget)];
            input.ReadExactly(buffer);
            using var output = new MemoryStream(WavWriter.HeaderSize + buffer.Length);
            using (var writer = new WavWriter(output, leaveOpen: true))
                writer.WritePcm(buffer);
            yield return output.ToArray();
            dataLength -= (uint)buffer.Length;
        }
    }

    internal static uint ReadPcmLength(Stream input)
    {
        Span<byte> header = stackalloc byte[12];
        input.ReadExactly(header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WAVE"u8))
            throw new InvalidDataException("Expected RIFF/WAVE audio.");
        long remaining = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) - 4L;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> format = stackalloc byte[16];
        Span<byte> skip = stackalloc byte[4096];
        var validFormat = false;
        while (remaining >= 8)
        {
            input.ReadExactly(chunk);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            long padded = length + (long)(length % 2);
            remaining -= 8 + padded;
            if (remaining < 0)
                break;
            if (chunk[..4].SequenceEqual("data"u8))
            {
                if (!validFormat || length % 2 != 0)
                    throw new InvalidDataException("Expected 24 kHz mono PCM16 data.");
                return length;
            }
            if (chunk[..4].SequenceEqual("fmt "u8) && length >= 16)
            {
                input.ReadExactly(format);
                validFormat = BinaryPrimitives.ReadUInt16LittleEndian(format) == 1
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[2..]) == 1
                    && BinaryPrimitives.ReadUInt32LittleEndian(format[4..]) == WavWriter.SampleRate
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[14..]) == 16;
                padded -= 16;
            }

            while (padded > 0)
            {
                var count = (int)Math.Min(padded, skip.Length);
                input.ReadExactly(skip[..count]);
                padded -= count;
            }
        }

        throw new InvalidDataException("WAV data chunk is missing or truncated.");
    }
}
