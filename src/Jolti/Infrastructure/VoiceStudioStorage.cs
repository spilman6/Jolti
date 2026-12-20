using Jolti.Core;

namespace Jolti.Infrastructure;

/// <summary>Voice profiles and generated speech, stored only under the user's LocalAppData.</summary>
public sealed class VoiceStudioStorage(string directory) : IVoiceStudioStore
{
    public static string DefaultDirectory => Path.Combine(LocalStorage.DataDirectory, "voice-studio");
    private string ProfilesJson => Path.Combine(directory, "profiles.json");
    private string GenerationsJson => Path.Combine(directory, "generations.json");
    public string ProfilePath(Guid id) => Path.Combine(directory, "profiles", id + ".wav");
    public string GenerationPath(Guid id) => Path.Combine(directory, "generations", id + ".wav");

    public IReadOnlyList<VoiceProfile> LoadProfiles() => LocalStorage.Read(ProfilesJson, new List<VoiceProfile>());
    public void AddProfile(VoiceProfile profile, byte[] wav)
    {
        var profiles = LocalStorage.Read(ProfilesJson, new List<VoiceProfile>());
        var path = ProfilePath(profile.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllBytes(path, wav);
            LocalStorage.Write(ProfilesJson, profiles.Append(profile).ToList());
        }
        catch { File.Delete(path); throw; }
    }
    public void DeleteProfile(Guid id)
    {
        // Remove the recording first: a failed delete must not hide a voice that is still on disk.
        var profiles = LocalStorage.Read(ProfilesJson, new List<VoiceProfile>());
        DeleteFile(ProfilePath(id));
        LocalStorage.Write(ProfilesJson, profiles.Where(x => x.Id != id).ToList());
    }

    public IReadOnlyList<VoiceGeneration> LoadGenerations() => LocalStorage.Read(GenerationsJson, new List<VoiceGeneration>());
    public void AddGeneration(VoiceGeneration generation)
    {
        var generations = LocalStorage.Read(GenerationsJson, new List<VoiceGeneration>());
        generations.Insert(0, generation);
        LocalStorage.Write(GenerationsJson, generations);
    }
    public void DeleteGeneration(Guid id)
    {
        var generations = LocalStorage.Read(GenerationsJson, new List<VoiceGeneration>());
        DeleteFile(GenerationPath(id));
        LocalStorage.Write(GenerationsJson, generations.Where(x => x.Id != id).ToList());
    }
    private static void DeleteFile(string path) { if (File.Exists(path)) File.Delete(path); }
}
