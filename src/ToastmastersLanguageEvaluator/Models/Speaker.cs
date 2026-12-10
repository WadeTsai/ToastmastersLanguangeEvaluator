using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ToastmastersLanguageEvaluator.Models;

public abstract class ObservableBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

/// <summary>One speaker of today's meeting.</summary>
public sealed class Speaker : ObservableBase
{
    private int _index;
    private string _name = "";
    private string _transcript = "";
    private bool _isRecording;
    private bool _canStart = true;
    private string _status = "Ready";

    public int Index
    {
        get => _index;
        set { if (Set(ref _index, value)) OnPropertyChanged(nameof(IndexLabel)); }
    }

    public string IndexLabel => $"{Index}.";

    public string Name
    {
        get => _name;
        set => Set(ref _name, value);
    }

    /// <summary>Full STT result (all takes of this speaker).</summary>
    public string Transcript
    {
        get => _transcript;
        set => Set(ref _transcript, value);
    }

    public bool IsRecording
    {
        get => _isRecording;
        set { if (Set(ref _isRecording, value)) OnPropertyChanged(nameof(CanStop)); }
    }

    /// <summary>Only one speaker can be recorded at a time; the window maintains this.</summary>
    public bool CanStart
    {
        get => _canStart;
        set => Set(ref _canStart, value);
    }

    public bool CanStop => IsRecording;

    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"Speaker {Index}" : Name.Trim();
}
