using System.Collections.ObjectModel;
using System.Windows.Threading;
using Jolti.Core;
using Jolti.Services;

namespace Jolti.ViewModels;

public sealed class VoiceStudioViewModel : ObservableObject, IDisposable
{
    private const string SampleTitle = "New recording";
    private readonly IVoiceStudioStore _store;
    private readonly IVoiceEngine _engine;
    private readonly IAudioRecorder _recorder;
    private readonly IAudioPreview _preview;
    private readonly ISettingsStore _settings;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private DateTime _recordingStarted;
    private bool _isRecording, _stoppingRecording, _importing, _exporting, _consent, _hasError;
    private byte[]? _sample;
    private double _sampleSeconds;
    private string _profileName = "", _script = "", _engineName = VoiceEngines.Turbo, _message = "", _previewTitle = "";
    private double _temperature = 0.8, _exaggeration = 0.5, _pace = 0.5;
    private VoiceProfile? _selectedProfile;
    private VoiceGeneration? _current;
    private IReadOnlyList<ScriptSegment> _segments = [];

    public ObservableCollection<VoiceProfile> Profiles { get; } = [];
    public ObservableCollection<VoiceJob> Jobs { get; } = [];
    public ObservableCollection<VoiceGeneration> Generations { get; } = [];

    public RelayCommand ToggleRecordingCommand { get; }
    public RelayCommand PreviewSampleCommand { get; }
    public RelayCommand DiscardSampleCommand { get; }
    public RelayCommand SaveProfileCommand { get; }
    public RelayCommand PreviewProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public RelayCommand GenerateCommand { get; }
    public RelayCommand RegenerateCommand { get; }
    public RelayCommand PlayPauseCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand PlayGenerationCommand { get; }
    public RelayCommand DeleteGenerationCommand { get; }

    public VoiceStudioViewModel(IVoiceStudioStore store, IVoiceEngine engine, IAudioRecorder recorder, IAudioPreview preview, ISettingsStore settings)
    {
        (_store, _engine, _recorder, _preview, _settings) = (store, engine, recorder, preview, settings);
        ToggleRecordingCommand = new(async _ => await ToggleRecordingAsync(), () => !_stoppingRecording && !_importing);
        PreviewSampleCommand = new(_ => Guard(() => { _preview.Load(_sample!); StartPreview(SampleTitle); }), () => HasSample);
        DiscardSampleCommand = new(_ => Guard(() => { ClearSample(); Say("Recording discarded."); }), () => HasSample);
        SaveProfileCommand = new(_ => Guard(SaveProfile), () => HasSample && ConsentConfirmed && !string.IsNullOrWhiteSpace(ProfileName));
        PreviewProfileCommand = new(_ => Guard(() =>
        {
            _preview.Load(_store.ProfilePath(SelectedProfile!.Id));
            StartPreview(SelectedProfile.Name + " · reference recording");
        }), () => SelectedProfile != null);
        DeleteProfileCommand = new(_ => Guard(DeleteProfile), () => SelectedProfile != null);
        GenerateCommand = new(async _ => await GenerateAsync(SelectedProfile!, Options, Script), () => SelectedProfile != null && _segments.Count > 0 && EngineProblem == null);
        RegenerateCommand = new(async _ =>
        {
            if (_current is { } last && Profiles.FirstOrDefault(x => x.Id == last.ProfileId) is { } profile)
                await GenerateAsync(profile, last.Options, last.Script);
        }, () => _current != null && EngineProblem == null && Profiles.Any(x => x.Id == _current.ProfileId));
        PlayPauseCommand = new(_ => Guard(() => { if (_preview.IsPlaying) _preview.Pause(); else _preview.Play(); RefreshPreview(); }), () => HasPreview);
        StopCommand = new(_ => Guard(() => { _preview.Stop(); RefreshPreview(); }), () => HasPreview);
        PlayGenerationCommand = new(p => Guard(() =>
        {
            if (p is not VoiceGeneration generation) return;
            LoadGeneration(generation); _preview.Play(); RefreshPreview();
        }));
        DeleteGenerationCommand = new(p => Guard(() =>
        {
            if (p is not VoiceGeneration generation) return;
            if (_current?.Id == generation.Id) ClosePreview();
            _store.DeleteGeneration(generation.Id);
            Generations.Remove(generation);
            Say("Generation deleted.");
        }));
        _recorder.Failed += OnRecorderFailed;
        _timer.Tick += OnTick;
        _timer.Start();
        Say(EngineProblem ?? "Choose a voice, write a script, then generate.", EngineProblem != null);
        Guard(() => { foreach (var generation in _store.LoadGenerations()) Generations.Add(generation); });
        Guard(() =>
        {
            foreach (var profile in _store.LoadProfiles()) Profiles.Add(profile);
            SelectedProfile = Profiles.FirstOrDefault();
        });
    }

