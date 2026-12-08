using NAudio.Wave;

namespace LectureNotes.App.Services;

public sealed class AudioPlaybackService : IDisposable
{
    private WaveOutEvent? _player;
    private WaveStream? _file;
    private string? _path;
    private WaveOutEvent? _livePlayer;
    private BufferedWaveProvider? _liveBuffer;
    public bool IsPlaying => _player?.PlaybackState == PlaybackState.Playing;
    public double Duration => _file?.TotalTime.TotalSeconds ?? 0;
    public double Position => _file?.CurrentTime.TotalSeconds ?? 0;

    public void Open(string path)
    {
        if (_path == path)
            return;

        CloseFile();
        try
        {
            _file = new AudioFileReader(path);
            _player = new WaveOutEvent();
            _player.Init(_file);
            _path = path;
        }
        catch
        {
            CloseFile();
            throw;
        }
    }

    public void Play()
    {
        if (_file is { } file && file.Position >= file.Length)
            file.Position = 0;
        _player?.Play();
    }

    public void Pause() => _player?.Pause();

    public void Stop()
    {
        _player?.Stop();
        Seek(0);
    }

    public void Seek(double seconds)
    {
        if (_file is { } file)
            file.CurrentTime = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, Duration));
    }

    public void PlayTranslated(ReadOnlyMemory<byte> pcm)
    {
        if (_liveBuffer is null)
        {
            var buffer = new BufferedWaveProvider(PcmConversion.Format)
            {
                BufferDuration = TimeSpan.FromSeconds(5),
                DiscardOnBufferOverflow = true
            };
            var player = new WaveOutEvent();
            try
            {
                player.Init(buffer);
                player.Play();
            }
            catch
            {
                player.Dispose();
                throw;
            }

            _livePlayer = player;
            _liveBuffer = buffer;
        }
        var data = pcm.ToArray();
        _liveBuffer.AddSamples(data, 0, data.Length);
    }

    public void StopTranslated()
    {
        _livePlayer?.Dispose();
        _livePlayer = null;
        _liveBuffer = null;
    }

    public void CloseFile()
    {
        _player?.Dispose();
        _file?.Dispose();
        _player = null;
        _file = null;
        _path = null;
    }

    public void Dispose()
    {
        StopTranslated();
        CloseFile();
    }
}
