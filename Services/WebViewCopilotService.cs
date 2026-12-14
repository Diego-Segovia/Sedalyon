using Microsoft.Web.WebView2.Core;
using Sedalyon.Models;
using System.Diagnostics;
using System.Text.Json;

namespace Sedalyon.Services.Copilot;

public sealed partial class WebViewCopilotService : ICopilotService
{
    private const string CopilotUrl = "https://m365.cloud.microsoft/chat";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private CoreWebView2? _coreWebView;
    private CoreWebView2DevToolsProtocolEventReceiver? _wsReceiver;
    private int _probeVersion;

    public CopilotState State { get; private set; } = CopilotState.Starting;
    public string? StateDetail { get; private set; }
    public event Action<CopilotState, string?>? StateChanged;

    private void SetState(CopilotState state, string? detail = null)
    {
        if (State == state && StateDetail == detail)
            return;
        State = state;
        StateDetail = detail;
        StateChanged?.Invoke(state, detail);
    }

    public async Task InitializeAsync(CoreWebView2 coreWebView)
    {
        _coreWebView = coreWebView;
        await _coreWebView.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
        _wsReceiver = _coreWebView.GetDevToolsProtocolEventReceiver("Network.webSocketFrameReceived");

        await InitializeModelWatchAsync(_coreWebView);

        // Top-level navigations only: switching chats inside Copilot uses the history API and fires neither.
        _coreWebView.NavigationStarting += (_, e) =>
        {
            if (State != CopilotState.Busy)
                SetState(IsSignInPage(e.Uri) ? CopilotState.SigningIn : CopilotState.Loading);
        };
        _coreWebView.NavigationCompleted += (sender, e) =>
        {
            if (State == CopilotState.Busy)
                return;
            if (IsSignInPage(_coreWebView.Source))
                SetState(CopilotState.SigningIn);
            else if (!e.IsSuccess)
                SetState(CopilotState.Unavailable, $"The Copilot page did not load ({e.WebErrorStatus}).");
            else
                _ = ProbeReadyAsync();
        };

        SetState(CopilotState.Loading);
        _coreWebView.Navigate(CopilotUrl);
    }

    /// <summary>
    /// Polls for the chat box: Copilot is Ready only once it is on the page. A newer probe or a running
    /// prompt cancels an older probe.
    /// </summary>
    private async Task ProbeReadyAsync()
    {
        if (_coreWebView is null)
            return;

        int version = ++_probeVersion;
        const string editorPresent =
            """!!document.querySelector('#m365-chat-editor-target-element, [contenteditable="true"][role="textbox"]')""";

        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(45))
        {
            if (version != _probeVersion || State == CopilotState.Busy)
                return;
            if (IsSignInPage(_coreWebView.Source))
            {
                SetState(CopilotState.SigningIn);
                return;
            }

            try
            {
                if (await _coreWebView.ExecuteScriptAsync(editorPresent) == "true")
                {
                    if (version == _probeVersion && State != CopilotState.Busy)
                        SetState(CopilotState.Ready);
                    // The page's watcher reports the model too; this covers it not having run yet.
                    await RefreshModelAsync();
                    return;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                // The page is mid-navigation; try again.
            }

            if (State != CopilotState.Loading)
                SetState(CopilotState.Loading);
            await Task.Delay(500);
        }

        if (version == _probeVersion && State != CopilotState.Busy)
            SetState(CopilotState.Unavailable, "The Copilot chat box did not appear. Run /copilot to check the page; you may need to sign in.");
    }

