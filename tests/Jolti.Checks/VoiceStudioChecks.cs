using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using Jolti.Core;
using Jolti.Infrastructure;
using Jolti.Services;
using Jolti.ViewModels;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

internal static partial class Program
{
    private static byte[] Tone(double seconds, double gain = 0.3, int rate = VoiceAudio.SampleRate, int channels = 1)
    {
        using var stream = new MemoryStream();
        var signal = new SignalGenerator(rate, channels) { Gain = gain, Frequency = 220 }.Take(TimeSpan.FromSeconds(seconds));
        WaveFileWriter.WriteWavFileToStream(stream, signal.ToWaveProvider16());
        return stream.ToArray();
    }
    private static void Rejects<T>(Action action, string name) where T : Exception
    {
        try { action(); } catch (T) { Check(true, name); return; }
        throw new Exception(name);
    }

    private static void CheckVoiceServices(string root)
    {
        var single = NarrationScript.Split("Hello there. How are you?");
        Check(single.Count == 1 && single[0] == new ScriptSegment("Hello there. How are you?", 0), "Short script stays in one part without a trailing pause");
        var sentence = "This sentence is here to make the narration script long enough to split. ";
        var longScript = string.Concat(Enumerable.Repeat(sentence, 20)).Trim();
        var split = NarrationScript.Split(longScript);
        Check(split.Count > 1 && split.All(x => x.Text.Length <= NarrationScript.MaxSegmentLength && x.Text.EndsWith('.')), "Long script splits only at sentence ends");
        Check(string.Join(" ", split.Select(x => x.Text)) == longScript, "Splitting preserves every word in order");
        var paragraphs = NarrationScript.Split("First.\r\n\r\n***\nSecond.");
        Check(paragraphs.Count == 2 && paragraphs[0].PauseAfter > split[0].PauseAfter, "Paragraphs get longer pauses and symbol-only lines are skipped");
        var doctor = string.Concat(Enumerable.Repeat("Ask Dr. Smith about J. Doe, e.g. today. ", 12)).Trim();
        Check(NarrationScript.Split(doctor).All(x => x.Text.EndsWith("today.")), "Abbreviations and initials do not end a sentence");
        var clauses = NarrationScript.Split(string.Join(", ", Enumerable.Repeat("a long clause without a full stop", 20)));
        Check(clauses.Count > 1 && clauses.SkipLast(1).All(x => x.Text.EndsWith(',')), "Oversized sentence falls back to clause breaks");
        Check(NarrationScript.Split(new string('x', 900)).Sum(x => x.Text.Length) == 900, "Unbroken text is cut without losing characters");
        Check(NarrationScript.Split(" \n *** ").Count == 0 && NarrationScript.CountWords("It's two-part, 3 words -") == 4, "Empty scripts and word counts");
        Check(NarrationScript.GenerationSeconds(single, VoiceEngines.Standard) > NarrationScript.GenerationSeconds(single, VoiceEngines.Turbo), "Standard estimate is slower than Turbo");

        var source = Path.Combine(root, "stereo.wav");
        File.WriteAllBytes(source, Tone(40, rate: 44100, channels: 2));
        var imported = VoiceAudio.ReadReference(source);
        using (var reader = new WaveFileReader(new MemoryStream(imported)))
            Check(reader.WaveFormat.SampleRate == 24000 && reader.WaveFormat.Channels == 1 && Math.Abs(reader.TotalTime.TotalSeconds - 30) < .1, "Import converts to 24 kHz mono and keeps 30 seconds");
        Rejects<InvalidDataException>(() => VoiceAudio.ValidateReference(Tone(3)), "Too-short voice recording rejected");
        Rejects<InvalidDataException>(() => VoiceAudio.ValidateReference(Tone(8, 0)), "Silent voice recording rejected");
        var garbage = Path.Combine(root, "notes.m4a"); File.WriteAllText(garbage, "not audio");
        Rejects<InvalidDataException>(() => VoiceAudio.ReadReference(garbage), "Non-audio import gives an actionable error");
        if (VoiceAudio.CanExportMp3)
        {
            var speech = Path.Combine(root, "speech.wav"); File.WriteAllBytes(speech, Tone(7));
            var mp3 = Path.Combine(root, "speech.mp3");
            VoiceAudio.Export(speech, mp3);
            using var reader = new AudioFileReader(mp3);
            Check(Math.Abs(reader.TotalTime.TotalSeconds - 7) < .3, "MP3 export decodes at full length");
        }

        var store = new VoiceStudioStorage(Path.Combine(root, "voice-store"));
        var profile = new VoiceProfile(Guid.NewGuid(), "Mine", DateTimeOffset.Now, 8, DateTimeOffset.Now);
        store.AddProfile(profile, Tone(8));
        Check(store.LoadProfiles().Single() == profile && File.Exists(store.ProfilePath(profile.Id)), "Voice profile round trip");
        store.DeleteProfile(profile.Id);
        Check(store.LoadProfiles().Count == 0 && !File.Exists(store.ProfilePath(profile.Id)), "Deleting a voice profile removes its recording");
        Check(VoiceStudioStorage.DefaultDirectory.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StringComparison.OrdinalIgnoreCase), "Voice data lives under LocalAppData");
        using var missing = new ChatterboxVoiceEngine(root, Path.Combine(root, "missing", "python.exe"));
        Check(missing.Problem?.Contains("Chatterbox") == true && missing.ProcessId == null, "Missing Chatterbox is reported without starting a process");
    }

    private static VoiceStudioViewModel CheckVoiceStudio(string root, ISettingsStore settings)
    {
        var store = new VoiceStudioStorage(Path.Combine(root, "voice-studio"));
        var engine = new TestVoiceEngine(store); var recorder = new TestVoiceRecorder(); var preview = new TestPreview();
        using (var unavailable = new VoiceStudioViewModel(store, new TestVoiceEngine(store) { Problem = "Not installed" }, recorder, preview, settings))
            Check(unavailable.HasError && unavailable.Message == "Not installed" && !unavailable.GenerateCommand.CanExecute(null), "Missing engine explains itself and disables generation");

        var studio = new VoiceStudioViewModel(store, engine, recorder, preview, settings);
        Check(studio.IsTurbo && !studio.GenerateCommand.CanExecute(null), "Turbo is the default engine; a voice is required first");
        recorder.Wav = Tone(2);
        studio.ToggleRecordingCommand.Execute(null);
        Check(studio.IsRecording && !recorder.AutoStop, "Voice sample recording ignores pauses");
        studio.ToggleRecordingCommand.Execute(null); PumpUntil(() => !studio.IsRecording);
        Check(studio.HasError && !studio.HasSample, "Short recording is rejected with guidance");
        recorder.Wav = Tone(8);
        studio.ToggleRecordingCommand.Execute(null); studio.ToggleRecordingCommand.Execute(null); PumpUntil(() => studio.HasSample && !studio.IsRecording);
        studio.ProfileName = "My voice";
        Check(!studio.SaveProfileCommand.CanExecute(null), "Voice cannot be saved without consent");
        studio.SaveProfileCommand.Execute(null);
        Check(store.LoadProfiles().Count == 0, "Consent is enforced when saving, not only in the button");
        studio.ConsentConfirmed = true; studio.SaveProfileCommand.Execute(null);
        Check(store.LoadProfiles().Single().Name == "My voice" && studio.SelectedProfile?.Name == "My voice" && !studio.HasSample && !studio.ConsentConfirmed, "Confirmed voice is saved, selected, and consent resets");

        studio.Script = "Hello from Voice Studio.";
        studio.Exaggeration = 0.9; studio.GenerateCommand.Execute(null);
        Check(studio.HasJobs && engine.Requests.Single().Options == new VoiceOptions(VoiceEngines.Turbo, 0.8), "Turbo requests omit Standard-only settings");
        engine.Progress!.Report(new(VoiceStage.Generating, 0.5, 1, 1)); PumpUntil(() => studio.Jobs[0].Percent == 50);
        Check(studio.Jobs[0].TimeText.Contains("Elapsed") && studio.Jobs[0].TimeText.Contains("left"), "Progress shows elapsed and remaining time");
        studio.IsStandard = true; studio.GenerateCommand.Execute(null);
        Check(studio.Jobs.Count == 2 && engine.Requests[1].Options is { Engine: VoiceEngines.Standard, Exaggeration: 0.9 }, "A second generation queues with Standard settings");
        studio.DeleteProfileCommand.Execute(null);
        Check(studio.HasError && store.LoadProfiles().Count == 1, "A voice in use cannot be deleted");
        studio.Jobs[1].CancelCommand.Execute(null); PumpUntil(() => studio.Jobs.Count == 1);
        Check(studio.Message.Contains("canceled") && store.LoadGenerations().Count == 0, "Canceling one generation keeps the other running");
        engine.Finish(0); PumpUntil(() => !studio.HasJobs);
        Check(store.LoadGenerations().Single().Script == studio.Script && studio.CurrentGeneration?.Id == store.LoadGenerations()[0].Id && !preview.IsPlaying, "Finished speech is saved and loaded without autoplay");
        studio.PlayPauseCommand.Execute(null); studio.PreviewPosition = 3; studio.Volume = .4;
        Check(preview is { IsPlaying: true, Position: 3, Volume: .4 } && studio.PlayButtonText == "Pause", "Preview plays, seeks and changes volume");
        studio.PlayPauseCommand.Execute(null); studio.StopCommand.Execute(null);
        Check(!preview.IsPlaying && preview.Position == 0, "Preview pauses and stops");
        studio.RegenerateCommand.Execute(null);
        Check(engine.Requests[^1].Options.Engine == VoiceEngines.Turbo && engine.Requests[^1].Id != engine.Requests[0].Id, "Regenerate repeats the original engine and settings as a new take");
        engine.Fail(2, "Test engine failure"); PumpUntil(() => !studio.HasJobs);
        Check(studio.HasError && studio.Message == "Test engine failure" && studio.GenerateCommand.CanExecute(null), "Engine failure is shown and can be retried");
        var exported = Path.Combine(root, "exported.wav");
        var export = studio.ExportAsync(studio.CurrentGeneration!, exported); PumpUntil(() => export.IsCompleted);
        Check(File.Exists(exported) && !studio.HasError, "WAV export");
        using (var reloaded = new VoiceStudioViewModel(store, new TestVoiceEngine(store), new TestVoiceRecorder(), new TestPreview(), settings))
            Check(reloaded.Profiles.Count == 1 && reloaded.Generations.Count == 1, "Voices and generations reload at startup");
        var generation = studio.Generations.Single();
        studio.DeleteGenerationCommand.Execute(generation);
        Check(!File.Exists(store.GenerationPath(generation.Id)) && store.LoadGenerations().Count == 0 && !studio.HasPreview, "Deleting a generation removes its audio and closes the player");

        // Leave representative content for the page renders.
        studio.IsTurbo = true;
        studio.Script = "Welcome to the course. This week we will build our first desktop application, one small step at a time.";
        studio.GenerateCommand.Execute(null); engine.Finish(3); PumpUntil(() => !studio.HasJobs);
        studio.GenerateCommand.Execute(null);
        engine.Progress!.Report(new(VoiceStage.Generating, 0.42, 1, 1)); PumpUntil(() => studio.Jobs[0].Percent == 42);
        return studio;
    }

    /// <summary>Optional: real Chatterbox models. Run with: --voice path-to-reference-audio</summary>
    private static int RunVoiceIntegration(string reference)
    {
        // Not under artifacts: the repository may be in a synced folder, and this is someone's voice.
        var root = Path.Combine(LocalStorage.DataDirectory, "voice-checks", Guid.NewGuid().ToString("N"));
        var store = new VoiceStudioStorage(root);
        var profile = new VoiceProfile(Guid.NewGuid(), "Integration", DateTimeOffset.Now, 0, DateTimeOffset.Now);
        store.AddProfile(profile, VoiceAudio.ReadReference(Path.GetFullPath(reference)));
        using var engine = new ChatterboxVoiceEngine(root);
        Check(engine.Problem == null, "Chatterbox environment found");
        var segments = NarrationScript.Split("Hi, this is a quick test of Voice Studio.\nThe second part follows a short pause.");
        Task<double> Generate(string name, VoiceRequest request, CancellationToken token = default, Action<VoiceProgress>? onProgress = null)
        {
            var last = "";
            return engine.GenerateAsync(request, new InlineProgress(p =>
            {
                var line = $"{p.Stage} part {p.Segment}/{p.SegmentCount} ahead {p.JobsAhead}";
                if (line != last) Console.WriteLine($"  [{name}] {last = line} {p.Fraction:P0}");
                onProgress?.Invoke(p);
            }), token);
        }
        VoiceRequest Request(string engineName) => new(Guid.NewGuid(), profile.Id, new(engineName), segments);
        double ServiceGb() => Process.GetProcessesByName("python").Where(x => { try { return x.StartTime > Process.GetCurrentProcess().StartTime; } catch { return false; } }).Sum(x => x.PrivateMemorySize64) / Math.Pow(2, 30);

        var clock = Stopwatch.StartNew();
        var turbo = Request(VoiceEngines.Turbo); var queued = Request(VoiceEngines.Turbo);
        var highest = 0.0; var ordered = true; var sawQueue = false;
        using var cancelQueued = new CancellationTokenSource();
        var first = Generate("turbo", turbo, default, p => { ordered &= p.Fraction >= highest; highest = p.Fraction; });
        while (engine.ProcessId == null) Thread.Sleep(50);
        var second = Generate("queued", queued, cancelQueued.Token, p => { if (p is { Stage: VoiceStage.Queued, JobsAhead: 1 }) { sawQueue = true; cancelQueued.Cancel(); } });
        Rejects<OperationCanceledException>(() => second.GetAwaiter().GetResult(), "A waiting generation can be canceled");
        Check(sawQueue, "Second generation waited behind the first");

        var port = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Where(x => IPAddress.IsLoopback(x.RemoteEndPoint.Address)).Select(x => x.RemoteEndPoint.Port).Distinct()
            .First(x => { try { using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) }; return probe.GetAsync($"http://127.0.0.1:{x}/health").Result.StatusCode == HttpStatusCode.Unauthorized; } catch { return false; } });
        Check(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(x => x.Port == port).All(x => x.Address.Equals(IPAddress.Loopback)), "Service listens on 127.0.0.1 only and rejects requests without the token");

        var seconds = first.GetAwaiter().GetResult();
        Console.WriteLine($"  Turbo: {clock.Elapsed.TotalSeconds:0}s including startup for {seconds:0.0}s of audio, service memory {ServiceGb():0.0} GB");
        using (var audio = new WaveFileReader(store.GenerationPath(turbo.Id)))
            Check(Math.Abs(audio.TotalTime.TotalSeconds - seconds) < .05 && seconds > 2 && ordered, "Turbo writes one combined WAV with steady progress");
        Check(!File.Exists(store.GenerationPath(queued.Id)), "Canceled generation leaves no audio");

        clock.Restart();
        var warm = Generate("warm", Request(VoiceEngines.Turbo)).GetAwaiter().GetResult();
        Console.WriteLine($"  Turbo warm: {clock.Elapsed.TotalSeconds:0}s for {warm:0.0}s of audio");

        using var cancelRunning = new CancellationTokenSource();
        var standardMemory = 0.0;
        var standard = Request(VoiceEngines.Standard);
        Rejects<OperationCanceledException>(() => Generate("standard", standard, cancelRunning.Token, p =>
        {
            if (p is { Stage: VoiceStage.Generating, Fraction: > .03 } && !cancelRunning.IsCancellationRequested) { standardMemory = ServiceGb(); cancelRunning.Cancel(); }
        }).GetAwaiter().GetResult(), "A running generation can be canceled");
        Console.WriteLine($"  Standard loaded after Turbo: service memory {standardMemory:0.0} GB");
        clock.Restart();
        var afterCancel = Generate("after-cancel", new(Guid.NewGuid(), profile.Id, new(VoiceEngines.Standard), [new("Short test.", 0)])).GetAwaiter().GetResult();
        Console.WriteLine($"  Standard after cancel: {clock.Elapsed.TotalSeconds:0}s for {afterCancel:0.0}s of audio");
        Check(afterCancel > .3, "Standard engine works after a cancellation");

        var process = Process.GetProcessById(engine.ProcessId!.Value);
        clock.Restart();
        engine.Dispose();
        // Windows can take a moment to release several gigabytes after the process is killed.
        while (ServiceGb() > 0 && clock.Elapsed.TotalSeconds < 15) Thread.Sleep(100);
        Console.WriteLine($"  Service gone after {clock.Elapsed.TotalSeconds:0.0}s");
        Check(process.WaitForExit(1000) && ServiceGb() == 0, "Service and its model stop with Jolti");
        store.DeleteProfile(profile.Id);
        Console.WriteLine($"PASS: {_checks} voice integration checks. Audio: {root}");
        return 0;
    }

    private sealed class InlineProgress(Action<VoiceProgress> report) : IProgress<VoiceProgress> { public void Report(VoiceProgress value) => report(value); }
    private sealed class TestVoiceEngine(IVoiceStudioStore store) : IVoiceEngine
    {
        private readonly List<TaskCompletionSource<double>> _results = [];
        public List<VoiceRequest> Requests = [];
        public IProgress<VoiceProgress>? Progress;
        public string? Problem { get; init; }
        public Task<double> GenerateAsync(VoiceRequest request, IProgress<VoiceProgress> progress, CancellationToken token)
        {
            var result = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => result.TrySetCanceled(token));
            Requests.Add(request); _results.Add(result); Progress = progress;
            return result.Task;
        }
        public void Finish(int index)
        {
            var path = store.GenerationPath(Requests[index].Id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Tone(7));
            _results[index].SetResult(7);
        }
        public void Fail(int index, string message) => _results[index].SetException(new InvalidOperationException(message));
        public void Dispose() { }
    }
    private sealed class TestVoiceRecorder : IAudioRecorder
    {
        public byte[] Wav = []; public bool AutoStop;
        public event Action<Exception>? Failed { add { } remove { } }
        public event Action? SilenceDetected { add { } remove { } }
        public IReadOnlyList<Microphone> GetMicrophones() => [];
        public void Start(int microphoneId, bool autoStopOnSilence = true) => AutoStop = autoStopOnSilence;
        public Task<byte[]> StopAsync() => Task.FromResult(Wav.ToArray());
        public void Dispose() { }
    }
    private sealed class TestPreview : IAudioPreview
    {
        public bool IsPlaying { get; private set; }
        public double Duration { get; private set; }
        public double Position { get; set; }
        public double Volume { get; set; } = 1;
        public void Load(string path) => Load(File.ReadAllBytes(path));
        public void Load(byte[] wav) { Unload(); Duration = 7; }
        public void Unload() { IsPlaying = false; Duration = Position = 0; }
        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void Stop() { IsPlaying = false; Position = 0; }
        public void Dispose() { }
    }
}
