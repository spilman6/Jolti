using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Jolti.Services;

public static class VoiceAudio
{
    public const int SampleRate = 24000;
    public const double MinimumSeconds = 6, MaximumSeconds = 30;

    /// <summary>Converts any audio Windows can decode to a 24 kHz mono WAV, keeping the first 30 seconds.</summary>
    public static byte[] ReadReference(string path)
    {
        try
        {
            using var reader = new AudioFileReader(path);
            ISampleProvider samples = reader.WaveFormat.Channels switch
            {
                1 => reader,
                2 => new StereoToMonoSampleProvider(reader),
                _ => throw new InvalidDataException("Use a mono or stereo recording.")
            };
            if (samples.WaveFormat.SampleRate != SampleRate) samples = new WdlResamplingSampleProvider(samples, SampleRate);
            using var output = new MemoryStream();
            WaveFileWriter.WriteWavFileToStream(output, samples.Take(TimeSpan.FromSeconds(MaximumSeconds)).ToWaveProvider16());
            return output.ToArray();
        }
        catch (Exception ex) when (ex is not InvalidDataException and not IOException and not UnauthorizedAccessException)
        {
            throw new InvalidDataException("That file could not be read as audio. Try a WAV, MP3 or M4A recording.", ex);
        }
    }

    /// <summary>Returns the length in seconds, or explains why the recording cannot be used.</summary>
    public static double ValidateReference(byte[] wav)
    {
        using var reader = new WaveFileReader(new MemoryStream(wav));
        var seconds = reader.TotalTime.TotalSeconds;
        if (seconds < MinimumSeconds) throw new InvalidDataException($"The recording is too short. Use at least {MinimumSeconds:0} seconds of clear speech; 10 to 20 works best.");
        var samples = reader.ToSampleProvider();
        var buffer = new float[SampleRate];
        var peak = 0f;
        for (int read; (read = samples.Read(buffer, 0, buffer.Length)) > 0;)
            for (var i = 0; i < read; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
        if (peak < 0.02f) throw new InvalidDataException("The recording is almost silent. Check your microphone and try again.");
        return seconds;
    }

    /// <summary>Exports as MP3 when the path ends in .mp3, otherwise copies the WAV.</summary>
    public static void Export(string source, string destination)
    {
        if (!Path.GetExtension(destination).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(source, destination, true);
            return;
        }
        MediaFoundationApi.Startup();
        using var reader = new AudioFileReader(source);
        // Windows' MP3 encoder does not accept 24 kHz input.
        var resampled = new WdlResamplingSampleProvider(reader, 44100).ToWaveProvider16();
        MediaFoundationEncoder.EncodeToMp3(resampled, destination, 128000);
    }

    /// <summary>Some Windows editions do not include an MP3 encoder.</summary>
    public static bool CanExportMp3 { get; } = DetectMp3();
    private static bool DetectMp3()
    {
        try
        {
            MediaFoundationApi.Startup();
            return MediaFoundationEncoder.SelectMediaType(AudioSubtypes.MFAudioFormat_MP3, new WaveFormat(44100, 16, 1), 128000) != null;
        }
        catch { return false; }
    }
}
