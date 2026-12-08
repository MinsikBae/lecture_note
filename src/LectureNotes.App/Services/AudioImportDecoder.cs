using LectureNotes.Core.Audio;
using NAudio.Wave;

namespace LectureNotes.App.Services;

public static class AudioImportDecoder
{
    public static int Decode(string source, string destination, CancellationToken token)
    {
        using var reader = Open(source);
        var pcm = PcmConversion.Convert(reader.ToSampleProvider());
        using var writer = new WavWriter(File.Create(destination));
        var buffer = new byte[WavWriter.BytesPerSecond];
        long written = 0;
        int count;
        while ((count = pcm.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            writer.WritePcm(buffer.AsSpan(0, count));
            written += count;
        }
        if (written == 0)
            throw new InvalidDataException("파일에 재생 가능한 오디오가 없습니다.");
        return (int)Math.Ceiling(written / (double)WavWriter.BytesPerSecond);
    }

    private static WaveStream Open(string path)
    {
        try { return new MediaFoundationReader(path); }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or IOException or InvalidOperationException or NotSupportedException)
        {
            try { return new AudioFileReader(path); }
            catch (Exception fallbackError)
            {
                throw new InvalidDataException("오디오 파일을 열 수 없습니다. 파일 형식과 Windows 미디어 코덱을 확인하세요.", fallbackError);
            }
        }
    }
}
