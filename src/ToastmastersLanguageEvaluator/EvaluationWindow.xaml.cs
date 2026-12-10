using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ToastmastersLanguageEvaluator.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;

namespace ToastmastersLanguageEvaluator;

public sealed partial class EvaluationWindow : Window
{
    private const double WordsPerMinute = 140; // typical speaking pace at rate 1.0

    private readonly string _scriptPath;
    private readonly SpeechSynthesizer _synth = new();
    private readonly MediaPlayer _player = new();
    private readonly DispatcherQueueTimer _timer;
    private bool _speaking;

    private readonly string _slidesPath;
    private readonly Func<string, IProgress<string>, CancellationToken, Task> _createSlides;
    private readonly CancellationTokenSource _closing = new();

    /// <summary>The script file this window shows; used to keep a single result window.</summary>
    public string ScriptPath => _scriptPath;

    /// <param name="createSlides">Creates the deck at <see cref="ResultView.SlidesPath"/> from the given script.</param>
    public EvaluationWindow(ResultView view, Func<string, IProgress<string>, CancellationToken, Task> createSlides)
    {
        InitializeComponent();
        App.SetIcon(this);
        AppWindow.Resize(new SizeInt32(1100, 820));
        _scriptPath = view.ScriptPath;
        _slidesPath = view.SlidesPath;
        _createSlides = createSlides;
        UpdateSlidesButton();

        string model = string.IsNullOrEmpty(view.Model) ? "" : $" ({view.Model})";
        SourceText.Text = $"{view.Provider}{model} · {view.Created:yyyy-MM-dd HH:mm} · " +
                          (view.FeedbackFiles.Count == 0
                              ? "no speaker feedback files"
                              : $"{view.FeedbackFiles.Count} speaker feedback files saved in the output folder");
        ScriptBox.Text = view.Script;

        // Voices: English first, remembered choice selected.
        var voices = SpeechSynthesizer.AllVoices
            .OrderByDescending(v => v.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            .ThenBy(v => v.Language).ThenBy(v => v.DisplayName)
            .ToList();
        VoiceCombo.ItemsSource = voices;
        var s = App.Settings.Current;
        VoiceCombo.SelectedItem = voices.FirstOrDefault(v => v.Id == s.TtsVoiceId)
                                  ?? voices.FirstOrDefault(v => v.Language.Equals("en-US", StringComparison.OrdinalIgnoreCase))
                                  ?? voices.FirstOrDefault();
        RateSlider.Value = s.TtsSpeakingRate is >= 0.6 and <= 1.5 ? s.TtsSpeakingRate : 1.0;
        RateSlider.ValueChanged += (_, _) => { RateText.Text = $"{RateSlider.Value:0.00}x"; UpdateScriptInfo(); };
        RateText.Text = $"{RateSlider.Value:0.00}x";

        _player.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() => SetSpeaking(false));
        _player.MediaFailed += (_, e) => DispatcherQueue.TryEnqueue(() => { SetSpeaking(false); PlaybackText.Text = e.ErrorMessage; });

        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(250);
        _timer.Tick += (_, _) => UpdatePlayback();

        UpdateScriptInfo();
        Closed += (_, _) => { _closing.Cancel(); _timer.Stop(); _player.Dispose(); _synth.Dispose(); RememberVoice(); };
    }

    private async void Speak_Click(object sender, RoutedEventArgs e)
    {
        if (_speaking)
        {
            _player.Pause();
            _player.Source = null;
            SetSpeaking(false);
            return;
        }

        string text = ScriptBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;

        try
        {
            SpeakButton.IsEnabled = false;
            if (VoiceCombo.SelectedItem is VoiceInformation v) _synth.Voice = v;
            _synth.Options.SpeakingRate = RateSlider.Value;
            _synth.Options.AppendedSilence = SpeechAppendedSilence.Default;
            _synth.Options.PunctuationSilence = SpeechPunctuationSilence.Default;

            var stream = await _synth.SynthesizeTextToStreamAsync(text);
            _player.Source = MediaSource.CreateFromStream(stream, stream.ContentType);
            _player.Play();
            SetSpeaking(true);
            RememberVoice();
        }
        catch (Exception ex)
        {
            PlaybackText.Text = "TTS failed: " + ex.Message;
            SetSpeaking(false);
        }
        finally
        {
            SpeakButton.IsEnabled = true;
        }
    }

