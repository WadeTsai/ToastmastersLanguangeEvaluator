using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ToastmastersLanguageEvaluator.Models;
using ToastmastersLanguageEvaluator.Services;
using Windows.Graphics;

namespace ToastmastersLanguageEvaluator;

public sealed partial class MainWindow : Window
{
    private readonly ObservableCollection<Speaker> _speakers = new();
    private readonly LlmService _llm = new();
    private readonly DispatcherQueueTimer _recTimer;

    private Speaker? _selected;
    private bool _suppressTextChanged;

    // Current recording
    private Speaker? _recSpeaker;
    private AudioRecorder? _recorder;
    private LiveTranscriber? _transcriber;
    private string _recPrefix = "";
    private string _recBasePath = "";
    private Stopwatch _recClock = new();
    private float _level;

    private CancellationTokenSource? _evalCts;

    // At most one of each child window is open at a time.
    private SettingsWindow? _settingsWindow;
    private EvaluationWindow? _resultWindow;

    private static AppSettings S => App.Settings.Current;

    private string TodayFolder => Path.Combine(S.OutputFolder, DateTime.Now.ToString("yyyy-MM-dd"));
    private string SessionFile => Path.Combine(TodayFolder, "session.json");

    public MainWindow()
    {
        InitializeComponent();
        App.SetIcon(this);
        AppWindow.Resize(new SizeInt32(1320, 860));
        ExtendsContentIntoTitleBar = false;

        SpeakerList.ItemsSource = _speakers;
        _speakers.CollectionChanged += (_, _) => Renumber();

        _recTimer = DispatcherQueue.CreateTimer();
        _recTimer.Interval = TimeSpan.FromMilliseconds(200);
        _recTimer.Tick += (_, _) => OnRecTick();

        App.Transcription.StatusChanged += s => DispatcherQueue.TryEnqueue(() => SttStatusText.Text = s);
        App.Settings.Saved += (_, _) => { LoadProviders(); _ = LoadModelAsync(); };

        LoadProviders();
        RestoreSession();
        if (_speakers.Count == 0) AddSpeaker();
        SpeakerList.SelectedIndex = 0;

        Closed += MainWindow_Closed;
        _ = LoadModelAsync();
    }

    // ------------------------------------------------------------------ speakers

    private Speaker AddSpeaker(string name = "", string transcript = "")
    {
        var sp = new Speaker { Name = name, Transcript = transcript, CanStart = _recSpeaker == null };
        if (!string.IsNullOrEmpty(transcript)) sp.Status = $"{CountWords(transcript)} words";
        _speakers.Add(sp);
        return sp;
    }

    private void Renumber()
    {
        for (int i = 0; i < _speakers.Count; i++) _speakers[i].Index = i + 1;
    }

