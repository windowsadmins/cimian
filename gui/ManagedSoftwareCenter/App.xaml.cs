// Cimian Software Center - WinUI 3 Application Entry Point
// Self-service software installation for end users

using Microsoft.UI.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Cimian.Core.Services;
using Cimian.GUI.ManagedSoftwareCenter.Services;
using Cimian.GUI.ManagedSoftwareCenter.ViewModels;

namespace Cimian.GUI.ManagedSoftwareCenter;

/// <summary>
/// Main application class for Cimian Software Center
/// </summary>
public partial class App : Application
{
    private readonly ServiceProvider _services;
    private static Window? s_mainWindow;

    /// <summary>
    /// Gets the current application instance
    /// </summary>
    public static new App Current => (App)Application.Current;

    /// <summary>
    /// Gets the service provider for dependency injection
    /// </summary>
    public IServiceProvider Services => _services;

    /// <summary>
    /// Gets the main application window
    /// </summary>
    public static Window MainWindow => s_mainWindow!;

    public App()
    {
        this.InitializeComponent();

        // The App is constructed on the UI thread (Application.Start callback);
        // capture its DispatcherQueue so background services can marshal events.
        UiDispatcher.Initialize(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());

        this.UnhandledException += App_UnhandledException;

        // Configure dependency injection
        var services = new ServiceCollection();
        
        // Services
        // The signed-in user's choices go to their own drop file; managedsoftwareupdate
        // (SYSTEM) takes it into the protected SelfServeManifest.yaml.
        services.AddSingleton<ISelfServiceManifestService>(sp =>
            SelfServiceManifestService.ForSignedInUser(sp.GetService<Microsoft.Extensions.Logging.ILogger<SelfServiceManifestService>>()));
        services.AddSingleton<IInstallInfoService, InstallInfoService>();
        services.AddSingleton<IProgressPipeClient, ProgressServer>();  // TCP server for Go reporter
        services.AddSingleton<INotificationService, NotificationService>();
        services.AddSingleton<ITriggerService, TriggerService>();
        services.AddSingleton<ICatalogCacheService, CatalogCacheService>();
        services.AddSingleton<IIconService, IconService>();
        services.AddSingleton<IAlertService, AlertService>();
        services.AddSingleton<IUpdateTrackingService, UpdateTrackingService>();
        services.AddSingleton<IPreferencesService, PreferencesService>();
        services.AddSingleton<IBrandingService, BrandingService>();

        // ViewModels
        // ShellViewModel is app-wide shell state (progress overlay, badges,
        // navigation requests). It MUST be a singleton: pages resolve it on
        // construction, and a transient instance would be created after the
        // operation-started event already fired — the new page would see
        // IsInstalling=false and show stale content while a run is in flight.
        services.AddSingleton<ShellViewModel>();
        services.AddTransient<SoftwareViewModel>();
        services.AddTransient<CategoriesViewModel>();
        services.AddTransient<MyItemsViewModel>();
        // UpdatesViewModel holds live per-item stage state streamed from the
        // progress pipe — singleton so navigation doesn't drop mid-run state
        // (and so it doesn't leak a pipe subscription per page visit).
        services.AddSingleton<UpdatesViewModel>();
        services.AddTransient<HistoryViewModel>();
        services.AddTransient<ItemDetailViewModel>();
        services.AddTransient<ProgressViewModel>();
        
        _services = services.BuildServiceProvider();
    }

    /// <summary>
    /// Gets a service from the DI container
    /// </summary>
    public static T GetService<T>() where T : class
    {
        return Current.Services.GetRequiredService<T>();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
            var startedByLink = arguments.Any(AppLink.IsLink);

            // Registered before asking how the app was started, which Windows requires
            // for a click on a notification to be reported.
            var notificationService = Services.GetRequiredService<INotificationService>();
            notificationService.Initialize();

            AppLink? link = null;
            if (startedByLink)
            {
                link = AppLink.FromArguments(arguments);
                LogStartup(link is null ? "Ignored an unsupported link" : $"Opened by a link to {link.Page}");
            }
            else if (AppInstance.GetCurrent().GetActivatedEventArgs() is
                { Kind: ExtendedActivationKind.AppNotification, Data: AppNotificationActivatedEventArgs clicked })
            {
                // A notification left in the notification centre can start the app.
                if (PowerAction.For(clicked.Arguments) is { } action &&
                    notificationService.PerformPowerAction(action, clicked.Arguments))
                {
                    Environment.Exit(0);
                }

                link = PowerAction.For(clicked.Arguments) is not null
                    ? new AppLink(AppLinkPage.Updates)
                    : AppLink.Parse(NotificationRoute.For(clicked.Arguments)?.OriginalString);
            }

            // Brand colours have to be in the resource system before the first control loads.
            var branding = Services.GetRequiredService<IBrandingService>().Current;
            BrandingTheme.ApplyAccent(Resources, branding.Accent);
            foreach (var warning in branding.Warnings)
                LogStartup($"Branding: {warning}");

            LogStartup("OnLaunched starting - creating MainWindow...");
            var window = new MainWindow();
            s_mainWindow = window;
            if (link is not null)
                window.OpenLink(link);
            LogStartup("MainWindow created - activating...");
            window.Activate();
            LogStartup("MainWindow activated - initializing services...");

            // Links handed over by a second start while this one was still opening.
            SingleInstance.Attach(window.DispatcherQueue, ShowWindow);

            var progressClient = Services.GetRequiredService<IProgressPipeClient>();
            await progressClient.ConnectAsync();

            LogStartup("OnLaunched complete.");
        }
        catch (Exception ex)
        {
            LogStartup($"CRASH in OnLaunched: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}\n");
        }
    }

    /// <summary>
    /// Brings the window forward on the page a clicked notification is about.
    /// </summary>
    public static void OpenFromNotification(Uri page)
    {
        s_mainWindow?.DispatcherQueue.TryEnqueue(() => ShowWindow(AppLink.Parse(page.OriginalString)));
    }

    /// <summary>
    /// Restores and focuses the window, then opens the link's page if there is one.
    /// Must run on the window's thread.
    /// </summary>
    private static void ShowWindow(AppLink? link)
    {
        if (s_mainWindow is not MainWindow window) return;

        if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
            { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        window.Activate();
        SingleInstance.BringToFront(WinRT.Interop.WindowNative.GetWindowHandle(window));

        if (link is not null)
            window.OpenLink(link);
    }

    /// <summary>
    /// Opens a cimian:// link clicked inside the app. <see cref="AppLink"/> lists the forms.
    /// </summary>
    public static void HandleProtocolActivation(Uri uri)
    {
        if (s_mainWindow is MainWindow window && AppLink.Parse(uri.OriginalString) is { } link)
            window.OpenLink(link);
    }

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogStartup($"UNHANDLED: {e.Exception.GetType().Name}: {e.Exception.Message}\n{e.Exception.StackTrace}\n");
        e.Handled = true;
    }

    private static void LogStartup(string message)
    {
        try
        {
            var logPath = Program.LogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
        }
        catch { }
    }
}