    private static bool IsSignInPage(string? url) =>
        url is not null &&
        (url.Contains("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase) ||
         url.Contains("login.live.com", StringComparison.OrdinalIgnoreCase));

    public async Task<string> SendPromptAsync(
        string prompt,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        if (_coreWebView is null || _wsReceiver is null)
            throw new InvalidOperationException("Copilot WebView2 has not been initialized.");

        await _lock.WaitAsync(cancellationToken);
        bool succeeded = false;
        try
        {
            SetState(CopilotState.Busy);

            if (!IsOnCopilotDomain(_coreWebView.Source))
            {
                onStatus?.Invoke("Opening M365 Copilot");
                _coreWebView.Navigate(CopilotUrl);
            }

            onStatus?.Invoke("Waiting for the Copilot chat box");
            await WaitForEditorAndFocusAsync(_coreWebView, cancellationToken);

            TaskCompletionSource<string> replyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            string latestMarkdown = string.Empty;

            void OnFrameReceived(CoreWebView2 sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
            {
                using JsonDocument doc = JsonDocument.Parse(args.ParameterObjectAsJson);
                JsonElement root = doc.RootElement;

                if (!root.TryGetProperty("response", out JsonElement response))
                    return;

                if (response.TryGetProperty("opcode", out JsonElement opcode) && opcode.GetInt32() != 1)
                    return;

                if (!response.TryGetProperty("payloadData", out JsonElement dataProp))
                    return;

                string? rawPayload = dataProp.GetString();

                if (string.IsNullOrEmpty(rawPayload) || !rawPayload.Contains(GlobalConstants.SingalRRecordSeparator))
                    return;

                foreach (CopilotSignalRParser.FrameResult frame in CopilotSignalRParser.ParsePayload(rawPayload))
                {
                    if (!string.IsNullOrWhiteSpace(frame.Markdown))
                    {
                        latestMarkdown = frame.Markdown;
                    }

                    if (frame.IsComplete && !string.IsNullOrWhiteSpace(latestMarkdown))
                    {
                        replyTcs.TrySetResult(latestMarkdown);
                    }
                }
            }

            _wsReceiver.DevToolsProtocolEventReceived += OnFrameReceived;

            try
            {
                onStatus?.Invoke($"Typing the prompt into Copilot ({prompt.Length:N0} chars)");
                await InjectAndSendPromptAsync(_coreWebView, prompt, cancellationToken);

                onStatus?.Invoke("Copilot is writing a reply");

                using CancellationTokenSource timeoutCts =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));

                using (timeoutCts.Token.Register(() => replyTcs.TrySetCanceled(timeoutCts.Token)))
                {
                    string markdown = await replyTcs.Task;
                    succeeded = true;
                    return markdown;
                }
            }
            finally
            {
                _wsReceiver.DevToolsProtocolEventReceived -= OnFrameReceived;
            }
        }
        finally
        {
            _lock.Release();
            if (succeeded)
            {
                SetState(CopilotState.Ready);
            }
            else
            {
                // The page may still be fine (e.g. a timeout); the probe turns it back to Ready if the chat box is there.
                SetState(CopilotState.Loading);
                _ = ProbeReadyAsync();
            }
        }
    }

