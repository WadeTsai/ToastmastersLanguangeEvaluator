using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ToastmastersLanguageEvaluator.Services;
using Whisper.net.Ggml;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace ToastmastersLanguageEvaluator;

public sealed partial class SettingsWindow : Window
{
    private sealed record MicItem(int Number, string Name);

    private readonly AppSettings _work;
    private LlmProviderSettings _provider;

    public SettingsWindow()
    {
        InitializeComponent();
        App.SetIcon(this);
        AppWindow.Resize(new SizeInt32(980, 900));
        _work = App.Settings.Clone();
        _provider = _work.Provider;
        ShowProviderFields();
        ProviderCombo.ItemsSource = _work.Providers;
        ProviderCombo.SelectedItem = _provider;

        SystemPromptBox.Text = _work.SystemPrompt;
        UserPromptBox.Text = _work.UserPromptTemplate;

        WhisperModelCombo.ItemsSource = Enum.GetNames<GgmlType>();
        WhisperModelCombo.SelectedItem = _work.WhisperModel;
        QuantCombo.ItemsSource = Enum.GetNames<QuantizationType>();
        QuantCombo.SelectedItem = _work.WhisperQuantization;
        LanguageBox.Text = _work.Language;
        GpuToggle.IsOn = _work.UseGpu;
        WhisperPromptBox.Text = _work.WhisperPrompt;

        var mics = AudioRecorder.GetDevices().Select(d => new MicItem(d.Number, d.Name)).ToList();
        MicCombo.ItemsSource = mics;
        MicCombo.SelectedItem = mics.FirstOrDefault(m => m.Number == _work.MicrophoneDevice) ?? mics[0];
        BitrateCombo.ItemsSource = new[] { 24, 32, 48, 64 };
        BitrateCombo.SelectedItem = _work.Mp3BitrateKbps;
        if (BitrateCombo.SelectedIndex < 0) BitrateCombo.SelectedItem = 32;

        OutputFolderBox.Text = _work.OutputFolder;
    }

    private static string HelpFor(LlmProviderSettings p) => p.IsGemini
        ? "Get a key at https://aistudio.google.com/apikey (free tier). Model: gemini-flash-latest (always the newest Flash) or a fixed one such as " +
          "gemini-3.8-flash. Pro models need a paid plan. You may paste the full URL from AI Studio's cURL quickstart as the endpoint."
        : "Meta Model API (OpenAI-compatible). Create a key at https://dev.meta.ai → API keys (starts with LLM_). " +
          "Models: muse-spark-1.3 (recommended), muse-spark-1.2, muse-spark-1.1; the cheaper *-contributor variants let Meta train on your prompts. " +
          "Pay-as-you-go: no general free tier.";

    private void ShowProviderFields()
    {
        EndpointBox.Text = _provider.Endpoint;
        ModelBox.Text = _provider.Model;
        FallbackBox.Text = _provider.FallbackModels;
        ApiKeyBox.Password = _provider.ApiKey;
        ProviderHelp.Text = HelpFor(_provider);
        TestResult.Text = "";
    }

    private void ProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProviderCombo.SelectedItem is not LlmProviderSettings p || p == _provider) return;
        CommitProviderFields();
        _provider = p;
        ShowProviderFields();
    }

    private void CommitProviderFields()
    {
        _provider.Endpoint = EndpointBox.Text.Trim();
        _provider.Model = ModelBox.Text.Trim();
        _provider.FallbackModels = FallbackBox.Text.Trim();
        _provider.ApiKey = ApiKeyBox.Password.Trim();
    }

    private void ResetProvider_Click(object sender, RoutedEventArgs e)
    {
        var def = AppSettings.DefaultProviders().First(d => d.Name == _provider.Name);
        EndpointBox.Text = def.Endpoint;
        ModelBox.Text = def.Model;
        FallbackBox.Text = def.FallbackModels;
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        CommitProviderFields();
        TestButton.IsEnabled = false;
        TestProgress.IsActive = true;
        TestResult.Text = "";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var r = await new LlmService().EvaluateAsync(_provider, "You are a test endpoint.", "Reply with the single word: OK", cts.Token);
            TestResult.Text = "✔ " + r.Raw.Trim().Split('\n')[0];
        }
        catch (Exception ex)
        {
            TestResult.Text = "✖ " + ex.Message.Split('\n')[0];
            ToolTipService.SetToolTip(TestResult, ex.Message);
        }
        finally
        {
            TestButton.IsEnabled = true;
            TestProgress.IsActive = false;
        }
    }

    private void ResetPrompts_Click(object sender, RoutedEventArgs e)
    {
        SystemPromptBox.Text = AppSettings.DefaultSystemPrompt;
        UserPromptBox.Text = AppSettings.DefaultUserPromptTemplate;
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null) OutputFolderBox.Text = folder.Path;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        CommitProviderFields();
        _work.SelectedProvider = _provider.Name;
        _work.SystemPrompt = SystemPromptBox.Text;
        _work.UserPromptTemplate = UserPromptBox.Text;
        _work.WhisperModel = WhisperModelCombo.SelectedItem as string ?? _work.WhisperModel;
        _work.WhisperQuantization = QuantCombo.SelectedItem as string ?? _work.WhisperQuantization;
        _work.Language = string.IsNullOrWhiteSpace(LanguageBox.Text) ? "en" : LanguageBox.Text.Trim();
        _work.UseGpu = GpuToggle.IsOn;
        _work.WhisperPrompt = WhisperPromptBox.Text;
        if (MicCombo.SelectedItem is MicItem mic) _work.MicrophoneDevice = mic.Number;
        if (BitrateCombo.SelectedItem is int br) _work.Mp3BitrateKbps = br;
        if (!string.IsNullOrWhiteSpace(OutputFolderBox.Text)) _work.OutputFolder = OutputFolderBox.Text.Trim();

        App.Settings.Save(_work);
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Brings the window back from minimized and to the front.</summary>
    public void BringToFront()
    {
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } p)
            p.Restore();
        Activate();
    }
}
