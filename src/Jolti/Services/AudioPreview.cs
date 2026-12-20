using Jolti.Core;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Jolti.Services;

public sealed class AudioPreview : IAudioPreview
{
    private WaveStream? _reader;
    private WaveOutEvent? _output;
    private VolumeSampleProvider? _volume;
    private double _level = 1;

    public bool IsPlaying => _output?.PlaybackState == PlaybackState.Playing;
    public double Duration => _reader?.TotalTime.TotalSeconds ?? 0;
    public double Position
    {
        get => _reader?.CurrentTime.TotalSeconds ?? 0;
        set { if (_reader != null) _reader.CurrentTime = TimeSpan.FromSeconds(Math.Clamp(value, 0, Duration)); }
    }
    public double Volume
    {
        get => _level;
        set { _level = Math.Clamp(value, 0, 1); if (_volume != null) _volume.Volume = (float)_level; }
    }

    public void Load(string path) => Load(new WaveFileReader(path));
    public void Load(byte[] wav) => Load(new WaveFileReader(new MemoryStream(wav)));
    private void Load(WaveStream reader)
    {
        Unload();
        _reader = reader;
        _volume = new VolumeSampleProvider(reader.ToSampleProvider()) { Volume = (float)_level };
    }

    public void Play()
    {
        if (_reader == null || _volume == null || IsPlaying) return;
        if (_reader.Position >= _reader.Length) _reader.Position = 0;
        // Open the output only for playback, so the current default device is used each time.
        if (_output?.PlaybackState != PlaybackState.Paused)
        {
            _output?.Dispose();
            _output = new WaveOutEvent();
            _output.Init(_volume);
        }
        _output.Play();
    }
    public void Pause() { if (IsPlaying) _output!.Pause(); }
    public void Stop()
    {
        _output?.Dispose(); _output = null;
        if (_reader != null) _reader.Position = 0;
    }
    public void Unload()
    {
        _output?.Dispose(); _output = null;
        _reader?.Dispose(); _reader = null;
        _volume = null;
    }
    public void Dispose() => Unload();
}