    // Status
    public string? EngineProblem => _engine.Problem;
    public string Message { get => _message; private set => Set(ref _message, value); }
    public bool HasError { get => _hasError; private set => Set(ref _hasError, value); }
    private void Say(string message, bool error = false) { Message = message; HasError = error; }
    private void Guard(Action action) { try { action(); } catch (Exception ex) { Say(ex.Message, true); } }

    // Voice profile
    public bool IsRecording { get => _isRecording; private set { Set(ref _isRecording, value); Notify(nameof(RecordButtonText)); } }
    public string RecordButtonText => IsRecording ? "Stop recording" : "Record my voice";
    public string RecordingTime => $"{(DateTime.UtcNow - _recordingStarted).TotalSeconds:0} of {VoiceAudio.MaximumSeconds:0} seconds";
    public double RecordingLevel => IsRecording && _recorder is IAudioLevelSource source ? Math.Min(1, source.LatestRms * 5) : 0;
    public bool HasSample => _sample != null;
    public string SampleDescription => HasSample ? $"New recording · {_sampleSeconds:0.0} seconds" : "";
    public string ProfileName { get => _profileName; set { Set(ref _profileName, value); SaveProfileCommand.Refresh(); } }
    public bool ConsentConfirmed { get => _consent; set { Set(ref _consent, value); SaveProfileCommand.Refresh(); } }
    public bool HasProfiles => Profiles.Count > 0;
    public VoiceProfile? SelectedProfile
    {
        get => _selectedProfile;
        set { Set(ref _selectedProfile, value); Notify(nameof(HasProfiles)); RefreshCommands(); }
    }