    private static async Task InjectAndSendPromptAsync(
    CoreWebView2 webView,
    string prompt,
    CancellationToken ct)
    {
        // 1. Wait for the editor to mount and grab its viewport coordinates
        const string locateEditorScript = """
        (() => {
            const editor = document.querySelector('#m365-chat-editor-target-element')
                || document.querySelector('[contenteditable="true"][role="textbox"]');
            if (!editor) {
                return { found: false, url: location.href, title: document.title };
            }

            editor.scrollIntoView({ block: 'center' });
            const rect = editor.getBoundingClientRect();
            return {
                found: rect.width > 0 && rect.height > 0,
                x: rect.left + rect.width / 2,
                y: rect.top + rect.height / 2,
                url: location.href,
                title: document.title
            };
        })()
        """;

        double clickX = 0;
        double clickY = 0;
        bool found = false;
        string lastUrl = string.Empty;
        string lastTitle = string.Empty;

        Stopwatch waitSw = Stopwatch.StartNew();
        while (waitSw.Elapsed < TimeSpan.FromSeconds(15))
        {
            ct.ThrowIfCancellationRequested();

            string rawJson = await webView.ExecuteScriptAsync(locateEditorScript);
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement root = doc.RootElement;

            found = root.TryGetProperty("found", out JsonElement f) && f.GetBoolean();
            lastUrl = root.TryGetProperty("url", out JsonElement u) ? u.GetString() ?? "" : "";
            lastTitle = root.TryGetProperty("title", out JsonElement t) ? t.GetString() ?? "" : "";

            if (found)
            {
                clickX = root.GetProperty("x").GetDouble();
                clickY = root.GetProperty("y").GetDouble();
                break;
            }

            await Task.Delay(250, ct);
        }

        if (!found)
        {
            throw new InvalidOperationException(
                $"Copilot editor not found after 15s (url: {lastUrl}, title: {lastTitle}). Run /copilot to inspect.");
        }

        // 2. Emulate page focus so CDP mouse/keyboard events are accepted while the window is unfocused or hidden
        await webView.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", """{"enabled":true}""");
        try
        {
            // 3. Trusted CDP click inside the editor so Lexical creates a real caret/selection
            string mouseDown = JsonSerializer.Serialize(new
            {
                type = "mousePressed",
                x = clickX,
                y = clickY,
                button = "left",
                clickCount = 1
            });
            string mouseUp = JsonSerializer.Serialize(new
            {
                type = "mouseReleased",
                x = clickX,
                y = clickY,
                button = "left",
                clickCount = 1
            });

            await ClearFocusedEditorAsync(webView, ct);

            await webView.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", mouseDown);
            await webView.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", mouseUp);
            await Task.Delay(100, ct);

            // 4. Trusted CDP text insertion (updates Lexical's EditorState directly)
            string insertParams = JsonSerializer.Serialize(new { text = prompt });
            await webView.CallDevToolsProtocolMethodAsync("Input.insertText", insertParams);

            // Wait past Lexical's reconciliation tick, then verify the text actually stuck
            await Task.Delay(150, ct);

            string verifyScript = $$"""
            (() => {
                const editor = document.querySelector('#m365-chat-editor-target-element')
                    || document.querySelector('[contenteditable="true"][role="textbox"]');
                return editor ? (editor.textContent || '') : '';
            })()
            """;

            string editorText = JsonSerializer.Deserialize<string>(await webView.ExecuteScriptAsync(verifyScript)) ?? string.Empty;

            if (!editorText.Contains(prompt, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"CDP Input.insertText did not stick in the editor. Current text: '{editorText}'");
            }

            // 5. Locate the enabled Send button and click it via trusted CDP mouse event
            const string locateSendScript = """
            (() => {
                const candidates = [
                    "button[aria-label='Send']",
                    "button[aria-label='Submit']",
                    "button[data-testid='send-button']",
                    "button[type='submit']"
                ];

                for (const selector of candidates) {
                    const btn = document.querySelector(selector);
                    if (!btn) continue;

                    const isDisabled = btn.disabled || btn.getAttribute('aria-disabled') === 'true';
                    const rect = btn.getBoundingClientRect();
                    if (!isDisabled && rect.width > 0 && rect.height > 0) {
                        return {
                            found: true,
                            x: rect.left + rect.width / 2,
                            y: rect.top + rect.height / 2
                        };
                    }
                }

                return { found: false };
            })()
            """;

            bool clickedSend = false;
            Stopwatch sendSw = Stopwatch.StartNew();
            while (sendSw.Elapsed < TimeSpan.FromSeconds(3))
            {
                ct.ThrowIfCancellationRequested();

                string sendJson = await webView.ExecuteScriptAsync(locateSendScript);
                using JsonDocument sendDoc = JsonDocument.Parse(sendJson);

                if (sendDoc.RootElement.TryGetProperty("found", out JsonElement sendFound) && sendFound.GetBoolean())
                {
                    double btnX = sendDoc.RootElement.GetProperty("x").GetDouble();
                    double btnY = sendDoc.RootElement.GetProperty("y").GetDouble();

                    await DispatchClickAsync(webView, btnX, btnY);
                    clickedSend = true;
                    break;
                }

                await Task.Delay(100, ct);
            }

            // Fallback: full CDP Enter sequence (keyDown with \r + keyUp) if the button selector didn't match
            if (!clickedSend)
            {
                const string enterDown = """{"type":"keyDown","key":"Enter","code":"Enter","text":"\r","unmodifiedText":"\r","windowsVirtualKeyCode":13,"nativeVirtualKeyCode":13}""";
                const string enterUp = """{"type":"keyUp","key":"Enter","code":"Enter","windowsVirtualKeyCode":13,"nativeVirtualKeyCode":13}""";
                await webView.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", enterDown);
                await webView.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", enterUp);
            }
        }
        finally
        {
            await webView.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", """{"enabled":false}""");
        }
    }

    private static async Task ClearFocusedEditorAsync(CoreWebView2 webView, CancellationToken ct)
    {
        // modifiers: 2 = Ctrl. Passing commands: ["selectAll"] ensures Blink executes
        // SelectAll reliably even when the WebView2 window is unfocused or hidden.
        const string selectAllDown = """
        {"type":"keyDown","modifiers":2,"key":"a","code":"KeyA","windowsVirtualKeyCode":65,"nativeVirtualKeyCode":65,"commands":["selectAll"]}
        """;
        const string selectAllUp = """
        {"type":"keyUp","modifiers":2,"key":"a","code":"KeyA","windowsVirtualKeyCode":65,"nativeVirtualKeyCode":65}
        """;

        const string backspaceDown = """
        {"type":"keyDown","key":"Backspace","code":"Backspace","windowsVirtualKeyCode":8,"nativeVirtualKeyCode":8}
        """;
        const string backspaceUp = """
        {"type":"keyUp","key":"Backspace","code":"Backspace","windowsVirtualKeyCode":8,"nativeVirtualKeyCode":8}
        """;

        await webView.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", selectAllDown);
        await webView.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", selectAllUp);
        await webView.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", backspaceDown);
        await webView.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", backspaceUp);

        // Give Lexical one tick to reconcile the empty EditorState before Input.insertText
        await Task.Delay(50, ct);
    }

    private static async Task DispatchClickAsync(CoreWebView2 webView, double x, double y)
    {
        await webView.CallDevToolsProtocolMethodAsync(
            "Input.dispatchMouseEvent",
            JsonSerializer.Serialize(new { type = "mouseMoved", x, y }));

        await webView.CallDevToolsProtocolMethodAsync(
            "Input.dispatchMouseEvent",
            JsonSerializer.Serialize(new { type = "mousePressed", x, y, button = "left", clickCount = 1 }));

        await webView.CallDevToolsProtocolMethodAsync(
            "Input.dispatchMouseEvent",
            JsonSerializer.Serialize(new { type = "mouseReleased", x, y, button = "left", clickCount = 1 }));
    }

    private static async Task WaitForEditorAndFocusAsync(CoreWebView2 webView, CancellationToken ct)
    {
        const string focusScript = """
            (() => {
                const el = document.querySelector('#m365-chat-editor-target-element');
                if (!el) return false;
                el.focus();
                el.click();
                return true;
            })()
            """;

        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(30))
        {
            ct.ThrowIfCancellationRequested();

            string result = await webView.ExecuteScriptAsync(focusScript);
            if (result == "true")
                return;

            await Task.Delay(200, ct);
        }

        throw new TimeoutException("Copilot chat editor did not appear. You may need to sign in.");
    }

    public ValueTask DisposeAsync()
    {
        _lock.Dispose();
        return ValueTask.CompletedTask;
    }

    private static bool IsOnCopilotDomain(string? source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out Uri? uri))
            return false;

        return uri.Host.Equals("m365.cloud.microsoft", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("copilot.cloud.microsoft", StringComparison.OrdinalIgnoreCase);
    }
}