// MainWindow.xaml.cs - Main application window with NavigationView shell
// Implements Munki MSC-style navigation: Software, Categories, My Items, Updates

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Windowing;
using Windows.System;
using Cimian.Core.Services;
using Cimian.GUI.ManagedSoftwareCenter.Services;
using Cimian.GUI.ManagedSoftwareCenter.ViewModels;
using Cimian.GUI.ManagedSoftwareCenter.Views;

namespace Cimian.GUI.ManagedSoftwareCenter;

// Typed marker so SoftwarePage can distinguish a category deep-link from the
// generic ShellViewModel.NavigationParameter (which carries item names).
public sealed record CategoryNavigationRequest(string CategoryName);

/// <summary>
/// Main application window with NavigationView shell
/// </summary>
public partial class MainWindow : Window
{
    // Match Munki MSC MainMenu.xib minSize (1000x500). PreferredMinimum* is
    // physical pixels, so these DIPs are scaled by RasterizationScale.
    private const int MinWindowWidthDip = 1000;
    private const int MinWindowHeightDip = 500;

    public ShellViewModel ViewModel { get; }

    // Populated from preferences.yaml help_url / Policies\Cimian HelpURL when valid http(s).
    private Uri? _helpUri;

    private bool _pageReady;
    private bool _selectingNavItem;
    private AppLink? _pendingLink;