    private void AddSpeaker_Click(object sender, RoutedEventArgs e)
    {
        var sp = AddSpeaker();
        SpeakerList.SelectedItem = sp;
        SpeakerList.ScrollIntoView(sp);
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Speaker sp) return;
        if (!string.IsNullOrWhiteSpace(sp.Transcript))
        {
            var dlg = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = $"Remove {sp.DisplayName}?",
                Content = "The transcript will be removed from the list. Files already saved on disk are kept.",
                PrimaryButtonText = "Remove",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        }
        _speakers.Remove(sp);
        SaveSession();
    }

    private void SpeakerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_selected != null) _selected.PropertyChanged -= Selected_PropertyChanged;
        _selected = SpeakerList.SelectedItem as Speaker;
        if (_selected != null) _selected.PropertyChanged += Selected_PropertyChanged;
        RefreshTranscriptPane(scrollToEnd: true);
    }

    private void Selected_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Speaker.Transcript) or nameof(Speaker.Name) or nameof(Speaker.IsRecording))
            RefreshTranscriptPane(scrollToEnd: _selected?.IsRecording == true);
    }

    private void RefreshTranscriptPane(bool scrollToEnd)
    {
        var sp = _selected;
        TranscriptHeader.Text = sp == null ? "Live transcript"
            : sp.IsRecording ? $"● Recording — {sp.DisplayName}" : $"Transcript — {sp.DisplayName}";
        TranscriptBox.IsReadOnly = sp == null || sp.IsRecording;
        LevelMeter.Visibility = sp?.IsRecording == true ? Visibility.Visible : Visibility.Collapsed;

        string text = sp?.Transcript ?? "";
        if (TranscriptBox.Text != text)
        {
            _suppressTextChanged = true;
            TranscriptBox.Text = text;
            _suppressTextChanged = false;
            if (scrollToEnd) ScrollTranscriptToEnd();
        }
        WordCountText.Text = sp == null ? "" : $"{CountWords(text)} words";
    }

    private void TranscriptBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextChanged || _selected == null || _selected.IsRecording) return;
        _selected.Transcript = TranscriptBox.Text; // manual corrections
        WordCountText.Text = $"{CountWords(TranscriptBox.Text)} words";
        SaveSession();
    }

    private void ScrollTranscriptToEnd()
    {
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            var sv = FindChild<ScrollViewer>(TranscriptBox);
            sv?.ChangeView(null, sv.ScrollableHeight, null, true);
        });
    }

    // ------------------------------------------------------------------ recording

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Speaker sp || _recSpeaker != null) return;

        SpeakerList.SelectedItem = sp;
        _recBasePath = NextBasePath(sp);

        try
        {
            _recorder = new AudioRecorder();
            _transcriber = new LiveTranscriber(App.Transcription);
            _recPrefix = string.IsNullOrWhiteSpace(sp.Transcript) ? "" : sp.Transcript.TrimEnd() + Environment.NewLine + Environment.NewLine;

            _recorder.SamplesAvailable += _transcriber.AddSamples;
            _recorder.LevelChanged += l => _level = Math.Max(l, _level * 0.85f);
            _transcriber.TextUpdated += text => DispatcherQueue.TryEnqueue(() =>
            {
                if (_recSpeaker == sp) sp.Transcript = _recPrefix + text;
            });

            _recorder.Start(_recBasePath + ".mp3", S.MicrophoneDevice, S.Mp3BitrateKbps);
        }
        catch (Exception ex)
        {
            _recorder?.Dispose();
            _recorder = null;
            _transcriber = null;
            await ShowErrorAsync("Cannot start recording", ex.Message);
            return;
        }

        _recSpeaker = sp;
        sp.IsRecording = true;
        foreach (var s in _speakers) s.CanStart = false;
        _transcriber.Start();
        _recClock = Stopwatch.StartNew();
        _recTimer.Start();
        EvaluateButton.IsEnabled = false;
        RefreshTranscriptPane(true);

        if (!App.Transcription.IsReady) _ = LoadModelAsync();
    }

    private void OnRecTick()
    {
        if (_recSpeaker == null) return;
        _recSpeaker.Status = $"● REC {_recClock.Elapsed:mm\\:ss}  →  {Path.GetFileName(_recBasePath)}.mp3";
        LevelMeter.Value = _level;
        _level *= 0.8f;
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Speaker sp || sp != _recSpeaker) return;
        await StopRecordingAsync();
    }

    private async Task StopRecordingAsync()
    {
        var sp = _recSpeaker;
        if (sp == null || _recorder == null || _transcriber == null) return;

        _recTimer.Stop();
        var duration = _recClock.Elapsed;
        sp.IsRecording = false;           // disables Stop
        sp.Status = "Finishing transcription…";

        string mp3 = _recBasePath + ".mp3";
        string txt = _recBasePath + ".txt";
        string? error = null;
        try
        {
            await _recorder.StopAsync();
        }
        catch (Exception ex) { error = "Recording error: " + ex.Message; }

        string take = "";
        try
        {
            take = await _transcriber.StopAsync();
        }
        catch (Exception ex) { error = "Transcription error: " + ex.Message; }

        sp.Transcript = _recPrefix + take;
        try
        {
            await File.WriteAllTextAsync(txt, take, Encoding.UTF8);
        }
        catch (Exception ex) { error = "Cannot save txt: " + ex.Message; }

        _recorder.Dispose();
        _recorder = null;
        _transcriber = null;
        _recSpeaker = null;
        foreach (var s in _speakers) s.CanStart = true;
        EvaluateButton.IsEnabled = true;

        string name = Path.GetFileName(_recBasePath);
        sp.Status = error ?? $"Saved {name}.mp3 + .txt  ({duration:mm\\:ss}, {CountWords(take)} words)";
        RefreshTranscriptPane(true);
        SaveSession();
    }

    /// <summary>Output\yyyy-MM-dd\{Name}_{NN}[ _take2 ] (without extension).</summary>
    private string NextBasePath(Speaker sp)
    {
        Directory.CreateDirectory(TodayFolder);
        string safe = string.Concat(sp.DisplayName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        string basePath = Path.Combine(TodayFolder, $"{safe}_{sp.Index:00}");
        string candidate = basePath;
        for (int take = 2; File.Exists(candidate + ".mp3") || File.Exists(candidate + ".txt"); take++)
            candidate = $"{basePath}_take{take}";
        return candidate;
    }

    // ------------------------------------------------------------------ evaluation

    private bool _loadingProviders;

    private void LoadProviders()
    {
        _loadingProviders = true;
        ProviderCombo.ItemsSource = S.Providers;
        ProviderCombo.SelectedItem = S.Provider;
        _loadingProviders = false;
        ModelText.Text = S.Provider.Model;
    }

    private void ProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProviders || ProviderCombo.SelectedItem is not LlmProviderSettings p) return;
        ModelText.Text = p.Model;
        if (string.Equals(p.Name, S.SelectedProvider, StringComparison.OrdinalIgnoreCase)) return;
        var copy = App.Settings.Clone();
        copy.SelectedProvider = p.Name;
        App.Settings.Save(copy); // raises Saved → LoadProviders
    }

    private string BuildTranscripts()
    {
        var sb = new StringBuilder();
        foreach (var s in _speakers.Where(s => !string.IsNullOrWhiteSpace(s.Transcript)))
        {
            sb.AppendLine($"### Speaker {s.Index}: {s.DisplayName}");
            sb.AppendLine(s.Transcript.Trim());
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>True when a speaker transcript (.txt, written on Stop) is newer than the given time.</summary>
    private bool RecordingsChangedSince(DateTime time) =>
        new DirectoryInfo(TodayFolder).GetFiles("*.txt").Any(f =>
            !ResultFiles.IsScriptFile(f.Name) && f.LastWriteTime > time);

    private async void Evaluate_Click(object sender, RoutedEventArgs e)
    {
        if (_evalCts != null)
        {
            _evalCts.Cancel();
            return;
        }

        ResultView? existing = null;
        try { existing = ResultFiles.LoadLatest(TodayFolder); }
        catch (Exception ex) { await ShowErrorAsync("Cannot read the saved result", ex.Message); }
        if (existing != null)
        {
            bool changed = RecordingsChangedSince(existing.Created);
            var dlg = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "Language Evaluation already exists",
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"Today's output folder already has a Language Evaluation from {existing.Created:HH:mm}." +
                           (changed ? "\n\n⚠ Recordings were added or changed after it was created, so it does not cover everything." : "") +
                           $"\n\nOpen the existing result, or send the transcripts to {S.Provider.DisplayName} again (uses your API quota)?",
                },
                PrimaryButtonText = "Open existing result",
                SecondaryButtonText = $"Ask {S.Provider.DisplayName.Split(' ').Last()} again",
                CloseButtonText = "Cancel",
                DefaultButton = changed ? ContentDialogButton.Secondary : ContentDialogButton.Primary,
            };
            var choice = await dlg.ShowAsync();
            if (choice == ContentDialogResult.None) return;
            if (choice == ContentDialogResult.Primary)
            {
                ShowResultWindow(existing);
                EvalStatus.Text = $"Opened the result from {existing.Created:HH:mm}.";
                return;
            }
        }

        await RunEvaluationAsync();
    }

    /// <summary>Only one result window: the same result is brought to the front, another one replaces it in place.</summary>
    private void ShowResultWindow(ResultView view)
    {
        if (_resultWindow != null && string.Equals(_resultWindow.ScriptPath, view.ScriptPath, StringComparison.OrdinalIgnoreCase))
        {
            _resultWindow.BringToFront();
            return;
        }

        string transcripts = BuildTranscripts();
        // Lets the result window create the slides when the .html is missing (older results, or a failed slides step).
        Func<string, IProgress<string>, CancellationToken, Task> createSlides =
            (script, progress, ct) => WriteSlidesAsync(ProviderOf(view), "", script, transcripts, view.SlidesPath, progress, ct);
        var window = new EvaluationWindow(view, createSlides);

        if (_resultWindow != null)
        {
            // Open the new result where the old one was, then close the old one.
            window.AppWindow.MoveAndResize(new RectInt32(
                _resultWindow.AppWindow.Position.X, _resultWindow.AppWindow.Position.Y,
                _resultWindow.AppWindow.Size.Width, _resultWindow.AppWindow.Size.Height));
            _resultWindow.Close();
        }

        _resultWindow = window;
        window.Closed += (_, _) => { if (_resultWindow == window) _resultWindow = null; };
        window.Activate();
    }

    /// <summary>The provider that created a saved result (falls back to the selected one).</summary>
    private static LlmProviderSettings ProviderOf(ResultView view) =>
        S.Providers.FirstOrDefault(p => string.Equals(p.Name, view.Provider, StringComparison.OrdinalIgnoreCase)) ?? S.Provider;

    /// <summary>Renders the deck from the main answer's ===SLIDES=== JSON, or asks the LLM for it separately.</summary>
    private async Task WriteSlidesAsync(LlmProviderSettings provider, string slidesJson, string script, string transcripts,
        string slidesPath, IProgress<string>? progress, CancellationToken ct)
    {
        var deck = SlidesBuilder.TryParse(slidesJson, out _);
        if (deck == null)
        {
            progress?.Report("Creating slides…");
            string json = await _llm.GenerateSlidesJsonAsync(provider, S.SystemPrompt, script, transcripts, ct, progress);
            deck = SlidesBuilder.TryParse(json, out var error) ?? throw new InvalidOperationException(error);
        }
        string html = SlidesBuilder.Render(deck, DateTime.Now, $"{provider.DisplayName} ({provider.Model})");
        await File.WriteAllTextAsync(slidesPath, html, Encoding.UTF8, ct);
    }

    private async Task RunEvaluationAsync()
    {
        string transcripts = BuildTranscripts();
        if (transcripts.Length == 0)
        {
            await ShowErrorAsync("Nothing to evaluate", "No speaker has a transcript yet. Record at least one speaker first.");
            return;
        }

        var provider = S.Provider;
        string userPrompt = LlmService.BuildUserPrompt(S, transcripts);

        _evalCts = new CancellationTokenSource();
        var ct = _evalCts.Token;
        EvalProgress.IsActive = true;
        EvalStatus.Text = $"Asking {provider.DisplayName} ({provider.Model})… click the button again to cancel.";
        // Progress<T> captures the UI context, so retry messages land on the UI thread.
        var progress = new Progress<string>(msg => EvalStatus.Text = msg + "  (click the button again to cancel)");
        try
        {
            var result = await _llm.EvaluateAsync(provider, S.SystemPrompt, userPrompt, ct, progress);

            // "### Speaker N" in the prompt → that speaker's name, for the feedback file names.
            var names = _speakers.ToDictionary(s => s.Index, s => s.DisplayName);
            var view = ResultFiles.Save(TodayFolder, DateTime.Now, result, names);

            string slidesNote = " and slides";
            try
            {
                await WriteSlidesAsync(provider, result.SlidesJson, result.Script, transcripts, view.SlidesPath, progress, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                slidesNote = $" (slides failed: {ex.Message.Split('\n')[0]} – use Create slides in the result window)";
            }

            int speakersWithText = _speakers.Count(s => !string.IsNullOrWhiteSpace(s.Transcript));
            string missing = result.Feedback.Count < speakersWithText
                ? $" ⚠ {provider.DisplayName} wrote feedback for only {result.Feedback.Count} of {speakersWithText} speakers."
                : "";
            EvalStatus.Text = $"Done · saved the script, {result.Feedback.Count} feedback files{slidesNote}.{missing}";
            ShowResultWindow(view);
        }
        catch (OperationCanceledException)
        {
            EvalStatus.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            EvalStatus.Text = "Failed.";
            await ShowErrorAsync($"{provider.DisplayName} request failed", ex.Message);
        }
        finally
        {
            _evalCts.Dispose();
            _evalCts = null;
            EvalProgress.IsActive = false;
        }
    }

    // ------------------------------------------------------------------ misc

    private async Task LoadModelAsync()
    {
        try { await App.Transcription.EnsureLoadedAsync(S); }
        catch { /* status text already shows the error */ }
    }

    /// <summary>Only one Settings window: a second click brings the open one to the front.</summary>
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.BringToFront();
            return;
        }
        var window = new SettingsWindow();
        _settingsWindow = window;
        window.Closed += (_, _) => { if (_settingsWindow == window) _settingsWindow = null; };
        window.Activate();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(TodayFolder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{TodayFolder}\"") { UseShellExecute = true });
    }

    private async void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        // Closing the main window ends the app, so close its child windows too.
        _settingsWindow?.Close();
        _resultWindow?.Close();

        if (_recSpeaker != null)
        {
            try { await _recorder!.StopAsync(); } catch { }
            _recorder?.Dispose();
        }
        SaveSession();
    }

    private sealed record SessionSpeaker(string Name, string Transcript);

    /// <summary>Keeps today's speakers/transcripts so an accidental close does not lose them.</summary>
    private void SaveSession()
    {
        try
        {
            Directory.CreateDirectory(TodayFolder);
            var data = _speakers.Select(s => new SessionSpeaker(s.Name, s.Transcript)).ToList();
            File.WriteAllText(SessionFile, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* best effort */ }
    }

    private void RestoreSession()
    {
        try
        {
            if (!File.Exists(SessionFile)) return;
            var data = JsonSerializer.Deserialize<List<SessionSpeaker>>(File.ReadAllText(SessionFile));
            foreach (var s in data ?? []) AddSpeaker(s.Name, s.Transcript);
        }
        catch { /* ignore corrupt session */ }
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = title,
            Content = new ScrollViewer { Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }, MaxHeight = 400 },
            CloseButtonText = "OK",
        };
        await dlg.ShowAsync();
    }

    private static int CountWords(string text)
        => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) return t;
            var found = FindChild<T>(child);
            if (found != null) return found;
        }
        return null;
    }
}
