using System.Diagnostics;
using Jolti.Core;
using Jolti.Services;

namespace Jolti.ViewModels;

/// <summary>One queued or running generation shown in Voice Studio.</summary>
public sealed class VoiceJob : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _cancellation;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew(), _generating = new();
    private readonly double _expectedSeconds;
    private VoiceProgress _progress = new(VoiceStage.Starting);
    public VoiceRequest Request { get; }
    public string Title { get; }
    public CancellationToken Token { get; }
    public RelayCommand CancelCommand { get; }

    public VoiceJob(VoiceRequest request, string voiceName, CancellationToken lifetime)
    {
        Request = request;
        Title = $"{voiceName} · {request.Options.Engine}";
        _expectedSeconds = NarrationScript.GenerationSeconds(request.Segments, request.Options.Engine);
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Token = _cancellation.Token;
        CancelCommand = new(_ => { _cancellation.Cancel(); CancelCommand!.Refresh(); Refresh(); }, () => !Token.IsCancellationRequested);
    }

    public double Percent => _progress.Fraction * 100;
    public bool IsIndeterminate => _progress.Stage != VoiceStage.Generating;
    public string StageText => Token.IsCancellationRequested ? "Canceling…" : _progress.Stage switch
    {
        VoiceStage.Starting => "Starting the local voice engine…",
        VoiceStage.Queued => _progress.JobsAhead > 0 ? $"Waiting · {_progress.JobsAhead} ahead" : "Waiting…",
        VoiceStage.Loading => "Loading the voice model…",
        VoiceStage.Preparing => "Learning the voice…",
        _ => _progress.SegmentCount > 1 ? $"Generating part {Math.Max(1, _progress.Segment)} of {_progress.SegmentCount}" : "Generating speech"
    };
    public string TimeText
    {
        get
        {
            var text = $"Elapsed {_elapsed.Elapsed:m\\:ss}";
            return RemainingSeconds is { } remaining ? $"{text}  ·  about {NarrationScript.Describe(remaining)} left" : text;
        }
    }
    private double? RemainingSeconds
    {
        get
        {
            if (Token.IsCancellationRequested || _progress.Stage == VoiceStage.Queued) return null;
            var fraction = _progress.Fraction;
            var spent = _generating.Elapsed.TotalSeconds;
            if (fraction <= 0) return Math.Max(1, _expectedSeconds - spent);
            // Move from the benchmark estimate to this run's actual pace as evidence builds up.
            var weight = Math.Min(1, fraction * 3);
            return Math.Max(1, _expectedSeconds * (1 - fraction) * (1 - weight) + spent / fraction * (1 - fraction) * weight);
        }
    }

    public void Report(VoiceProgress progress)
    {
        _progress = progress;
        if (progress.Stage == VoiceStage.Generating) _generating.Start();
        Refresh();
    }
    public void Refresh() { Notify(nameof(Percent)); Notify(nameof(IsIndeterminate)); Notify(nameof(StageText)); Notify(nameof(TimeText)); }
    public void Dispose() => _cancellation.Dispose();
}