    private async Task ToggleRecordingAsync()
    {
        if (IsRecording) { await FinishRecordingAsync(); return; }
        Guard(() =>
        {
            ClosePreview();
            _recorder.Start(_settings.Load().MicrophoneId, false);
            _recordingStarted = DateTime.UtcNow;
            IsRecording = true;
            Say("Recording. Read a few sentences in your natural voice; 10 to 20 seconds works best.");
        });
    }
    private async Task FinishRecordingAsync()
    {
        if (!IsRecording || _stoppingRecording) return;
        _stoppingRecording = true; ToggleRecordingCommand.Refresh();
        try { SetSample(await _recorder.StopAsync()); }
        catch (Exception ex) { Say(ex.Message, true); }
        finally { _stoppingRecording = false; IsRecording = false; ToggleRecordingCommand.Refresh(); }
    }
    private void OnRecorderFailed(Exception error) => _timer.Dispatcher.BeginInvoke(new Action(async () =>
    {
        if (!IsRecording) return;
        await FinishRecordingAsync();
        Say("Microphone capture failed. Check Windows microphone permissions and device connection. " + error.Message, true);
    }));
    public async Task ImportSampleAsync(string path)
    {
        if (IsRecording || _importing) return;
        _importing = true; ToggleRecordingCommand.Refresh();
        Say("Reading the recording…");
        try
        {
            SetSample(await Task.Run(() => VoiceAudio.ReadReference(path)));
            if (ProfileName.Length == 0) ProfileName = Path.GetFileNameWithoutExtension(path);
        }
        catch (Exception ex) { Say(ex.Message, true); }
        finally { _importing = false; ToggleRecordingCommand.Refresh(); }
    }
    private void SetSample(byte[] wav)
    {
        var seconds = VoiceAudio.ValidateReference(wav);
        if (_previewTitle == SampleTitle) ClosePreview();
        (_sample, _sampleSeconds) = (wav, seconds);
        ConsentConfirmed = false; // Consent applies to one specific recording.
        RefreshSample();
        Say("Recording ready. Preview it, name it, and confirm consent to save the profile.");
    }
    private void ClearSample()
    {
        if (_previewTitle == SampleTitle) ClosePreview();
        if (_sample != null) Array.Clear(_sample);
        _sample = null; ConsentConfirmed = false; ProfileName = "";
        RefreshSample();
    }
    private void RefreshSample()
    {
        Notify(nameof(HasSample)); Notify(nameof(SampleDescription));
        PreviewSampleCommand.Refresh(); DiscardSampleCommand.Refresh(); SaveProfileCommand.Refresh();
    }
    private void SaveProfile()
    {
        if (_sample == null || !ConsentConfirmed) return;
        var name = ProfileName.Trim();
        if (Profiles.Any(x => x.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase))) throw new InvalidOperationException("A voice profile with that name already exists.");
        var now = DateTimeOffset.Now;
        var profile = new VoiceProfile(Guid.NewGuid(), name, now, _sampleSeconds, now);
        _store.AddProfile(profile, _sample);
        Profiles.Add(profile); SelectedProfile = profile;
        ClearSample();
        Say($"Voice profile “{name}” saved on this device.");
    }
    private void DeleteProfile()
    {
        if (SelectedProfile is not { } profile) return;
        if (Jobs.Any(x => x.Request.ProfileId == profile.Id)) throw new InvalidOperationException("This voice is being used. Cancel its generations first.");
        ClosePreview(); // Releases the recording if it is playing.
        _store.DeleteProfile(profile.Id);
        Profiles.Remove(profile); SelectedProfile = Profiles.FirstOrDefault();
        Say($"Voice profile “{profile.Name}” and its recording were deleted.");
    }

    // Voice engine
    public bool IsTurbo { get => _engineName == VoiceEngines.Turbo; set { if (value) SelectEngine(VoiceEngines.Turbo); } }
    public bool IsStandard { get => _engineName == VoiceEngines.Standard; set { if (value) SelectEngine(VoiceEngines.Standard); } }
    private void SelectEngine(string engine) { _engineName = engine; Notify(nameof(IsTurbo)); Notify(nameof(IsStandard)); Notify(nameof(ScriptSummary)); }
    public double Temperature { get => _temperature; set => Set(ref _temperature, value); }
    public double Exaggeration { get => _exaggeration; set => Set(ref _exaggeration, value); }
    public double Pace { get => _pace; set => Set(ref _pace, value); }
    private VoiceOptions Options => IsTurbo ? new(_engineName, Temperature) : new(_engineName, Temperature, Exaggeration, Pace);

    // Script
    public string Script
    {
        get => _script;
        set
        {
            _segments = NarrationScript.Split(value);
            Set(ref _script, value); Notify(nameof(ScriptSummary)); GenerateCommand.Refresh();
        }
    }
    public string ScriptSummary
    {
        get
        {
            var counts = $"{Script.Length:N0} characters  ·  {NarrationScript.CountWords(Script):N0} words";
            if (_segments.Count == 0) return counts;
            var parts = _segments.Count == 1 ? "" : $"  ·  {_segments.Count} parts";
            return $"{counts}  ·  about {NarrationScript.Describe(NarrationScript.NarrationSeconds(_segments))} of audio{parts}\n" +
                $"Roughly {NarrationScript.Describe(NarrationScript.GenerationSeconds(_segments, _engineName))} to generate with {_engineName}, plus up to a minute when the model has to load.";
        }
    }

    // Generation
    public bool HasJobs => Jobs.Count > 0;
    public string GenerateButtonText => HasJobs ? "Add to queue" : "Generate speech";
    private async Task GenerateAsync(VoiceProfile profile, VoiceOptions options, string script)
    {
        var job = new VoiceJob(new VoiceRequest(Guid.NewGuid(), profile.Id, options, NarrationScript.Split(script)), profile.Name, _lifetime.Token);
        Jobs.Add(job); RefreshJobs();
        Say(Jobs.Count > 1 ? "Added to the queue." : "Generating on this device. You can keep using Jolti.");
        try
        {
            var seconds = await _engine.GenerateAsync(job.Request, new Progress<VoiceProgress>(job.Report), job.Token);
            var generation = new VoiceGeneration(job.Request.Id, DateTimeOffset.Now, profile.Id, profile.Name, options, seconds, script);
            _store.AddGeneration(generation);
            Generations.Insert(0, generation);
            Say($"Speech ready: {NarrationScript.Describe(seconds)} of audio.");
            // Do not interrupt something the user is already listening to or recording.
            if (!_preview.IsPlaying && !IsRecording) LoadGeneration(generation);
        }
        catch (OperationCanceledException) { Say("Generation canceled."); }
        catch (Exception ex) { Say(ex.Message, true); }
        finally { Jobs.Remove(job); job.Dispose(); RefreshJobs(); }
    }
    private void RefreshJobs() { Notify(nameof(HasJobs)); Notify(nameof(GenerateButtonText)); }

    // Preview and export
    public bool HasPreview => _previewTitle.Length > 0;
    public bool HasGenerationPreview => _current != null;
    public bool CanExport => !_exporting;
    public bool CanExportMp3 => VoiceAudio.CanExportMp3;
    public VoiceGeneration? CurrentGeneration => _current;
    public string PreviewTitle => _previewTitle;
    public string PlayButtonText => _preview.IsPlaying ? "Pause" : "Play";
    public double PreviewDuration => Math.Max(0.1, _preview.Duration);
    public double PreviewPosition { get => _preview.Position; set { Guard(() => _preview.Position = value); Notify(); Notify(nameof(PreviewTime)); } }
    public string PreviewTime => $"{TimeSpan.FromSeconds(_preview.Position):m\\:ss} / {TimeSpan.FromSeconds(_preview.Duration):m\\:ss}";
    public double Volume { get => _preview.Volume; set { _preview.Volume = value; Notify(); } }
    private void LoadGeneration(VoiceGeneration generation)
    {
        var path = _store.GenerationPath(generation.Id);
        if (!File.Exists(path)) throw new FileNotFoundException("That audio file is no longer on this device.");
        _preview.Load(path);
        SetPreview($"{generation.VoiceName} · {generation.Options.Engine}", generation);
    }
    private void StartPreview(string title) { SetPreview(title, null); _preview.Play(); RefreshPreview(); }
    private void SetPreview(string title, VoiceGeneration? generation)
    {
        _previewTitle = title; _current = generation;
        Notify(nameof(PreviewTitle)); Notify(nameof(HasPreview)); Notify(nameof(HasGenerationPreview)); Notify(nameof(PreviewDuration));
        RefreshPreview(); RefreshCommands();
    }
    private void ClosePreview() { _preview.Unload(); SetPreview("", null); }
    private void RefreshPreview() { Notify(nameof(PlayButtonText)); Notify(nameof(PreviewPosition)); Notify(nameof(PreviewTime)); }
    public async Task ExportAsync(VoiceGeneration generation, string destination)
    {
        if (_exporting) return;
        _exporting = true; Notify(nameof(CanExport));
        try
        {
            var source = _store.GenerationPath(generation.Id);
            await Task.Run(() => VoiceAudio.Export(source, destination));
            Say("Exported to " + destination);
        }
        catch (Exception ex) { Say("Export failed. " + ex.Message, true); }
        finally { _exporting = false; Notify(nameof(CanExport)); }
    }

    private void RefreshCommands()
    {
        PreviewProfileCommand.Refresh(); DeleteProfileCommand.Refresh(); GenerateCommand.Refresh();
        RegenerateCommand.Refresh(); PlayPauseCommand.Refresh(); StopCommand.Refresh();
    }
    private async void OnTick(object? sender, EventArgs e)
    {
        foreach (var job in Jobs) job.Refresh();
        if (HasPreview) RefreshPreview();
        if (!IsRecording) return;
        Notify(nameof(RecordingTime)); Notify(nameof(RecordingLevel));
        if ((DateTime.UtcNow - _recordingStarted).TotalSeconds >= VoiceAudio.MaximumSeconds) await FinishRecordingAsync();
    }
    public void Dispose()
    {
        _timer.Stop(); _timer.Tick -= OnTick;
        _recorder.Failed -= OnRecorderFailed;
        _lifetime.Cancel();
        _engine.Dispose(); _preview.Dispose(); _recorder.Dispose();
    }
}
