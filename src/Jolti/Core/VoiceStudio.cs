namespace Jolti.Core;

public static class VoiceEngines
{
    public const string Turbo = "Turbo";
    public const string Standard = "Standard";
}

/// <summary>Exaggeration and Pace apply to the Standard engine only.</summary>
public sealed record VoiceOptions(string Engine, double Temperature = 0.8, double Exaggeration = 0.5, double Pace = 0.5);
public sealed record VoiceProfile(Guid Id, string Name, DateTimeOffset Created, double Seconds, DateTimeOffset ConsentConfirmed);
public sealed record VoiceGeneration(Guid Id, DateTimeOffset Date, Guid ProfileId, string VoiceName, VoiceOptions Options, double Seconds, string Script)
{
    public string Summary => $"{Date.LocalDateTime:MMM d, yyyy · h:mm tt}  ·  {VoiceName}  ·  {Options.Engine}  ·  {TimeSpan.FromSeconds(Seconds):m\\:ss}";
}
public sealed record ScriptSegment(string Text, double PauseAfter);
public sealed record VoiceRequest(Guid Id, Guid ProfileId, VoiceOptions Options, IReadOnlyList<ScriptSegment> Segments);

public enum VoiceStage { Starting, Queued, Loading, Preparing, Generating }
public sealed record VoiceProgress(VoiceStage Stage, double Fraction = 0, int Segment = 0, int SegmentCount = 0, int JobsAhead = 0);

public interface IVoiceEngine : IDisposable
{
    /// <summary>Why generation is unavailable, or null when the local engine is installed.</summary>
    string? Problem { get; }
    /// <summary>Writes the finished WAV to the Voice Studio store and returns its length in seconds.</summary>
    Task<double> GenerateAsync(VoiceRequest request, IProgress<VoiceProgress> progress, CancellationToken cancellationToken);
}

public interface IVoiceStudioStore
{
    IReadOnlyList<VoiceProfile> LoadProfiles();
    void AddProfile(VoiceProfile profile, byte[] wav);
    void DeleteProfile(Guid id);
    string ProfilePath(Guid id);
    IReadOnlyList<VoiceGeneration> LoadGenerations();
    void AddGeneration(VoiceGeneration generation);
    void DeleteGeneration(Guid id);
    string GenerationPath(Guid id);
}

public interface IAudioPreview : IDisposable
{
    void Load(string path);
    void Load(byte[] wav);
    void Unload();
    void Play();
    void Pause();
    void Stop();
    bool IsPlaying { get; }
    double Duration { get; }
    double Position { get; set; }
    double Volume { get; set; }
}
