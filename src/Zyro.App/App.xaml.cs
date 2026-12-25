using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Serilog;
using Zyro.App.Services;

namespace Zyro.App;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;

    public string LogDirectory { get; private set; } = string.Empty;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            name: @"Local\Zyro_DualAudio_SingleInstance_Mutex",
            createdNew: out bool isFirstInstance);

        if (!isFirstInstance)
        {
            MessageBox.Show(
                "Zyro is already running in the system tray (bottom-right corner of your taskbar). Click its tray icon to open the window.",
                "Zyro is already running",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        try
        {
            LogDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Zyro",
                "logs");
            Directory.CreateDirectory(LogDirectory);

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.File(
                    Path.Combine(LogDirectory, "zyro-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 10)
                .CreateLogger();

            Log.Information("=== Zyro Desktop App Starting ===");

            var mainWindow = new MainWindow(LogDirectory);
            MainWindow = mainWindow;
            mainWindow.Show();
        }
        catch (Exception ex)
        {
            ReportFatalError("Zyro failed during startup", ex);
            Shutdown(1);
        }
    }

    public void ApplyTheme(bool isDark)
    {
        string themeFile = isDark ? "DarkTheme.xaml" : "LightTheme.xaml";
        var uri = new Uri($"pack://application:,,,/Zyro.App;component/Themes/{themeFile}", UriKind.Absolute);
        Resources.MergedDictionaries[0] = new ResourceDictionary { Source = uri };
        WindowsAccentService.Initialize(isDark);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ReportFatalError("Zyro encountered an unexpected UI error", e.Exception);
        e.Handled = true;
        Shutdown(1);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            ReportFatalError("Zyro encountered a fatal background error", ex);
        }
    }

    private static void ReportFatalError(string title, Exception ex)
    {
        try { Log.Fatal(ex, title); Log.CloseAndFlush(); } catch { }

        MessageBox.Show(
            $"{ex.GetType().Name}: {ex.Message}\n\n{ex.InnerException?.Message}\n\nFull details saved in %AppData%\\Zyro\\logs",
            title,
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("=== Zyro Desktop App Exiting ===");
        Log.CloseAndFlush();

        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
    }
}