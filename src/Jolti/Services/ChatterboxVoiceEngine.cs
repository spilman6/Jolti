using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Jolti.Core;

namespace Jolti.Services;

/// <summary>
/// Runs Chatterbox through a private Python service on 127.0.0.1. The service starts with the
/// first generation, and stops when this object is disposed or the Jolti process ends.
/// </summary>
public sealed class ChatterboxVoiceEngine : IVoiceEngine
{
    public const string PythonVariable = "JOLTI_CHATTERBOX_PYTHON";
    private const string PortPrefix = "JOLTI_VOICE_PORT=";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly string _dataDirectory, _python, _script;
    private readonly SemaphoreSlim _submitGate = new(1, 1);
    private readonly Queue<string> _errors = new();
    private Process? _process;
    private HttpClient? _http;
    private volatile bool _disposed;

    public ChatterboxVoiceEngine(string dataDirectory, string? python = null)
    {
        _dataDirectory = dataDirectory;
        _python = python ?? Environment.GetEnvironmentVariable(PythonVariable) ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".venvs", "chatterbox", "Scripts", "python.exe");
        _script = Path.Combine(AppContext.BaseDirectory, "VoiceService", "jolti_voice_service.py");
    }

    public int? ProcessId => _process is { HasExited: false } process ? process.Id : null;
    public string? Problem =>
        !File.Exists(_python) ? $"Voice Studio needs Chatterbox. Its Python was not found at {_python}. See Voice Studio in Jolti's README for setup."
        : !File.Exists(_script) ? "A Voice Studio file is missing. Publish or reinstall Jolti."
        : null;

    public async Task<double> GenerateAsync(VoiceRequest request, IProgress<VoiceProgress> progress, CancellationToken cancellationToken)
    {
        if (Problem is { } problem) throw new InvalidOperationException(problem);
        progress.Report(new(VoiceStage.Starting));
        var body = new
        {
            request.Id, request.ProfileId, Engine = request.Options.Engine.ToLowerInvariant(),
            request.Segments, request.Options.Temperature, request.Options.Exaggeration, CfgWeight = request.Options.Pace
        };
        try
        {
            HttpClient http;
            JobStatus status;
            // Start and submit as one step so requests made during startup keep their order.
            await _submitGate.WaitAsync(cancellationToken);
            try
            {
                http = await EnsureStartedAsync(cancellationToken);
                status = await SendAsync(http, HttpMethod.Post, "jobs", JsonContent.Create(body, options: Json), CancellationToken.None);
            }
            finally { _submitGate.Release(); }
            while (true)
            {
                switch (status.State)
                {
                    case "done": return status.AudioSeconds;
                    case "canceled": throw new OperationCanceledException(cancellationToken);
                    case "failed": throw new InvalidOperationException(status.Error ?? "Generation failed.");
                }
                var stage = status.State switch
                {
                    "loading" => VoiceStage.Loading, "preparing" => VoiceStage.Preparing,
                    "generating" => VoiceStage.Generating, _ => VoiceStage.Queued
                };
                progress.Report(new(stage, status.Fraction, status.Segment, status.SegmentCount, status.JobsAhead));
                try
                {
                    await Task.Delay(400, cancellationToken);
                    status = await SendAsync(http, HttpMethod.Get, $"jobs/{request.Id}", null, CancellationToken.None);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The service stops at its next model step; the queue continues without waiting here.
                    await SendAsync(http, HttpMethod.Post, $"jobs/{request.Id}/cancel", null, CancellationToken.None);
                    throw;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or ObjectDisposedException || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The voice service stopped unexpectedly. Generate again to restart it." + LastError(), ex);
        }
    }

    private static async Task<JobStatus> SendAsync(HttpClient http, HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(method, path) { Content = content };
        using var response = await http.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"The voice service rejected the request ({(int)response.StatusCode}). {detail}");
        }
        return await response.Content.ReadFromJsonAsync<JobStatus>(Json, cancellationToken) ?? throw new InvalidDataException("The voice service returned no status.");
    }

    private async Task<HttpClient> EnsureStartedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_http != null && _process is { HasExited: false }) return _http;
        StopProcess();
        lock (_errors) _errors.Clear();
        Directory.CreateDirectory(_dataDirectory);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var start = new ProcessStartInfo(_python)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = _dataDirectory,
            ArgumentList = { "-u", _script, "--data-dir", _dataDirectory, "--parent-pid", Environment.ProcessId.ToString() }
        };
        start.Environment["JOLTI_VOICE_TOKEN"] = token;
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        start.Environment["PYTHONUTF8"] = "1";
        var port = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data?.StartsWith(PortPrefix) == true && int.TryParse(e.Data[PortPrefix.Length..], out var value)) port.TrySetResult(value);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (_errors) { _errors.Enqueue(e.Data.Trim()); if (_errors.Count > 20) _errors.Dequeue(); }
        };
        process.Exited += (_, _) => port.TrySetException(new InvalidOperationException("The voice service could not start." + LastError()));
        _process = process;
        try
        {
            process.Start();
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            var address = await port.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            // Never send loopback traffic through a configured system proxy.
            _http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{address}/"), Timeout = TimeSpan.FromSeconds(60)
            };
            _http.DefaultRequestHeaders.Add("X-Jolti-Token", token);
            return _http;
        }
        catch (TimeoutException) { StopProcess(); throw new InvalidOperationException("The voice service took too long to start. Try again." + LastError()); }
        catch { StopProcess(); throw; }
    }

    private string LastError() { lock (_errors) return _errors.Count == 0 ? "" : " Details: " + _errors.Last(); }

    private void StopProcess()
    {
        _http?.Dispose(); _http = null;
        var process = _process; _process = null;
        if (process == null) return;
        // The virtual environment's python.exe is a launcher with the real interpreter as its child.
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(3000); } }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        process.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        StopProcess();
    }

    private sealed record JobStatus(string State, int Segment, int SegmentCount, double Fraction, int JobsAhead, double AudioSeconds, string? Error);
}
