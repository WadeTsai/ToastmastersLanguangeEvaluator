using NAudio.Lame;
using NAudio.Wave;

namespace ToastmastersLanguageEvaluator.Services;

/// <summary>
/// Records the microphone as 16 kHz / 16-bit / mono PCM, encodes it to MP3 on the fly
/// and hands float samples to the live transcriber.
/// </summary>
public sealed class AudioRecorder : IDisposable
{
    public static readonly WaveFormat Format = new(16000, 16, 1);

    private WaveInEvent? _waveIn;
    private LameMP3FileWriter? _mp3;
    private TaskCompletionSource? _stopped;

    /// <summary>Raised on the capture thread with normalized [-1, 1] samples.</summary>
    public event Action<float[]>? SamplesAvailable;

    /// <summary>Peak level 0..1 of the latest buffer (for a VU meter).</summary>
    public event Action<float>? LevelChanged;

    public static IReadOnlyList<(int Number, string Name)> GetDevices()
    {
        var list = new List<(int, string)> { (-1, "Windows default microphone") };
        for (int i = 0; i < WaveIn.DeviceCount; i++)
            list.Add((i, WaveIn.GetCapabilities(i).ProductName));
        return list;
    }

    public void Start(string mp3Path, int deviceNumber, int bitrateKbps)
    {
        if (_waveIn != null) throw new InvalidOperationException("Already recording.");

        Directory.CreateDirectory(Path.GetDirectoryName(mp3Path)!);
        _mp3 = new LameMP3FileWriter(mp3Path, Format, bitrateKbps);
        _stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _waveIn = new WaveInEvent
        {
            DeviceNumber = deviceNumber,
            WaveFormat = Format,
            BufferMilliseconds = 100,
            NumberOfBuffers = 4,
        };
        _waveIn.DataAvailable += OnDataAvailable;
        _waveIn.RecordingStopped += OnRecordingStopped;
        _waveIn.StartRecording();
    }

    public Task StopAsync()
    {
        if (_waveIn == null) return Task.CompletedTask;
        _waveIn.StopRecording();
        return _stopped!.Task;
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        _mp3?.Write(e.Buffer, 0, e.BytesRecorded);

        int count = e.BytesRecorded / 2;
        var samples = new float[count];
        float peak = 0;
        for (int i = 0; i < count; i++)
        {
            float s = BitConverter.ToInt16(e.Buffer, i * 2) / 32768f;
            samples[i] = s;
            float a = Math.Abs(s);
            if (a > peak) peak = a;
        }
        SamplesAvailable?.Invoke(samples);
        LevelChanged?.Invoke(peak);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        // Raised after the last DataAvailable, on the capture thread – safe to close the file here.
        _mp3?.Flush();
        _mp3?.Dispose();
        _mp3 = null;

        if (_waveIn != null)
        {
            _waveIn.DataAvailable -= OnDataAvailable;
            _waveIn.RecordingStopped -= OnRecordingStopped;
            _waveIn.Dispose();
            _waveIn = null;
        }

        if (e.Exception != null) _stopped?.TrySetException(e.Exception);
        else _stopped?.TrySetResult();
    }

    public void Dispose()
    {
        try { _waveIn?.StopRecording(); } catch { /* ignore */ }
        _mp3?.Dispose();
        _waveIn?.Dispose();
    }
}
