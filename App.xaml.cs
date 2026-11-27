using Microsoft.UI.Xaml;

namespace NovaPlayer;

public partial class App : Application
{
    private MainWindow? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();

        // Двойной клик по .mp4/.mkv и т.д. запускает: NovaPlayer.exe "путь\к\файлу"
        var cli = Environment.GetCommandLineArgs();
        _ = _window.StartAsync(cli.Length > 1 ? cli[1] : null);
    }
}
