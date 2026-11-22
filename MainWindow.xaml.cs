using Sedalyon.Bridge;
using Sedalyon.Services.Copilot;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.UI;

namespace Sedalyon;

public sealed partial class MainWindow : Window
{
    private readonly CopilotService _copilotService;
    private readonly WebMessageRouter _router;

    public MainWindow()
    {
        InitializeComponent();
        Title = "Sedalyon";

        _copilotService = new CopilotService();
        _router = new WebMessageRouter(_copilotService, DispatcherQueue);

        Closed += async (_, _) => await _copilotService.DisposeAsync();

        StyleNativeTitleBar();
        InitializeWebViewAsync();
    }

    private void StyleNativeTitleBar()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        titleBar.PreferredTheme = TitleBarTheme.Dark;

        Color hoverBg = Color.FromArgb(255, 42, 42, 53);
        Color mutedFg = Color.FromArgb(255, 139, 139, 158);

        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = mutedFg;
        titleBar.ButtonInactiveForegroundColor = mutedFg;
        titleBar.ButtonHoverBackgroundColor = hoverBg;
        titleBar.ButtonHoverForegroundColor = Colors.White;
        titleBar.ButtonPressedBackgroundColor = hoverBg;
    }

    private async void InitializeWebViewAsync()
    {
        await AppWebView.EnsureCoreWebView2Async();
        AppWebView.DefaultBackgroundColor = Color.FromArgb(255, 27, 27, 34);

        _router.Attach(AppWebView.CoreWebView2);

        string wwwrootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        AppWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "app.example",
            wwwrootPath,
            CoreWebView2HostResourceAccessKind.DenyCors);

        AppWebView.Source = new Uri("https://app.example/index.html");
    }
}