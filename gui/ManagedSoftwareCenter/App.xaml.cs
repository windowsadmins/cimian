// Cimian Software Center - WinUI 3 Application Entry Point
// Self-service software installation for end users

using Microsoft.UI.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Windows.AppLifecycle;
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
            // Check for protocol activation (cimian:// deep link)
            Uri? pendingUri = null;
            var activationArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activationArgs.Kind == ExtendedActivationKind.Protocol &&
                activationArgs.Data is Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs protocolArgs)
            {
                pendingUri = protocolArgs.Uri;
                LogStartup($"Protocol activation: {pendingUri}");
            }

            // Brand colours have to be in the resource system before the first control loads.
            var branding = Services.GetRequiredService<IBrandingService>().Current;
            BrandingTheme.ApplyAccent(Resources, branding.Accent);
            foreach (var warning in branding.Warnings)
                LogStartup($"Branding: {warning}");

            LogStartup("OnLaunched starting - creating MainWindow...");
            s_mainWindow = new MainWindow();
            LogStartup("MainWindow created - activating...");
            s_mainWindow.Activate();
            LogStartup("MainWindow activated - initializing services...");

            // Initialize services
            var notificationService = Services.GetRequiredService<INotificationService>();
            notificationService.Initialize();

            // A click on a notification left in the notification centre can start the app.
            if (activationArgs.Kind != ExtendedActivationKind.Protocol &&
                AppInstance.GetCurrent().GetActivatedEventArgs() is
                    { Kind: ExtendedActivationKind.AppNotification, Data: Microsoft.Windows.AppNotifications.AppNotificationActivatedEventArgs clicked })
            {
                pendingUri = NotificationRoute.For(clicked.Arguments);
            }

            var progressClient = Services.GetRequiredService<IProgressPipeClient>();
            await progressClient.ConnectAsync();

            // Handle pending deep link after window is ready
            if (pendingUri != null)
            {
                HandleProtocolActivation(pendingUri);
            }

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
        s_mainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            if (s_mainWindow.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
                { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter)
            {
                presenter.Restore();
            }

            s_mainWindow.Activate();
            HandleProtocolActivation(page);
        });
    }

    /// <summary>
    /// Handles cimian:// protocol URIs. Accepts both host-based and path-based shapes:
    ///   cimian://item/Firefox            (path form, preferred)
    ///   cimian://showitem?name=Firefox   (legacy query form)
    ///   cimian://category/Browsers
    ///   cimian://updatedetail/Firefox
    ///   cimian://updates | history | categories | myitems | software
    /// </summary>
    public static void HandleProtocolActivation(Uri uri)
    {
        if (s_mainWindow is not MainWindow mainWindow) return;

        var verb = uri.Host.ToLowerInvariant();
        var pathSegments = (uri.AbsolutePath ?? string.Empty)
            .Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var argument = pathSegments.Length > 0
            ? Uri.UnescapeDataString(pathSegments[0])
            : query["name"];

        switch (verb)
        {
            case "item":
            case "showitem":
                if (!string.IsNullOrEmpty(argument))
                    mainWindow.NavigateToItemDetail(argument);
                else
                    mainWindow.NavigateToPage("software");
                break;
            case "updatedetail":
                if (!string.IsNullOrEmpty(argument))
                    mainWindow.NavigateToUpdateDetail(argument);
                else
                    mainWindow.NavigateToPage("updates");
                break;
            case "category":
                if (!string.IsNullOrEmpty(argument))
                    mainWindow.NavigateToCategory(argument);
                else
                    mainWindow.NavigateToPage("categories");
                break;
            case "updates":
            case "history":
            case "categories":
            case "myitems":
            case "software":
                mainWindow.NavigateToPage(verb);
                break;
            default:
                mainWindow.NavigateToPage("software");
                break;
        }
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
