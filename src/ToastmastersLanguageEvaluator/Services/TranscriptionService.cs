using System.Text;
using Whisper.net;
using Whisper.net.Ggml;
using Whisper.net.LibraryLoader;

namespace ToastmastersLanguageEvaluator.Services;

/// <summary>
/// Owns the Whisper model (one per app). Calls are serialized because a WhisperProcessor
/// is not thread-safe and the GPU only runs one inference at a time anyway.
/// </summary>
public sealed class TranscriptionService : IDisposable
{
    public const int SampleRate = 16000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;
    private Task? _loadTask;
    private string _loadedKey = "";

    public event Action<string>? StatusChanged;

    public string Status { get; private set; } = "Speech model not loaded";

    public bool IsReady => _processor != null;

    /// <summary>Marker written before loading native code; if it survives, the last load crashed the process.</summary>
    private static string CrashMarker => Path.Combine(SettingsService.AppDataFolder, "gpu-load.pending");

    private static bool _runtimeChosen;
    private string _gpuNote = "";

    /// <summary>
    /// Picks the native runtime once per process (Whisper.net loads it only once).
    /// CUDA 13 dropped Maxwell/Pascal/Volta (compute capability &lt; 7.5, e.g. GTX 10xx) and a
    /// CUDA 13 build aborts the whole process on such GPUs, so those go to the CUDA 12 build.
    /// </summary>
    private void ChooseRuntime(AppSettings s)
    {
        if (_runtimeChosen) return;
        _runtimeChosen = true;

        bool crashedLastTime = File.Exists(CrashMarker);
        var gpu = s.UseGpu && !crashedLastTime ? GpuInfo.Query() : null;

        if (gpu is { } g)
        {
            RuntimeOptions.RuntimeLibraryOrder = g.Major * 10 + g.Minor >= 75
                ? [RuntimeLibrary.Cuda, RuntimeLibrary.Cuda12, RuntimeLibrary.Cpu]
                : [RuntimeLibrary.Cuda12, RuntimeLibrary.Cpu];
            _gpuNote = $"{g.Name}, sm_{g.Major}{g.Minor}";
        }
        else
        {
            RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu];
            _gpuNote = crashedLastTime ? "GPU init crashed last time → CPU (delete gpu-load.pending to retry)"
                     : s.UseGpu ? "no NVIDIA GPU found" : "GPU disabled";
        }
    }

    private void SetStatus(string s)
    {
        Status = s;
        StatusChanged?.Invoke(s);
    }

    /// <summary>Loads (or reloads when settings changed) the model. Safe to call many times.</summary>
    public Task EnsureLoadedAsync(AppSettings settings)
    {
        string key = $"{settings.WhisperModel}|{settings.WhisperQuantization}|{settings.UseGpu}|{settings.Language}|{settings.WhisperPrompt}";
        lock (this)
        {
            if (_loadTask != null && _loadedKey == key && !_loadTask.IsFaulted)
                return _loadTask;
            // A previous load (if still running) holds _gate, so loads are serialized.
            _loadedKey = key;
            _loadTask = LoadAsync(settings);
            return _loadTask;
        }
    }

    private async Task LoadAsync(AppSettings s)
    {
        await _gate.WaitAsync();
        try
        {
            _processor?.Dispose(); _processor = null;
            _factory?.Dispose(); _factory = null;

            var type = Enum.Parse<GgmlType>(s.WhisperModel, true);
            var quant = Enum.Parse<QuantizationType>(s.WhisperQuantization, true);
            string path = await EnsureModelFileAsync(type, quant);

            ChooseRuntime(s);
            SetStatus("Loading speech model…");
            bool gpuAttempt = RuntimeOptions.RuntimeLibraryOrder[0] != RuntimeLibrary.Cpu;
            await Task.Run(() =>
            {
                if (gpuAttempt) File.WriteAllText(CrashMarker, DateTime.Now.ToString("O"));
                _factory = WhisperFactory.FromPath(path, new WhisperFactoryOptions { UseGpu = gpuAttempt && s.UseGpu });
                var builder = _factory.CreateBuilder()
                    .WithLanguage(string.IsNullOrWhiteSpace(s.Language) ? "en" : s.Language)
                    .WithNoContext()
                    .WithThreads(Math.Max(2, Environment.ProcessorCount / 2));
                if (!string.IsNullOrWhiteSpace(s.WhisperPrompt))
                    builder = builder.WithPrompt(s.WhisperPrompt);
                _processor = builder.Build();

                // Run one tiny inference so CUDA kernels are exercised while the crash marker is still in place.
                _processor.Process(new float[SampleRate * 2]);
                File.Delete(CrashMarker);
            });

            string runtime = RuntimeOptions.LoadedLibrary?.ToString() ?? "?";
            bool gpu = RuntimeOptions.LoadedLibrary is RuntimeLibrary.Cuda or RuntimeLibrary.Cuda12;
            SetStatus($"Whisper {type} {quant} ready · {(gpu ? "GPU " + runtime : "CPU")} ({_gpuNote})");
        }
        catch (Exception ex)
        {
            SetStatus("Speech model failed: " + ex.Message);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> EnsureModelFileAsync(GgmlType type, QuantizationType quant)
    {
        Directory.CreateDirectory(SettingsService.ModelsFolder);
        string suffix = quant == QuantizationType.NoQuantization ? "" : "-" + quant.ToString().ToLowerInvariant();
        string path = Path.Combine(SettingsService.ModelsFolder, $"ggml-{type.ToString().ToLowerInvariant()}{suffix}.bin");
        if (File.Exists(path)) return path;

        SetStatus($"Downloading Whisper model {type} {quant} (first run only)…");
        string tmp = path + ".download";
        await using (var src = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(type, quant, CancellationToken.None))
        await using (var dst = File.Create(tmp))
        {
            var buffer = new byte[1 << 20];
            long total = 0;
            int read;
            while ((read = await src.ReadAsync(buffer)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read));
                total += read;
                if (total % (20L << 20) < read)
                    SetStatus($"Downloading Whisper model {type} {quant}… {total >> 20} MB");
            }
        }
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    /// <summary>Transcribes 16 kHz mono float samples and returns plain text.</summary>
    public async Task<string> TranscribeAsync(float[] samples, CancellationToken ct = default)
    {
        var load = _loadTask;
        if (load != null)
        {
            try { await load; } catch { return ""; }
        }
        if (_processor == null) return "";

        // Whisper wants at least ~1 s of audio.
        if (samples.Length < SampleRate + SampleRate / 10)
        {
            var padded = new float[SampleRate + SampleRate / 10];
            Array.Copy(samples, padded, samples.Length);
            samples = padded;
        }

        await _gate.WaitAsync(ct);
        try
        {
            var sb = new StringBuilder();
            await foreach (var seg in _processor.ProcessAsync(samples, ct))
            {
                // Drop segments whisper itself thinks are not speech (typical "Thank you." hallucinations).
                if (seg.NoSpeechProbability > 0.8f) continue;
                var text = seg.Text.Trim();
                if (text.Length == 0 || IsNoiseTag(text)) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(text);
            }
            string result = sb.ToString();
            return IsLikelyHallucination(result, samples) ? "" : result;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Phrases Whisper is known to invent from silence / room noise.
    private static readonly HashSet<string> Hallucinations = new(StringComparer.OrdinalIgnoreCase)
    {
        "thank you", "thank you.", "thanks.", "thank you very much.", "thanks for watching!", "thanks for watching.",
        "thank you for watching.", "thank you for watching!", "bye.", "you", "you.", "so.", "okay.",
    };

    private static bool IsLikelyHallucination(string text, float[] samples)
    {
        if (!Hallucinations.Contains(text.Trim())) return false;
        double sum = 0;
        foreach (var v in samples) sum += v * v;
        return Math.Sqrt(sum / samples.Length) < 0.02; // quiet audio + stock phrase → drop it
    }

    private static bool IsNoiseTag(string t)
        => (t.StartsWith('[') && t.EndsWith(']')) || (t.StartsWith('(') && t.EndsWith(')')) || t.StartsWith('♪');

    public void Dispose()
    {
        _processor?.Dispose();
        _factory?.Dispose();
    }
}
