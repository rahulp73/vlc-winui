using Microsoft.UI.Xaml;

namespace VlcWinUI;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        this.InitializeComponent();
        this.UnhandledException += (s, e) =>
        {
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(System.AppContext.BaseDirectory, "startup_error.log"),
                $"{e.Message}\r\n{e.Exception}");
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            _window = new MainWindow();
            _window.Activate();
        }
        catch (System.Exception ex)
        {
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(System.AppContext.BaseDirectory, "startup_error.log"),
                $"OnLaunched: {ex}");
            throw;
        }
    }
}
