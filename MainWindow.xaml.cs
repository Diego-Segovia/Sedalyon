using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Microsoft.Windows.Storage.Pickers;
using Sedalyon.Bridge;
using Sedalyon.Core.Workspace;
using Sedalyon.Services.Copilot;
using Windows.UI;

namespace Sedalyon;

public sealed partial class MainWindow : Window
{
    private readonly WebViewCopilotService _copilotService;
    private readonly CopilotHostWindow _copilotWindow;
    private readonly WebMessageRouter _router;
    private readonly SolutionWorkspaceService _workspace;

    public MainWindow()
    {
        InitializeComponent();
        Title = "Sedalyon";

        _copilotService = new WebViewCopilotService();
        _copilotWindow = new CopilotHostWindow();
        _workspace = new SolutionWorkspaceService();
        _router = new WebMessageRouter(
            _copilotService,
            _workspace,
            DispatcherQueue,
            onOpenCopilotWindow: () => _copilotWindow.ShowWindow(),
            pickSolutionPathAsync: PickSolutionPathAsync);

        Closed += async (_, _) =>
        {
            _workspace.Dispose();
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

    /// <summary>
    /// Shows a file dialog for a .sln/.slnx/.csproj, or a folder dialog. Returns null when cancelled.
    /// Windows dialogs pick files or folders, never both, hence the flag.
    /// </summary>
    private async Task<string?> PickSolutionPathAsync(bool pickFolder, string? startFolder)
    {
        if (pickFolder)
        {
            FolderPicker folderPicker = new(AppWindow.Id)
            {
                Title = "Select a folder that contains a solution",
                CommitButtonText = "Load",
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            if (startFolder is not null)
                folderPicker.SuggestedStartFolder = startFolder;

            PickFolderResult? folder = await folderPicker.PickSingleFolderAsync();
            return folder?.Path;
        }

        FileOpenPicker filePicker = new(AppWindow.Id)
        {
            Title = "Select a solution or project",
            CommitButtonText = "Load",
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
        };
        filePicker.FileTypeFilter.Add(".sln");
        filePicker.FileTypeFilter.Add(".slnx");
        filePicker.FileTypeFilter.Add(".csproj");
        if (startFolder is not null)
            filePicker.SuggestedStartFolder = startFolder;

        PickFileResult? file = await filePicker.PickSingleFileAsync();
        return file?.Path;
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