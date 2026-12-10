using Microsoft.UI.Xaml;
using ToastmastersLanguageEvaluator.Services;

namespace ToastmastersLanguageEvaluator;

public partial class App : Application
{
    private Window? _window;

    public static SettingsService Settings { get; } = new();
    public static TranscriptionService Transcription { get; } = new();

    public App()
    {
        InitializeComponent();
    }

    /// <summary>Title-bar / taskbar icon of a window (the .exe icon comes from ApplicationIcon in the .csproj).</summary>
    public static void SetIcon(Window window)
    {
        string ico = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(ico)) window.AppWindow.SetIcon(ico);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Settings.Load();
        _window = new MainWindow();
        _window.Activate();
    }
}
