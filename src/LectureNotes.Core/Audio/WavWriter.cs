using System.Buffers.Binary;

namespace LectureNotes.Core.Audio;

public sealed class WavWriter : IDisposable
{
    public const int SampleRate = 24_000;
    public const int BytesPerSecond = SampleRate * sizeof(short);
    public const int HeaderSize = 44;

    private readonly Stream _stream;
    private readonly long _start;
    private readonly bool _leaveOpen;
    private readonly object _gate = new();
    private uint _dataBytes;
    private bool _disposed;

    public WavWriter(Stream stream, bool leaveOpen = false)
    {
        if (!stream.CanWrite || !stream.CanSeek)
            throw new ArgumentException("WAV output must be writable and seekable.", nameof(stream));
        _stream = stream;
        _leaveOpen = leaveOpen;
        _start = stream.Position;
        WriteHeader();
    }

    public void WritePcm(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length % sizeof(short) != 0)
            throw new ArgumentException("PCM16 data must contain complete samples.", nameof(pcm));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if ((long)_dataBytes + pcm.Length > uint.MaxValue - 36)
                throw new InvalidOperationException("PCM data exceeds the RIFF size limit.");
            _stream.Write(pcm);
            _dataBytes += (uint)pcm.Length;
        }
    }

    public void WriteSamples(ReadOnlySpan<short> samples)
    {
        Span<byte> buffer = stackalloc byte[4096];
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if ((long)_dataBytes + (long)samples.Length * sizeof(short) > uint.MaxValue - 36)
                throw new InvalidOperationException("PCM data exceeds the RIFF size limit.");
            while (!samples.IsEmpty)
            {
                var count = Math.Min(samples.Length, buffer.Length / sizeof(short));
                for (var i = 0; i < count; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(buffer[(i * 2)..], samples[i]);
                _stream.Write(buffer[..(count * 2)]);
                _dataBytes += (uint)(count * 2);
                samples = samples[count..];
            }
        }
    }

    private void WriteHeader()
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 36 + _dataBytes);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], BytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], _dataBytes);
        _stream.Write(header);
    }

    public void FlushCheckpoint()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            var end = _stream.Position;
            _stream.Position = _start;
            WriteHeader();
            _stream.Position = end;
            _stream.Flush();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                var end = _stream.Position;
                _stream.Position = _start;
                WriteHeader();
                _stream.Position = end;
                _stream.Flush();
            }
            finally
            {
                if (!_leaveOpen)
                    _stream.Dispose();
            }
        }
    }
}