    public MainWindow()
    {
        InitializeComponent();

        // Extend content into title bar for integrated dark mode look
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // Title and icon come from branding before the window is shown, so the taskbar
        // never flashes the default name or icon.
        ApplyWindowIdentity(App.GetService<IBrandingService>().Current);

        // Set window size (capped to the work area) and center on screen
        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hWnd);
        var workArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(
            Math.Min(2100, workArea.Width),
            Math.Min(1170, workArea.Height)));
        CenterOnScreen();
        ApplyMinimumWindowSize();

        // Re-apply mins when DPI changes (e.g. moving between monitors).
        if (Content is FrameworkElement root)
        {
            root.Loaded += (_, _) =>
            {
                ApplyMinimumWindowSize();
                if (root.XamlRoot != null)
                    root.XamlRoot.Changed += (_, _) => ApplyMinimumWindowSize();
            };
        }

        // Get ViewModel from DI
        ViewModel = App.GetService<ShellViewModel>();
        RootGrid.DataContext = ViewModel;

        // Subscribe to ViewModel property changes
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
    }

    /// <summary>
    /// Prevents the window from being resized below a usable catalog layout.
    /// </summary>
    private void ApplyMinimumWindowSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
            return;

        double scale = Content is FrameworkElement { XamlRoot: { } xamlRoot }
            ? xamlRoot.RasterizationScale
            : 1.0;

        presenter.PreferredMinimumWidth = (int)Math.Round(MinWindowWidthDip * scale);
        presenter.PreferredMinimumHeight = (int)Math.Round(MinWindowHeightDip * scale);
    }

    // Centers on the work area using the actual window size, clamped so the
    // window never opens outside the visible area on smaller displays.
    private void CenterOnScreen()
    {
        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hWnd);
        var work = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        var size = AppWindow.Size;
        var x = work.X + Math.Max(0, (work.Width - size.Width) / 2);
        var y = work.Y + Math.Max(0, (work.Height - size.Height) / 2);
        AppWindow.Move(new Windows.Graphics.PointInt32(x, y));
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Update UI based on property changes
        DispatcherQueue.TryEnqueue(() =>
        {
            switch (e.PropertyName)
            {
                case nameof(ViewModel.LastCheckedText):
                    LastCheckedText.Text = ViewModel.LastCheckedText;
                    break;
                case nameof(ViewModel.CanRefresh):
                    break;
                case nameof(ViewModel.UpdatesCount):
                    UpdatesBadge.Value = ViewModel.UpdatesCount;
                    UpdatesBadge.Visibility = ViewModel.UpdatesCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case nameof(ViewModel.NavigateToPage):
                    NavigateToPage(ViewModel.NavigateToPage);
                    break;
                case nameof(ViewModel.IsObnoxiousMode):
                    ApplyObnoxiousMode(ViewModel.IsObnoxiousMode);
                    break;
                case nameof(ViewModel.IsUpdatesOnlyMode):
                    ApplyUpdatesOnlyMode(ViewModel.IsUpdatesOnlyMode);
                    break;
            }
        });
    }

    private async void NavView_Loaded(object sender, RoutedEventArgs e)
    {
        // Ensure preferences.yaml has been read before applying sidebar / HelpURL.
        // PreferencesService starts a fire-and-forget reload in its ctor; await here
        // so HelpUrl and SidebarItems are not still null on first paint.
        var prefs = App.GetService<IPreferencesService>();
        await prefs.ReloadAsync();

        ApplySidebarConfiguration();
        ApplyHelpConfiguration();

        // Apply custom branding
        _ = ApplyBrandingAsync();

        // Navigate to first page by default
        _pageReady = true;
        if (NavView.MenuItems.Count > 0)
        {
            NavView.SelectedItem = NavView.MenuItems[0];
            if (NavView.MenuItems[0] is NavigationViewItem firstItem)
                NavigateToPage(firstItem.Tag?.ToString());
        }

        // A link the app was opened with goes on top of the first page.
        if (_pendingLink is { } link)
        {
            _pendingLink = null;
            OpenLink(link);
        }

        // Load initial data
        _ = ViewModel.InitializeAsync();
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        // Selection that only follows a page already being shown navigates nowhere.
        if (_selectingNavItem) return;

        if (args.SelectedItem is NavigationViewItem selectedItem)
        {
            var tag = selectedItem.Tag?.ToString();
            // Help opens an external URL via ItemInvoked; it is not a navigable page.
            if (!string.IsNullOrEmpty(tag) && tag != "help")
            {
                NavigateToPage(tag);
            }
        }
    }

    private async void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is not NavigationViewItem item ||
            item.Tag is not string tag ||
            !string.Equals(tag, "help", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_helpUri == null)
            return;

        try
        {
            await Launcher.LaunchUriAsync(_helpUri);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to open Help URL: {ex.Message}");
        }
    }

    private void NavView_PaneOpening(NavigationView sender, object args)
    {
        // Show footer content when pane opens
        PaneFooterContent.Visibility = Visibility.Visible;
    }

    private void NavView_PaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args)
    {
        // Hide footer content when pane closes
        PaneFooterContent.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Applies custom sidebar configuration from preferences.
    /// If sidebar_items is set, only shows the specified items in the specified order.
    /// </summary>
    private void ApplySidebarConfiguration()
    {
        var prefs = App.GetService<IPreferencesService>();
        var sidebarItems = prefs.SidebarItems;
        if (sidebarItems == null) return;

        // Build a lookup of the existing XAML-defined nav items by tag
        var existingItems = new Dictionary<string, NavigationViewItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            var tag = item.Tag?.ToString();
            if (!string.IsNullOrEmpty(tag))
                existingItems[tag] = item;
        }

        NavView.MenuItems.Clear();
        foreach (var tag in sidebarItems)
        {
            if (existingItems.TryGetValue(tag, out var navItem))
                NavView.MenuItems.Add(navItem);
        }
    }

    /// <summary>
    /// Shows the Help footer item when help_url / policy HelpURL is a valid http(s) URL
    /// (Munki HelpURL parity). Invalid or missing values leave Help hidden.
    /// </summary>
    private void ApplyHelpConfiguration()
    {
        var prefs = App.GetService<IPreferencesService>();
        if (!TryCreateHelpUri(prefs.HelpUrl, out var uri) || uri == null)
        {
            _helpUri = null;
            HelpNavItem.Visibility = Visibility.Collapsed;
            return;
        }

        _helpUri = uri;
        HelpNavItem.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Accepts only absolute http/https URLs so HelpURL cannot launch arbitrary schemes.
    /// </summary>
    internal static bool TryCreateHelpUri(string? helpUrl, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(helpUrl))
            return false;

        if (!Uri.TryCreate(helpUrl.Trim(), UriKind.Absolute, out var parsed))
            return false;

        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            return false;

        uri = parsed;
        return true;
    }

    /// <summary>
    /// Window title, title-bar text and taskbar icon. The icon is the branded
    /// app_icon (.ico) when one is set, else the app's own.
    /// </summary>
    private void ApplyWindowIdentity(Cimian.Core.Branding.MscBranding branding)
    {
        Title = branding.WindowTitle;
        AppTitleText.Text = branding.WindowTitle;

        var icon = branding.AppIconPath
                   ?? Path.Combine(AppContext.BaseDirectory, "Assets", "msc.ico");
        try
        {
            if (File.Exists(icon))
                AppWindow.SetIcon(icon);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to set window icon {icon}: {ex.Message}");
        }
    }

    /// <summary>
    /// Loads and applies custom client branding (title, logo, sidebar header image).
    /// </summary>
    private async Task ApplyBrandingAsync()
    {
        var branding = App.GetService<IBrandingService>();
        await branding.LoadAsync();

        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyWindowIdentity(branding.Current);

            AppTitleLogo.Source = branding.LogoImage;
            AppTitleLogo.Visibility = branding.LogoImage != null ? Visibility.Visible : Visibility.Collapsed;

            SidebarHeaderImage.Source = branding.SidebarHeaderImage;
            SidebarHeaderImage.Visibility = branding.SidebarHeaderImage != null
                ? Visibility.Visible
                : Visibility.Collapsed;
        });
    }





    public void NavigateToPage(string? pageTag)
    {
        if (string.IsNullOrEmpty(pageTag)) return;

        Type? pageType = pageTag switch
        {
            "software" => typeof(SoftwarePage),
            "categories" => typeof(CategoriesPage),
            "myitems" => typeof(MyItemsPage),
            "updates" => typeof(UpdatesPage),
            "history" => typeof(HistoryPage),
            "detail" => typeof(ItemDetailPage),
            _ => null
        };

        if (pageType != null)
        {
            var transition = pageTag == "detail"
                ? new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight }
                : (NavigationTransitionInfo)new EntranceNavigationTransitionInfo();
            ContentFrame.Navigate(pageType, ViewModel.NavigationParameter, transition);
            
            // Select the corresponding nav item (for non-detail pages)
            if (pageTag != "detail")
                SelectNavItem(pageTag);
        }
    }

    private void SelectNavItem(string tag)
    {
        _selectingNavItem = true;
        try
        {
            foreach (var item in NavView.MenuItems)
            {
                if (item is NavigationViewItem navItem && navItem.Tag?.ToString() == tag)
                {
                    NavView.SelectedItem = navItem;
                    break;
                }
            }
        }
        finally
        {
            _selectingNavItem = false;
        }
    }

    /// <summary>
    /// Shows the page a link names. A link can only navigate. Before the first page is up
    /// it is held, or that first navigation would replace it.
    /// </summary>
    public void OpenLink(AppLink link)
    {
        if (!_pageReady)
        {
            _pendingLink = link;
            return;
        }

        // With nothing to browse the app is pinned to Updates, and a link does not undo that.
        if (_updatesOnlyActive && link.Page is not (AppLinkPage.Updates or AppLinkPage.UpdateDetail))
            link = new AppLink(AppLinkPage.Updates);

        switch (link.Page)
        {
            case AppLinkPage.Item:
                NavigateToItemDetail(link.Name!);
                break;
            case AppLinkPage.UpdateDetail:
                NavigateToUpdateDetail(link.Name!);
                break;
            case AppLinkPage.Category:
                NavigateToCategory(link.Name!);
                break;
            default:
                // The page names are the navigation tags.
                NavigateToPage(link.Page.ToString().ToLowerInvariant());
                break;
        }
    }

    /// <summary>
    /// Navigate to item detail page
    /// </summary>
    public void NavigateToItemDetail(string itemName)
    {
        ViewModel.NavigationParameter = itemName;
        ContentFrame.Navigate(typeof(ItemDetailPage), itemName,
            new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight });
    }

    // Navigates to the updates page first so a Back gesture returns there, then drills into the
    // item detail. Mirrors Munki's `updatedetail-` deep link semantics.
    public void NavigateToUpdateDetail(string itemName)
    {
        NavigateToPage("updates");
        NavigateToItemDetail(itemName);
    }

    // Navigates to the software browser with a category pre-selected. The request is passed
    // as a typed CategoryNavigationRequest directly via ContentFrame.Navigate so it does not
    // leak into ShellViewModel.NavigationParameter (which is reused by other pages).
    public void NavigateToCategory(string category)
    {
        ContentFrame.Navigate(typeof(SoftwarePage),
            new CategoryNavigationRequest(category),
            new EntranceNavigationTransitionInfo());

        SelectNavItem("software");
    }

    /// <summary>
    /// Navigate back to previous page
    /// </summary>
    public void NavigateBack()
    {
        if (ContentFrame.CanGoBack)
        {
            ContentFrame.GoBack();
        }
    }

    private bool _updatesOnlyActive;

    // When optional_installs is empty, hide the navigation pane entirely and pin
    // the content to the Updates page (Munki v7 "updatesOnlyWindowMode").
    private void ApplyUpdatesOnlyMode(bool updatesOnly)
    {
        if (updatesOnly == _updatesOnlyActive) return;
        _updatesOnlyActive = updatesOnly;

        if (updatesOnly)
        {
            NavView.IsPaneVisible = false;
            NavigateToPage("updates");
        }
        else
        {
            NavView.IsPaneVisible = true;
        }
    }

    /// <summary>
    /// Apply or remove obnoxious mode (always-on-top, prevent close/minimize)
    /// </summary>
    private void ApplyObnoxiousMode(bool obnoxious)
    {
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        if (presenter == null) return;

        if (obnoxious)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsMinimizable = false;
            // Move to foreground
            this.Activate();
        }
        else
        {
            presenter.IsAlwaysOnTop = false;
            presenter.IsMinimizable = true;
        }
    }

    private void Refresh_Accelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ViewModel.CanRefresh)
            ViewModel.RefreshCommand.Execute(null);
    }

    private void Back_Accelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        NavigateBack();
    }

    private void ViewLog_Accelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        LogWindow.GetOrActivate();
    }
}
