using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Jolti.Core;
using Jolti.Infrastructure;
using Jolti.Services;
using Jolti.ViewModels;
using Jolti.Views;
using System.IO;

internal static partial class Program
{
    private static int _checks;
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--voice", var reference]) return RunVoiceIntegration(reference);
            var root = Path.GetFullPath(Path.Combine("artifacts", "checks", Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(root);
            using (var cue = new NAudio.Wave.AudioFileReader(Path.Combine(AppContext.BaseDirectory, "Assets", "bloop.mp3")))
            {
                var samples = new float[4096];
                Check(cue.TotalTime.TotalSeconds > 0 && cue.TotalTime.TotalSeconds < 10 && cue.Read(samples, 0, samples.Length) > 0, "Bundled bloop decodes as a short local audio cue");
            }
            var cursorShows = 0;
            var cursorRestores = 0;
            var busyCursor = new BusyCursorService(() => { cursorShows++; return true; }, () => { cursorRestores++; return true; });
            busyCursor.SetBusy(true); busyCursor.SetBusy(true);
            Check(cursorShows == 1 && cursorRestores == 0, "Repeated processing notifications preserve the busy cursor");
            busyCursor.SetBusy(false); busyCursor.SetBusy(false);
            Check(cursorRestores == 1, "Processing completion restores the cursor once");
            busyCursor.SetBusy(true); busyCursor.Dispose(); busyCursor.SetBusy(true);
            Check(cursorShows == 2 && cursorRestores == 2, "App exit restores an active cursor and blocks later updates");
            using (var failedCursor = new BusyCursorService(() => false, () => { cursorRestores++; return true; }))
                failedCursor.SetBusy(true);
            Check(cursorRestores == 3, "Partial cursor setup failure restores the user's scheme");
            using (var throwingCursor = new BusyCursorService(() => throw new InvalidOperationException("cursor error"), () => { cursorRestores++; return true; }))
                throwingCursor.SetBusy(true);
            Check(cursorRestores == 4, "Cursor errors restore the scheme without interrupting dictation");
            var input = new TestInput();
            var direct = new TextPaster(input);
            var unicode = "Hello é 世界 👋\nnext";
            direct.PasteAsync(unicode, 123, CancellationToken.None).GetAwaiter().GetResult();
            var events = input.Calls.Single();
            Check(events.Length == unicode.Length * 2 && events.All(x => x.Type == 1 && x.Data.Keyboard.VirtualKey == 0), "Dictation emits Unicode only, never Ctrl+V");
            Check(new string(events.Where((_, i) => i % 2 == 0).Select(x => (char)x.Data.Keyboard.Scan).ToArray()) == unicode, "Unicode accents, surrogate pairs and newlines preserved");
            Check(events.Where((_, i) => i % 2 == 0).All(x => x.Data.Keyboard.Flags == 4) && events.Where((_, i) => i % 2 == 1).All(x => x.Data.Keyboard.Flags == 6), "Every character has balanced Unicode down/up events");
            input.Calls.Clear(); input.Focused = false;
            try { direct.PasteAsync("no", 123, CancellationToken.None).GetAwaiter().GetResult(); throw new Exception("Wrong target accepted"); }
            catch (InvalidOperationException) { Check(input.Calls.Count == 0, "Focus change prevents text injection"); }
            input.Focused = true;
            try { direct.PasteAsync("no", 123, new CancellationToken(true)).GetAwaiter().GetResult(); throw new Exception("Canceled input sent"); }
            catch (OperationCanceledException) { Check(input.Calls.Count == 0, "Canceled insertion emits no input"); }
            input.Partial = true;
            try { direct.PasteAsync("abc", 123, CancellationToken.None).GetAwaiter().GetResult(); throw new Exception("Partial input accepted"); }
            catch (InvalidOperationException) { Check(input.Calls.Count == 2 && input.Calls[1].Length == 1 && input.Calls[1][0].Data.Keyboard.Flags == 6, "Partial input only releases character; no text retry or clipboard fallback"); }
            using var whisper = new WhisperTranscriptionService();
            var verifier = new VerifiedModel(root);
            try { using var rejected = verifier.Open(Path.Combine(root, "missing.bin")); throw new Exception("Missing model accepted"); }
            catch (InvalidOperationException) { Check(true, "Missing model gives actionable error"); }
            var invalid = Path.Combine(root, "invalid.bin");
            var damagedModel = new byte[2048]; BitConverter.GetBytes(0x67676d6c).CopyTo(damagedModel, 0); File.WriteAllBytes(invalid, damagedModel);
            try { using var rejected = verifier.Open(invalid); throw new Exception("Invalid model accepted"); }
            catch (InvalidDataException) { Check(true, "Valid GGML header cannot bypass SHA-256 verification"); }
            try { using var rejected = verifier.Open(Path.Combine(root, "..", "outside.bin")); throw new Exception("Outside path accepted"); }
            catch (InvalidOperationException) { Check(true, "Model outside application data directory rejected"); }
            Check(new AppSettings().ModelPath.StartsWith(VerifiedModel.DirectoryPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Default model lives in application data");
            Check(Whisper.net.LibraryLoader.RuntimeOptions.RuntimeLibraryOrder.SequenceEqual(new[] { Whisper.net.LibraryLoader.RuntimeLibrary.Cpu }), "Whisper runtime is CPU only");
            whisper.Configure(new AppSettings { TranscriptionMode = "Fake (test only)", ModelPath = "" });
            Check(whisper.TranscribeAsync(new byte[100], CancellationToken.None).GetAwaiter().GetResult().StartsWith("um "), "Explicit fake provider works without a model");
            if (args.Length == 2)
            {
                whisper.Configure(new AppSettings { ModelPath = Path.GetFullPath(args[0]) });
                var modelCopy = Path.Combine(root, "verified-copy.bin");
                File.Copy(args[0], modelCopy);
                using (var lease = verifier.Open(modelCopy))
                {
                    try { using var write = File.OpenWrite(modelCopy); throw new Exception("Verified model permitted writes"); }
                    catch (IOException) { Check(true, "Verified model is protected against replacement during use"); }
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var recognized = whisper.TranscribeAsync(File.ReadAllBytes(args[1]), timeout.Token).GetAwaiter().GetResult();
                Check(recognized.Contains("country", StringComparison.OrdinalIgnoreCase) && recognized.Contains("ask", StringComparison.OrdinalIgnoreCase), "Real native Whisper recognizes the public Kennedy speech fixture");
                try { using var write = File.OpenWrite(args[0]); throw new Exception("Cached model allowed writes"); }
                catch (IOException) { Check(true, "Cached model remains protected between recordings"); }
                var again = whisper.TranscribeAsync(File.ReadAllBytes(args[1]), timeout.Token).GetAwaiter().GetResult();
                Check(again.Contains("country", StringComparison.OrdinalIgnoreCase), "Retained model supports another fresh dictation");
                whisper.Configure(new AppSettings { TranscriptionMode = "Fake (test only)" });
                using (var writable = new FileStream(args[0], FileMode.Open, FileAccess.Read, FileShare.None))
                    Check(true, "Changing provider releases cached model file");
                Console.WriteLine("Whisper fixture result: " + recognized);
            }
            var cleanup = new TextCleanupService();
            Check(cleanup.Clean("um hello   there i am here") == "Hello there I am here.", "Filler, whitespace, capitalization and punctuation");
            Check(cleanup.Clean("hello! how are you?") == "Hello! How are you?", "Sentence boundaries and existing punctuation");
            Check(cleanup.Clean("umbrella ultimate") == "Umbrella ultimate.", "Filler matching preserves words");
            Check(cleanup.Clean("um uh erm") == "", "Empty result after filler removal");
            Check(SpokenCommands.Apply(cleanup.Clean("hello comma world question mark")) == "Hello, world?", "Spoken punctuation commands");
            Check(SpokenCommands.Apply(cleanup.Clean("keep this. remove this scratch that replacement")) == "Keep this. replacement.", "Spoken backtracking removes the current thought");
            Check(SpokenCommands.Apply(cleanup.Clean("shopping bullet point apples bullet point pears")) == "Shopping\n• apples\n• pears.", "Spoken bullet list commands");
            Check(SpokenCommands.Apply(cleanup.Clean("steps numbered item mix numbered item bake")) == "Steps\n1. mix\n2. bake.", "Spoken numbered list commands");
            Check(cleanup.Clean("um, uh.") == "", "Filler-only punctuation does not produce a stray period");
            Check(cleanup.Clean("i, i need this very very soon") == "I need this very very soon.", "Sentence-start stutter removed but emphasis preserved");
            Check(cleanup.Clean("check um.example and uh_value") == "Check um.example and uh_value.", "Cleanup preserves identifiers containing hesitation syllables");
            var modeSettings = new AppSettings();
            var profileWords = new[] { new DictionaryEntry(Guid.NewGuid(), "jolty", "Jolti") };
            var profileSnippets = new[] { new SnippetEntry(Guid.NewGuid(), "my link", "https://example.org/Raw") };
            string Profile(string raw) => WritingProfile.Apply(raw, modeSettings, cleanup, profileWords, profileSnippets);
            Check(Profile("um hello") == "Hello.", "Natural writing mode uses existing cleanup behavior");
            modeSettings.WritingMode = WritingModes.Literal;
            Check(Profile("um, jolty comma my link  ") == "um, jolty comma my link  ", "Literal mode bypasses all postprocessing");
            modeSettings.WritingMode = WritingModes.Developer;
            Check(Profile("var i = 0;\n  comma jolty") == "var i = 0;\n  comma Jolti", "Developer mode preserves formatting and command words, but applies dictionary");
            Check(Profile("my link") == "https://example.org/Raw", "Developer mode keeps explicit snippets");
            modeSettings.WritingMode = WritingModes.Professional;
            Check(Profile("um i'm ready and we'll go") == "I am ready and we will go.", "Professional mode expands common contractions");
            modeSettings.WritingMode = WritingModes.Instructor;
            Check(Profile("hey students, here's the assignment") == "Hey students,\n\nHere's the assignment.", "Instructor mode formats a class greeting");
            Check(Profile("my link") == "https://example.org/Raw", "Profile formatting leaves snippet output unchanged");
            modeSettings.CleanupEnabled = false;
            Check(Profile("hey students, here's the assignment") == "hey students, here's the assignment", "Cleanup off skips profile-specific prose rules");
            modeSettings.WritingMode = "invalid";
            Check(WritingModes.Normalize(modeSettings.WritingMode) == WritingModes.Natural, "Unknown writing mode safely defaults to Natural");
            Check(Pcm16AudioLevel.Rms(new byte[] { 0, 0, 123 }) == 0, "PCM level ignores incomplete sample and stays at zero during silence");
            Check(Math.Abs(Pcm16AudioLevel.Rms(new byte[] { 0, 0x40, 0, 0xC0 }) - .5) < .00001, "PCM level handles positive and negative little-endian samples");
            Check(Pcm16AudioLevel.Rms(new byte[] { 0, 0x80 }) == 1, "PCM level handles minimum signed sample without overflow");
            Check(Pcm16AudioLevel.BarHeight(0) == 1 && Pcm16AudioLevel.BarHeight(.5) > 1 && Pcm16AudioLevel.BarHeight(1) == 12, "Meter height reflects level and remains within pill bounds");
            Check(Pcm16AudioLevel.BarHeight(double.NaN) == 1 && Pcm16AudioLevel.BarHeight(5) == 12, "Invalid and over-range meter inputs are safe");
            var vad = new VoiceActivityDetector();
            var speechFrame = Enumerable.Repeat((byte)0x20, 1600).ToArray();
            var silenceFrame = new byte[1600];
            Check(!vad.AddPcm16(silenceFrame), "VAD does not stop before speech begins");
            for (var i = 0; i < 4; i++) vad.AddPcm16(speechFrame);
            var vadStopped = false;
            for (var i = 0; i < 30; i++) vadStopped |= vad.AddPcm16(silenceFrame);
            Check(vadStopped, "VAD stops after speech followed by 1.5 seconds of silence");
            var rules = new[] { new DictionaryEntry(Guid.NewGuid(), "jolty", "Jolti"), new DictionaryEntry(Guid.NewGuid(), "fox valley", "FVTC"), new DictionaryEntry(Guid.NewGuid(), "fox", "Fox"), new DictionaryEntry(Guid.NewGuid(), "Jolti", "Other") };
            Check(DictionaryCorrections.Apply("JOLTY, fox valley! foxy.", rules) == "Jolti, FVTC! foxy.", "Dictionary matches whole words, longest phrase and does not cascade");
            Check(DictionaryCorrections.Apply("c++ and anne", new[] { new DictionaryEntry(Guid.NewGuid(), "c++", "C++"), new DictionaryEntry(Guid.NewGuid(), "anne", "$Ann") }) == "C++ and $Ann", "Dictionary treats punctuation and replacement characters literally");
            var storage = new LocalStorage(root);
            var defaults = storage.Load();
            Check(!defaults.SaveHistory && defaults.Hotkey == "Ctrl + Win" && defaults.WritingMode == WritingModes.Natural, "Privacy defaults and natural writing mode");
            File.WriteAllText(Path.Combine(root, "settings.json"), "{\"Hotkey\":\"Ctrl + Alt\"}");
            Check(storage.Load().WritingMode == WritingModes.Natural, "Existing pre-profile settings migrate without changing defaults");
            storage.Save(new AppSettings { Hotkey = "Ctrl + Alt", SaveHistory = true });
            Check(storage.Load().SaveHistory && storage.Load().Hotkey == "Ctrl + Alt", "Settings round trip");
            IHistoryRepository history = storage;
            var first = new HistoryEntry(Guid.NewGuid(), DateTimeOffset.Now, "raw", "Final.");
            var second = first with { Id = Guid.NewGuid(), RawTranscript = "second" };
            history.Add(first); history.Add(second);
            Check(history.Load().Count == 2 && history.Load()[0].Id == second.Id, "History persistence and newest-first ordering");
            history.Delete(first.Id);
            Check(history.Load().Single().Id == second.Id, "Individual history deletion");
            File.WriteAllText(Path.Combine(root, "history.json"), "broken");
            history.Clear();
            Check(history.Load().Count == 0 && File.Exists(Path.Combine(root, "settings.json")), "Clear damaged history without deleting settings");
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            try { new FakeTranscriptionService().TranscribeAsync(new byte[100], cancellation.Token).GetAwaiter().GetResult(); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { Check(true, "Transcription cancellation"); }

            CheckVoiceServices(root);

            // Load shared styles without constructing App, whose startup owns real hardware and tray services.
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            // This console runner does not enter Application.Run. Install the same
            // dispatcher context WPF normally supplies so awaits resume on the UI thread.
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            application.Resources = (ResourceDictionary)Application.LoadComponent(new Uri("/Jolti;component/Views/Styles.xaml", UriKind.Relative));
            var fakeAudio = new TestAudio(); var fakeHotkey = new TestHotkey(); var fakePaster = new TestPaster();
            var fakeSound = new TestSound();
            var fakePlayback = new TestPlaybackMuter();
            storage.Save(new AppSettings { TranscriptionMode = "Fake (test only)" });
            using var model = new MainViewModel(fakeAudio, new FakeTranscriptionService(), cleanup, fakePaster, fakeHotkey, storage, history, fakeSound, playbackMuter: fakePlayback);
            model.Initialize();
            Check(model.BuildVersion == "0.0.7" && model.AppVersion == "Version 0.0.7" && model.BuildLabel == "Build 0.0.7" && model.WindowTitle.Contains("Version 0.0.7"), "Build badge and version come from the running assembly");
            var originalModelPath = model.ModelPath;
            foreach (var choice in model.AvailableModels)
            {
                model.SelectedModel = choice;
                Check(model.ModelPath == choice.Path && model.SelectedModel == choice, "Model selection updates the installed path: " + choice.Name);
            }
            Check(storage.Load().ModelPath == originalModelPath, "Model selection remains unsaved until Save settings");
            model.SaveSettingsCommand.Execute(null);
            Check(storage.Load().ModelPath == model.SelectedModel!.Path, "Selected model persists when settings are saved");
            model.ModelPath = originalModelPath;
            model.SaveSettingsCommand.Execute(null);
            var savedHotkey = model.ActiveHotkey;
            model.SelectedHotkey = "Ctrl + Alt";
            Check(model.ActiveHotkey == savedHotkey && model.SettingsNote.Contains("unsaved"), "Draft shortcut does not misrepresent active hotkey");
            model.SelectedHotkey = savedHotkey;
            Check(model.SettingsNote.Contains("up to date"), "Reverting edits clears unsaved settings notice");
            fakeHotkey.Press(); Check(model.Status == "Recording" && fakeAudio.Recording, "Press starts capture");
            fakeAudio.LatestRms = .3;
            Check(model.MicrophoneLevel == .3, "Live level is available during recording");
            fakeHotkey.Press(); Check(fakeAudio.Starts == 1, "Repeated press does not overlap capture");
            Check(fakeSound.Plays == 1, "Start cue plays once after capture starts");
            fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(model.Status == "Text inserted" && fakePaster.Text == "This is a jolti test transcript.", "Release transcribes, cleans and pastes");
            Check(fakeSound.EndPlays == 1, "End cue plays once after hotkey release");
            Check(model.MicrophoneLevel == 0, "Microphone meter reports silence outside recording");
            Check(model.BeginPillHold() && fakeAudio.Recording, "Pill hold starts recording without countdown");
            fakeHotkey.Release();
            Check(fakeAudio.Recording, "Hotkey release cannot end a pill-held recording");
            model.EndPillHold(); PumpUntil(() => model.CanEdit);
            Check(model.Status == "Text inserted" && !fakeAudio.Recording, "Pill release transcribes and inserts text");
            fakeHotkey.Press();
            Check(!fakeAudio.LastAutoStop, "Hotkey hold starts capture without silence auto-stop");
            fakeAudio.DetectSilence(); PumpFor(200);
            Check(model.Status == "Recording" && fakeAudio.Recording, "Pauses do not end a hotkey-held recording");
            fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(model.Status == "Text inserted" && !fakeAudio.Recording, "Release after a pause transcribes");
            model.WritingMode = WritingModes.Literal;
            Check(model.ActiveWritingMode == WritingModes.Natural && model.SettingsNote.Contains("unsaved"), "Draft writing mode does not change active behavior");
            fakeHotkey.Press(); fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(fakePaster.Text == "This is a jolti test transcript.", "Unsaved writing mode does not affect dictation");
            model.SaveSettingsCommand.Execute(null);
            Check(storage.Load().WritingMode == WritingModes.Literal && model.ActiveWritingMode == WritingModes.Literal, "Saved writing mode persists and becomes active");
            fakeHotkey.Press(); fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(fakePaster.Text == model.RawTranscript && fakePaster.Text.StartsWith("um "), "Saved literal mode inserts original transcript");
            model.WritingMode = WritingModes.Natural;
            model.SaveSettingsCommand.Execute(null);
            model.MutePlaybackWhileRecording = true;
            Check(model.SettingsNote.Contains("unsaved"), "Playback mute setting is a draft until saved");
            model.SaveSettingsCommand.Execute(null);
            Check(storage.Load().MutePlaybackWhileRecording, "Playback mute setting persists");
            var startCues = fakeSound.Plays;
            fakeSound.PendingStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fakeHotkey.Press();
            Check(!fakePlayback.Muted && fakeSound.Plays == startCues + 1, "Start cue plays before playback is muted");
            fakeSound.PendingStart.SetResult(); fakeSound.PendingStart = null;
            PumpUntil(() => fakePlayback.Muted);
            Check(fakePlayback.Mutes == 1, "Playback mutes when start cue finishes");
            fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(!fakePlayback.Muted && fakePlayback.Restores == 1, "Playback restores after capture");
            fakeAudio.StopFail = true;
            fakeHotkey.Press(); fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(!fakePlayback.Muted && fakePlayback.Restores == 2 && model.Status == "Error", "Playback restores when microphone stop fails");
            fakeAudio.StopFail = false;
            model.MutePlaybackWhileRecording = false; model.SaveSettingsCommand.Execute(null);
            Check(history.Load().Count == 0, "History disabled means no transcript file");
            fakeSound.Fail = true;
            fakeHotkey.Press();
            Check(model.Status == "Recording" && model.Message.Contains("recording continues"), "Playback failure does not interrupt recording");
            fakeHotkey.Release(); PumpUntil(() => model.CanEdit); fakeSound.Fail = false;
            fakeHotkey.Press(); fakeHotkey.Release(); model.CancelCommand.Execute(null); PumpUntil(() => model.CanEdit);
            Check(model.Status == "Idle" && model.RawTranscript == "", "Cancel processing prevents a new result and paste");
            model.SaveHistory = true; model.CleanupEnabled = false; model.RecordingSoundEnabled = false; model.SaveSettingsCommand.Execute(null);
            Check(model.SettingsNote.Contains("up to date") && model.HistoryNote.StartsWith("New transcripts"), "Saved preferences refresh settings and history guidance");
            var soundCount = fakeSound.Plays;
            fakeHotkey.Press(); fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(fakeSound.Plays == soundCount && !storage.Load().RecordingSoundEnabled, "Muted start cue is persisted and not played");
            Check(fakePaster.Text.StartsWith("um ") && history.Load().Count == 1, "Cleanup toggle and opt-in history");
            fakePaster.Fail = true; fakeHotkey.Press(); fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(model.Status == "Error" && model.FinalText.Length > 0, "Paste failure preserves recoverable text");
            fakeAudio.Fail = true; fakeHotkey.Press();
            Check(model.Status == "Error" && model.CanEdit, "Capture startup error recovers");
            model.ClearHistoryCommand.Execute(null);
            Check(model.FinalText == "" && history.Load().Count == 0 && model.History.Count == 0, "Delete all clears disk and current result");

            model.PreferredSpelling = "Jolti"; model.HeardWord = "jolti";
            model.SaveWordCommand.Execute(null);
            Check(storage.LoadDictionary().Single().Spelling == "Jolti", "Dictionary saves independently of settings");
            model.HeardWord = "JOLTI"; model.PreferredSpelling = "Duplicate"; model.SaveWordCommand.Execute(null);
            Check(storage.LoadDictionary().Count == 1 && model.Status == "Error", "Duplicate heard words rejected without overwriting");
            fakeAudio.Fail = false; fakePaster.Fail = false;
            fakeHotkey.Press(); fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(model.RawTranscript.Contains("jolti") && fakePaster.Text.Contains("Jolti"), "Dictionary applies with cleanup off and preserves raw transcript");
            model.ClearHistoryCommand.Execute(null);
            Check(storage.LoadDictionary().Count == 1, "Deleting history preserves dictionary");
            model.SelectedWord = model.DictionaryEntries.Single();
            model.PreferredSpelling = "JOLTI"; model.SaveWordCommand.Execute(null);
            Check(storage.LoadDictionary().Single().Spelling == "JOLTI", "Selected dictionary entry can be edited");
            model.SelectedWord = model.DictionaryEntries.Single(); model.DeleteWordCommand.Execute(null);
            Check(storage.LoadDictionary().Count == 0, "Dictionary entry deletion persists");
            model.PreferredSpelling = "Jolti"; model.HeardWord = "jolty"; model.SaveWordCommand.Execute(null);

            var snippets = new[] {
                new SnippetEntry(Guid.NewGuid(), "my link", "https://example.org/$meet"),
                new SnippetEntry(Guid.NewGuid(), "my link signature", "Best,\n  Jolti\nmy link") };
            Check(SnippetExpansion.Apply("MY LINK.", snippets) == snippets[0].Expansion, "Standalone snippet drops transcription punctuation and preserves literal URL");
            Check(SnippetExpansion.Apply("my link signature!", snippets) == snippets[1].Expansion, "Longest snippet preserves multiline text and does not cascade");
            Check(SnippetExpansion.Apply("Use my link, not my links or xmy link.", snippets) == "Use https://example.org/$meet, not my links or xmy link.", "Inline snippets respect whole words and preserve surrounding punctuation");
            Check(SnippetExpansion.Apply("Unchanged.", Array.Empty<SnippetEntry>()) == "Unchanged.", "Empty snippet library leaves dictation unchanged");
            model.SnippetTrigger = "jolti test transcript"; model.SnippetText = "Saved\n  $Text";
            model.SaveSnippetCommand.Execute(null);
            Check(storage.LoadSnippets().Single().Expansion == "Saved\n  $Text", "Snippet storage round trip preserves whitespace");
            model.SnippetTrigger = "JOLTI TEST TRANSCRIPT"; model.SnippetText = "Duplicate"; model.SaveSnippetCommand.Execute(null);
            Check(model.Status == "Error" && storage.LoadSnippets().Count == 1, "Duplicate snippet trigger rejected without overwriting");
            model.NewSnippetCommand.Execute(null); model.SnippetText = " "; model.SaveSnippetCommand.Execute(null);
            Check(model.Status == "Error" && storage.LoadSnippets().Count == 1, "Empty snippet fields rejected");
            model.SnippetTrigger = "too long"; model.SnippetText = new string('x', 4001); model.SaveSnippetCommand.Execute(null);
            Check(model.Status == "Error" && storage.LoadSnippets().Count == 1, "Oversized snippet rejected");
            model.SelectedSnippet = model.Snippets.Single(); model.SnippetText = "Updated\n  $Text"; model.SaveSnippetCommand.Execute(null);
            Check(storage.LoadSnippets().Single().Expansion == "Updated\n  $Text", "Selected snippet can be edited");
            fakeHotkey.Press();
            Check(!model.SaveSnippetCommand.CanExecute(null) && !model.NewSnippetCommand.CanExecute(null), "Snippet editing disabled during recording");
            fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(fakePaster.Text.Contains("Updated\n  $Text") && model.RawTranscript.Contains("jolti test transcript") && history.Load()[0].FinalText == fakePaster.Text, "Snippets expand with cleanup off before insertion and history, preserving raw speech");
            model.CleanupEnabled = true; model.SaveSettingsCommand.Execute(null);
            fakeHotkey.Press(); fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(fakePaster.Text.Contains("Updated\n  $Text"), "Cleanup does not alter saved snippet formatting");
            model.ClearHistoryCommand.Execute(null);
            Check(storage.LoadSnippets().Count == 1, "Deleting history preserves snippets");
            using (var reloaded = new MainViewModel(new TestAudio(), new FakeTranscriptionService(), cleanup, new TestPaster(), new TestHotkey(), storage, history))
            {
                reloaded.Initialize();
                Check(reloaded.Snippets.Single().Expansion == "Updated\n  $Text", "Snippets reload at startup");
            }
            model.SelectedSnippet = model.Snippets.Single(); model.DeleteSnippetCommand.Execute(null);
            Check(storage.LoadSnippets().Count == 0 && model.SnippetTrigger == "" && model.SnippetText == "", "Snippet deletion persists and clears editor");
            model.SnippetTrigger = "my signature"; model.SnippetText = "Best regards,\nJolti"; model.SaveSnippetCommand.Execute(null);

            // Render only our own unshown WPF visual tree, never the user's screen or other windows.
            using var studio = CheckVoiceStudio(root, storage);
            var window = new MainWindow(model, studio);
            var content = (FrameworkElement)window.Content;
            var tabs = (TabControl)window.FindName("Tabs");
            for (var i = 0; i < tabs.Items.Count; i++)
            {
                tabs.SelectedIndex = i;
                content.Measure(new Size(884, 700)); content.Arrange(new Rect(0, 0, 884, 700)); content.UpdateLayout();
                var bitmap = new RenderTargetBitmap(884, 700, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(root, $"page-{i}.png")); encoder.Save(output);
            }
            Check(tabs.Items.Count == 7 && tabs.SelectedContent is VoiceStudioView, "All seven WPF pages load and render");
            // The Voice Studio page is long, so render each part of it, with Standard's controls visible.
            studio.IsStandard = true;
            var voicePage = (ScrollViewer)((FrameworkElement)tabs.SelectedContent).FindName("PageScroll");
            for (var part = 0; part < 4; part++)
            {
                content.Measure(new Size(1064, 740)); content.Arrange(new Rect(0, 0, 1064, 740)); content.UpdateLayout();
                voicePage.ScrollToVerticalOffset(part * 420); content.UpdateLayout();
                var bitmap = new RenderTargetBitmap(1064, 740, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(root, $"voice-{part}.png")); encoder.Save(output);
            }
            // Review populated content as well as empty pages at the new default window size.
            typeof(MainViewModel).GetProperty(nameof(MainViewModel.FinalText))!.SetValue(model, "Let's make room for the next great idea. I'll send the notes after our meeting.");
            typeof(MainViewModel).GetProperty(nameof(MainViewModel.RawTranscript))!.SetValue(model, "um let's make room for the next great idea i'll send the notes after our meeting");
            model.History.Add(new HistoryEntry(Guid.NewGuid(), DateTimeOffset.Now, model.RawTranscript, model.FinalText));
            foreach (var page in new[] { 0, 1, 2 })
            {
                tabs.SelectedIndex = page;
                content.Measure(new Size(1064, 740)); content.Arrange(new Rect(0, 0, 1064, 740)); content.UpdateLayout();
                if (page == 1 && tabs.SelectedContent is DockPanel settingsPanel)
                {
                    settingsPanel.Children.OfType<ScrollViewer>().Single().ScrollToBottom();
                    content.UpdateLayout();
                }
                var preview = new RenderTargetBitmap(1064, 740, 96, 96, PixelFormats.Pbgra32); preview.Render(content);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(preview));
                using var output = File.Create(Path.Combine(root, "detail-" + page + ".png")); encoder.Save(output);
            }
            // Preview the overlay's visual states without showing or capturing any desktop window.
            var indicator = new RecordingIndicator(model);
            Check(indicator.IsHitTestVisible && !indicator.ShowActivated, "Pill accepts mouse input without activating its window");
            var bars = ((System.Windows.Controls.Primitives.UniformGrid)indicator.FindName("WaveBars")).Children.OfType<Border>().ToArray();
            fakeAudio.LatestRms = 0;
            fakeHotkey.Press();
            PumpFor(150);
            Check(bars.All(bar => bar.Height == 1), "Recording meter is flat during simulated silence");
            fakeAudio.LatestRms = .5;
            PumpFor(150);
            Check(bars[^1].Height > 1 && bars[^1].Height <= 12, "Recording meter responds to actual simulated levels");
            fakeHotkey.Release(); PumpUntil(() => model.CanEdit);
            Check(bars.All(bar => bar.Height == 1), "Recording meter clears after insertion");
            foreach (var state in new[] { "Idle", "Recording", "Transcribing", "Text inserted", "Error" })
            {
                typeof(MainViewModel).GetProperty(nameof(MainViewModel.Status))!.SetValue(model, state);
                var visual = (FrameworkElement)indicator.Content;
                visual.Measure(new Size(indicator.Width, indicator.Height)); visual.Arrange(new Rect(0, 0, indicator.Width, indicator.Height)); visual.UpdateLayout();
                var until = DateTime.UtcNow.AddMilliseconds(550);
                PumpUntil(() => DateTime.UtcNow >= until);
                var preview = new RenderTargetBitmap((int)indicator.Width * 2, (int)indicator.Height * 2, 192, 192, PixelFormats.Pbgra32); preview.Render(visual);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(preview));
                using var output = File.Create(Path.Combine(root, "indicator-" + state + ".png")); encoder.Save(output);
            }
            indicator.Close();
            var hiddenToTray = false;
            var windowClosed = false;
            window.HiddenToTray += (_, _) => hiddenToTray = true;
            window.Closed += (_, _) => windowClosed = true;
            window.Close();
            Check(hiddenToTray && !windowClosed && !window.IsVisible, "Window close hides to tray without destroying the window");
            Check(Application.Current.ShutdownMode == ShutdownMode.OnExplicitShutdown, "Application lifetime remains explicit");
            Console.WriteLine($"PASS: {_checks} checks. UI renders: {root}");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
    private static void Check(bool condition, string name) { if (!condition) throw new Exception(name); _checks++; Console.WriteLine("PASS " + name); }
    private static void PumpFor(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => frame.Continue = false;
        timer.Start(); Dispatcher.PushFrame(frame); timer.Stop();
    }
    private static void PumpUntil(Func<bool> done)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (done() || DateTime.UtcNow > deadline) frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame); timer.Stop();
        if (!done()) throw new TimeoutException("Workflow did not finish");
    }
    private sealed class TestAudio : IAudioRecorder, IAudioLevelSource
    {
        public bool Recording, Fail, StopFail, LastAutoStop; public int Starts;
        public double LatestRms { get; set; }
        public event Action<Exception>? Failed { add { } remove { } }
        public event Action? SilenceDetected;
        public IReadOnlyList<Microphone> GetMicrophones() => [new(-1, "Test microphone")];
        public void Start(int id, bool autoStopOnSilence = true) { if (Fail) throw new IOException("Test device failure"); Recording = true; Starts++; LastAutoStop = autoStopOnSilence; }
        public void DetectSilence() => SilenceDetected?.Invoke();
        public Task<byte[]> StopAsync() { Recording = false; return StopFail ? Task.FromException<byte[]>(new IOException("Test stop failure")) : Task.FromResult(new byte[100]); }
        public void Dispose() { }
    }
    private sealed class TestSound : IRecordingSoundService
    {
        public int Plays;
        public int EndPlays;
        public bool Fail;
        public TaskCompletionSource? PendingStart;
        public Task PlayStartAsync(CancellationToken token) { Plays++; if (Fail) throw new IOException("Test speaker failure"); return PendingStart?.Task ?? Task.CompletedTask; }
        public Task PlayEndAsync(CancellationToken token) { EndPlays++; if (Fail) throw new IOException("Test speaker failure"); return Task.CompletedTask; }
    }
    private sealed class TestPlaybackMuter : IPlaybackMuter
    {
        public bool Muted;
        public int Mutes, Restores;
        public void Mute() { Muted = true; Mutes++; }
        public void Restore() { if (Muted) { Muted = false; Restores++; } }
        public void Dispose() => Restore();
    }
    private sealed class TestInput : ITextInputBackend
    {
        public bool Focused = true, Partial;
        public List<NativeMethods.INPUT[]> Calls = [];
        public bool ModifiersDown() => false;
        public bool IsTargetFocused(nint target) => Focused;
        public uint Send(NativeMethods.INPUT[] inputs) { Calls.Add(inputs); return Partial ? 1u : (uint)inputs.Length; }
    }
    private sealed class TestHotkey : IHotkeyService
    {
        public event Action? Pressed; public event Action? Released;
        public void Press() => Pressed?.Invoke(); public void Release() => Released?.Invoke();
        public void Configure(string key) { } public void Dispose() { }
    }
    private sealed class TestPaster : ITextPaster
    {
        public string Text = ""; public bool Fail;
        public nint CaptureTarget() => 123;
        public void Copy(string text) => Text = text;
        public Task PasteAsync(string text, nint target, CancellationToken token) { if (Fail) throw new IOException("Test paste failure"); Text = text; return Task.CompletedTask; }
    }
}
