using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MediaLog.Services;
using MediaLog.ViewModels;
using MediaLog.Views;

namespace MediaLog;

public partial class App : Application
{
    private MainViewModel? _viewModel;

    /// <summary>
    /// Storage backend; platforms without a persistent file system (the browser) set this
    /// before the app starts. Defaults to a JSON file in the app data folder.
    /// </summary>
    public static ILibraryStorage? Storage { get; set; }

    /// <summary>Name other devices see for Wi-Fi sync (the Android app sets the phone model).</summary>
    public static string DeviceName { get; set; } = System.Environment.MachineName;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
#if DEBUG
        this.AttachDeveloperTools();
#endif
    }

    // One view model per process, so Android activity re-creation keeps the state.
    private MainViewModel ViewModel => _viewModel ??= new MainViewModel(new LibraryStore(Storage),
        // Sync keeps its state in files next to the library (not in the browser).
        Storage is null ? SyncStateStore.Default() : null);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow { DataContext = ViewModel };
            // Sync when the window gets focus back (changes from the phone) and when leaving it.
            window.Activated += (_, _) => ViewModel.OnAppActivityChanged();
            window.Deactivated += (_, _) => ViewModel.OnAppActivityChanged();
            desktop.MainWindow = window;
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime activity)
        {
            activity.MainViewFactory = () => new MainView { DataContext = ViewModel };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            singleView.MainView = new MainView { DataContext = ViewModel };
        }

        // Mobile: sync when the app comes back to the foreground or goes to the background.
        if (this.TryGetFeature<IActivatableLifetime>() is { } activatable)
        {
            activatable.Activated += (_, _) => ViewModel.OnAppActivityChanged();
            activatable.Deactivated += (_, _) => ViewModel.OnAppActivityChanged();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
