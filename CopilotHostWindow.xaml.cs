using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Sedalyon.Services.Copilot;
using Windows.Graphics;

namespace Sedalyon;

public sealed partial class CopilotHostWindow : Window
{
    private bool _forceClose;
    private bool _autoShownForAuth;
    private PointInt32 _lastVisiblePosition = new(120, 120);
    private CancellationTokenSource? _authRevealCts;

    public CopilotHostWindow()
    {
        InitializeComponent();
        Title = "Sedalyon — M365 Copilot";

        AppWindow.TitleBar.PreferredTheme = TitleBarTheme.Dark;
        AppWindow.Resize(new SizeInt32(1100, 800));

        // Park off-screen instead of Hide() so WebView2's input/compositor stays active
        AppWindow.Closing += (_, args) =>
        {
            if (!_forceClose)
            {
                args.Cancel = true;
                HideOffScreen();
            }
        };

        // Move before AND after Show so Windows doesn't override initial placement onto the primary monitor
        AppWindow.IsShownInSwitchers = false;
        AppWindow.Move(new PointInt32(-32000, -32000));
        AppWindow.Show(activateWindow: false);
        AppWindow.Move(new PointInt32(-32000, -32000));
    }

    public async Task InitializeAsync(WebViewCopilotService copilotService)
    {
        string copilotProfile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Sedalyon",
            "CopilotProfile");

        CoreWebView2EnvironmentOptions options = new()
        {
            AllowSingleSignOnUsingOSPrimaryAccount = true
        };

        CoreWebView2Environment env = await CoreWebView2Environment.CreateWithOptionsAsync(
            browserExecutableFolder: null,
            userDataFolder: copilotProfile,
            options: options);

        await CopilotWebView.EnsureCoreWebView2Async(env);

        // Only surface the window if it actually lingers on a login/MFA page (ignores silent SSO bounces)
        CopilotWebView.CoreWebView2.SourceChanged += (_, _) => HandleAuthNavigation(CopilotWebView.CoreWebView2.Source);

        await copilotService.InitializeAsync(CopilotWebView.CoreWebView2);
    }

    private async void HandleAuthNavigation(string url)
    {
        _authRevealCts?.Cancel();
        _authRevealCts?.Dispose();
        _authRevealCts = null;

        bool isAuthPage =
            url.Contains("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("login.live.com", StringComparison.OrdinalIgnoreCase);

        if (!isAuthPage)
        {
            // If we popped the window open for MFA, tuck it back away once sign-in finishes
            if (_autoShownForAuth)
            {
                _autoShownForAuth = false;
                HideOffScreen();
            }
            return;
        }

        CancellationTokenSource cts = new();
        _authRevealCts = cts;

        try
        {
            // Wait past normal silent SSO token refresh before interrupting the user
            await Task.Delay(TimeSpan.FromSeconds(4), cts.Token);

            _autoShownForAuth = true;
            ShowWindow();
        }
        catch (TaskCanceledException)
        {
            // Silent SSO completed and navigated away before the delay elapsed
        }
    }

    public void HideOffScreen()
    {
        if (AppWindow.Position.X > -10000)
            _lastVisiblePosition = AppWindow.Position;

        AppWindow.IsShownInSwitchers = false;
        AppWindow.Move(new PointInt32(-32000, -32000));
    }

    public void ShowWindow()
    {
        AppWindow.IsShownInSwitchers = true;
        AppWindow.Move(_lastVisiblePosition);
        AppWindow.Show(activateWindow: true);
        Activate();
    }

    public void ForceClose()
    {
        _authRevealCts?.Cancel();
        _authRevealCts?.Dispose();
        _forceClose = true;
        Close();
    }
}