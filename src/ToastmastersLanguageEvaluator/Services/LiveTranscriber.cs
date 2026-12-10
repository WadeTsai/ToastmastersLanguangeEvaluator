using System.Text;

namespace ToastmastersLanguageEvaluator.Services;

/// <summary>
/// Pseudo-streaming transcription on top of Whisper:
/// audio accumulates in a "pending" window that is re-transcribed every ~1.5 s (tentative text).
/// When the speaker pauses, or the window grows past <see cref="MaxWindowSeconds"/>, the window is
/// cut at the quietest point, transcribed one final time and the text is committed.
/// </summary>
public sealed class LiveTranscriber
{
    private const int Sr = TranscriptionService.SampleRate;
    private const double MaxWindowSeconds = 15;
    private const double MinCommitSeconds = 4;
    private const double PauseSeconds = 0.6;
    private const double RefreshSeconds = 1.5;

    private readonly TranscriptionService _stt;
    private readonly object _lock = new();
    private readonly List<float> _pending = new();
    private readonly StringBuilder _committed = new();
    private string _tentative = "";
    private int _lastTranscribedLength;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>Raised (on a background thread) with the full text so far.</summary>
    public event Action<string>? TextUpdated;

    public LiveTranscriber(TranscriptionService stt) => _stt = stt;

    public string Text
    {
        get
        {
            if (_tentative.Length == 0) return _committed.ToString();
            return _committed.Length == 0 ? _tentative : _committed + " " + _tentative;
        }
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void AddSamples(float[] samples)
    {
        lock (_lock) _pending.AddRange(samples);
    }

    /// <summary>Stops the loop, transcribes the remaining audio and returns the final text.</summary>
    public async Task<string> StopAsync()
    {
        _cts?.Cancel();
        if (_loop != null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }
        await ProcessAsync(final: true, CancellationToken.None);
        return Text;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(RefreshSeconds), ct);
            try
            {
                await ProcessAsync(final: false, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // keep recording even if one inference fails
            }
        }
    }

    private async Task ProcessAsync(bool final, CancellationToken ct)
    {
        float[] snapshot;
        lock (_lock) snapshot = _pending.ToArray();
        if (snapshot.Length == 0)
        {
            if (final) { _tentative = ""; Raise(); }
            return;
        }

        int cut;
        if (final)
            cut = snapshot.Length;
        else if (snapshot.Length >= MaxWindowSeconds * Sr)
            cut = FindQuietestCut(snapshot, snapshot.Length - (int)(7 * Sr), snapshot.Length - Sr / 2);
        else if (snapshot.Length >= MinCommitSeconds * Sr && TailIsSilent(snapshot))
            cut = snapshot.Length;
        else
            cut = -1;

        if (cut > 0)
        {
            var chunk = snapshot.AsSpan(0, cut).ToArray();
            string text = IsSilence(chunk) ? "" : await _stt.TranscribeAsync(chunk, final ? CancellationToken.None : ct);
            if (text.Length > 0)
            {
                if (_committed.Length > 0) _committed.Append(' ');
                _committed.Append(text);
            }
            lock (_lock) _pending.RemoveRange(0, cut);
            _tentative = "";
            _lastTranscribedLength = 0;
            Raise();
        }
        else if (snapshot.Length - _lastTranscribedLength >= Sr) // at least 1 s of new audio
        {
            _tentative = IsSilence(snapshot) ? "" : await _stt.TranscribeAsync(snapshot, ct);
            _lastTranscribedLength = snapshot.Length;
            Raise();
        }
    }

    private void Raise() => TextUpdated?.Invoke(Text);

    private static double Rms(ReadOnlySpan<float> s)
    {
        if (s.Length == 0) return 0;
        double sum = 0;
        foreach (var v in s) sum += v * v;
        return Math.Sqrt(sum / s.Length);
    }

    private static bool IsSilence(float[] s) => Rms(s) < 0.002;

    /// <summary>The last <see cref="PauseSeconds"/> are much quieter than the window → speaker paused.</summary>
    private static bool TailIsSilent(float[] s)
    {
        int tail = (int)(PauseSeconds * Sr);
        double tailRms = Rms(s.AsSpan(s.Length - tail));
        double allRms = Rms(s);
        return tailRms < Math.Max(0.004, allRms * 0.2);
    }

    private static int FindQuietestCut(float[] s, int from, int to)
    {
        int frame = Sr / 10; // 100 ms
        from = Math.Max(0, from);
        int best = to;
        double bestRms = double.MaxValue;
        for (int pos = from; pos + frame <= to; pos += frame / 2)
        {
            double r = Rms(s.AsSpan(pos, frame));
            if (r < bestRms) { bestRms = r; best = pos + frame / 2; }
        }
        return Math.Clamp(best, 1, s.Length);
    }
}
