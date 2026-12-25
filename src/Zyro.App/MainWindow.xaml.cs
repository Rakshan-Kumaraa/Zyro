using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Zyro.App.Services;
using Zyro.App.ViewModels;

namespace Zyro.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private TrayIconService? _trayIcon;
    private bool _allowRealClose;

    private static readonly Geometry MaximizeGeometry = Geometry.Parse("M 0,0 H 9 V 9 H 0 Z");
    private static readonly Geometry RestoreGeometry = Geometry.Parse("M 0,2 H 7 V 9 H 0 Z M 2,2 V 0 H 9 V 7 H 7");

    public MainWindow(string logDirectory)
    {
        InitializeComponent();

        _viewModel = new MainViewModel(logDirectory);
        DataContext = _viewModel;

        if (Application.Current is App app)
        {
            app.ApplyTheme(_viewModel.IsDarkTheme);
        }

        _viewModel.ThemeChanged += OnThemeChanged;
        _viewModel.TrayTooltipChanged += tip => _trayIcon?.UpdateTooltip(tip);

        SourceInitialized += OnSourceInitialized;
        StateChanged += OnWindowStateChanged;
        Closing += OnWindowClosing;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        WindowBackdropHelper.Apply(this, _viewModel.IsDarkTheme);

        _trayIcon = new TrayIconService(
            this,
            WindowsAccentService.CurrentAccent,
            onOpen: RestoreFromTray,
            onTogglePlayback: () => Dispatcher.Invoke(() =>
            {
                if (_viewModel.ToggleStartStopCommand.CanExecute(null))
                {
                    _viewModel.ToggleStartStopCommand.Execute(null);
                }
            }),
            onExit: () => _ = ExitApplicationAsync());
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            // Prevent borderless window from clipping 7px past monitor edges on Windows
            RootBorder.Margin = new Thickness(7);
            MaxRestoreGlyph.Data = RestoreGeometry;
        }
        else
        {
            RootBorder.Margin = new Thickness(0);
            MaxRestoreGlyph.Data = MaximizeGeometry;
        }
    }

    private void OnThemeChanged(bool isDark)
    {
        if (Application.Current is App app)
        {
            app.ApplyTheme(isDark);
        }
        WindowBackdropHelper.Apply(this, isDark);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowRealClose && _viewModel.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();

            if (!_viewModel.HasSeenTrayHint)
            {
                _trayIcon?.ShowNotification(
                    "Zyro is running in the tray",
                    "Audio keeps playing in the background. Right-click the Zyro tray icon to open or exit.");
                _viewModel.MarkTrayHintSeen();
            }
        }
    }

    private void RestoreFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Activate();
            Focus();
        });
    }

    private async Task ExitApplicationAsync()
    {
        await Dispatcher.InvokeAsync(async () =>
        {
            _allowRealClose = true;
            _trayIcon?.Dispose();
            _trayIcon = null;

            await _viewModel.DisposeAsync();
            Close();
            Application.Current.Shutdown();
        });
    }
}