    private void SetSpeaking(bool speaking)
    {
        _speaking = speaking;
        SpeakLabel.Text = speaking ? "Stop" : "Speak";
        SpeakIcon.Glyph = speaking ? "" : "";
        if (speaking) _timer.Start(); else { _timer.Stop(); UpdatePlayback(); }
    }

    private void UpdatePlayback()
    {
        var session = _player.PlaybackSession;
        if (_player.Source == null) { PlaybackText.Text = ""; return; }
        PlaybackText.Text = $"{session.Position:mm\\:ss} / {session.NaturalDuration:mm\\:ss}";
    }

    private void ScriptBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateScriptInfo();

    private void UpdateScriptInfo()
    {
        if (ScriptInfo == null) return;
        int words = ScriptBox.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        var est = TimeSpan.FromMinutes(words / (WordsPerMinute * RateSlider.Value));
        string warn = est > TimeSpan.FromMinutes(5) ? "  ⚠ longer than 5 minutes" : "";
        ScriptInfo.Text = $"{words} words · about {est:m\\:ss} when read aloud{warn}. You can edit the script before pressing Speak.";
    }

    private void RememberVoice()
    {
        var copy = App.Settings.Clone();
        if (VoiceCombo.SelectedItem is VoiceInformation v) copy.TtsVoiceId = v.Id;
        copy.TtsSpeakingRate = RateSlider.Value;
        App.Settings.Save(copy);
    }

    private void CopyScript_Click(object sender, RoutedEventArgs e)
    {
        var dp = new DataPackage();
        dp.SetText(ScriptBox.Text);
        Clipboard.SetContent(dp);
    }

    /// <summary>Brings the window back from minimized and to the front.</summary>
    public void BringToFront()
    {
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } p)
            p.Restore();
        Activate();
    }

    private void UpdateSlidesButton()
    {
        bool exists = File.Exists(_slidesPath);
        SlidesLabel.Text = exists ? "Open slides" : "Create slides";
        ToolTipService.SetToolTip(SlidesButton, exists
            ? "Open the slide deck in your default browser (← → / clicker to navigate, F for full screen)"
            : "Ask the LLM for the slide content of this script, then open the deck in your browser");
    }

    private async void Slides_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_slidesPath))
        {
            SlidesButton.IsEnabled = false;
            SlidesIcon.Visibility = Visibility.Collapsed;
            SlidesProgress.Visibility = Visibility.Visible;
            SlidesProgress.IsActive = true;
            SlidesLabel.Text = "Creating slides…";
            try
            {
                var progress = new Progress<string>(msg => SlidesLabel.Text = msg.Contains(" is busy") ? "Busy, retrying…" : msg.Contains("switching to") ? "Trying another model…" : msg);
                await _createSlides(ScriptBox.Text, progress, _closing.Token);
            }
            catch (OperationCanceledException)
            {
                return; // window closed
            }
            catch (Exception ex)
            {
                await new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = "Could not create the slides",
                    Content = new ScrollViewer { MaxHeight = 400, Content = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } },
                    CloseButtonText = "OK",
                }.ShowAsync();
                return;
            }
            finally
            {
                SlidesProgress.IsActive = false;
                SlidesProgress.Visibility = Visibility.Collapsed;
                SlidesIcon.Visibility = Visibility.Visible;
                SlidesButton.IsEnabled = true;
                UpdateSlidesButton();
            }
        }

        // UseShellExecute opens the .html with the default browser.
        Process.Start(new ProcessStartInfo(_slidesPath) { UseShellExecute = true });
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_scriptPath}\"") { UseShellExecute = true });
    }
}
