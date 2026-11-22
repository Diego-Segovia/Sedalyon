using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Sedalyon.Bridge;
using Sedalyon.Services.Copilot;
using Windows.UI;

namespace Sedalyon;

public sealed partial class MainWindow : Window
{
    private readonly WebViewCopilotService _copilotService;
    private readonly CopilotHostWindow _copilotWindow;
    private readonly WebMessageRouter _router;

    public MainWindow()
    {
        InitializeComponent();
        Title = "Sedalyon";

        _copilotService = new WebViewCopilotService();
        _copilotWindow = new CopilotHostWindow();
        _router = new WebMessageRouter(
            _copilotService,
            DispatcherQueue,
            onOpenCopilotWindow: () => _copilotWindow.ShowWindow());

        Closed += async (_, _) =>
        {
            _copilotWindow.ForceClose();
            await _copilotService.DisposeAsync();
        };

        StyleNativeTitleBar();
        InitializeWebViewsAsync();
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

    private async void InitializeWebViewsAsync()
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

        await _copilotWindow.InitializeAsync(_copilotService);
    }
}