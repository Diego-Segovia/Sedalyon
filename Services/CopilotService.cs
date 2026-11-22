using Microsoft.Playwright;
using System.Diagnostics;
using System.Text.Json;

namespace Sedalyon.Services.Copilot;

public sealed class CopilotService : ICopilotService
{
    // Use 127.0.0.1 explicitly so HttpClient doesn't fail on IPv6 ::1 resolution
    private const string CdpUrl = "http://127.0.0.1:9222";
    private const string CopilotUrl = "https://m365.cloud.microsoft/chat";
    private const string ProfileDir = @"C:\CopilotCDPProfile";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    private readonly SemaphoreSlim _lock = new(1, 1);

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IPage? _page;

    public async Task<string> SendPromptAsync(
        string prompt,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            IPage page = await EnsureConnectedPageAsync(onStatus, cancellationToken);

            // Attach a lightweight CDP session to the existing page for this turn
            ICDPSession cdp = await page.Context.NewCDPSessionAsync(page);
            await cdp.SendAsync("Network.enable");

            TaskCompletionSource<string> replyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            string latestMarkdown = string.Empty;

            void OnWebSocketFrame(object? sender, JsonElement? payload)
            {
                if (payload is not JsonElement root)
                    return;

                if (!root.TryGetProperty("response", out JsonElement response))
                    return;

                if (response.TryGetProperty("opcode", out JsonElement opcode) && opcode.GetInt32() != 1)
                    return;

                if (!response.TryGetProperty("payloadData", out JsonElement dataProp))
                    return;

                string? rawPayload = dataProp.GetString();
                if (string.IsNullOrEmpty(rawPayload) || !rawPayload.Contains('\u001e'))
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

            ICDPSessionEvent wsEvent = cdp.Event("Network.webSocketFrameReceived");
            wsEvent.OnEvent += OnWebSocketFrame;

            try
            {
                onStatus?.Invoke("Sending prompt...");
                ILocator chatInput = page.Locator("#m365-chat-editor-target-element");
                await chatInput.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });

                await chatInput.ClickAsync();
                await chatInput.PressSequentiallyAsync(prompt, new LocatorPressSequentiallyOptions { Delay = 25 });
                await Task.Delay(250, cancellationToken);
                await page.Keyboard.PressAsync("Enter");

                onStatus?.Invoke("Waiting for Copilot stream...");

                using CancellationTokenSource timeoutCts =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));

                using (timeoutCts.Token.Register(() => replyTcs.TrySetCanceled(timeoutCts.Token)))
                {
                    string markdown = await replyTcs.Task;
                    onStatus?.Invoke("Copilot ready");
                    return markdown;
                }
            }
            catch (PlaywrightException)
            {
                // If Edge or the tab died mid-prompt, clear cached state so the next prompt recovers
                await ResetConnectionAsync();
                throw;
            }
            finally
            {
                wsEvent.OnEvent -= OnWebSocketFrame;
                try { await cdp.DetachAsync(); } catch { /* ignore if page closed */ }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IPage> EnsureConnectedPageAsync(Action<string>? onStatus, CancellationToken ct)
    {
        // Fast path: reuse the active browser and Copilot tab immediately
        if (_browser is { IsConnected: true } && _page is { IsClosed: false })
        {
            return _page;
        }

        await ResetConnectionAsync();
        await EnsureEdgeRunningAsync(onStatus, ct);

        onStatus?.Invoke("Connecting to Edge CDP...");
        _playwright ??= await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.ConnectOverCDPAsync(CdpUrl);

        IBrowserContext context = _browser.Contexts[0];

        // Prefer an already-open Copilot tab before falling back to Pages[0] or a new tab
        _page = context.Pages.FirstOrDefault(p =>
                p.Url.StartsWith(CopilotUrl, StringComparison.OrdinalIgnoreCase))
            ?? (context.Pages.Count > 0 ? context.Pages[0] : await context.NewPageAsync());

        if (!_page.Url.StartsWith(CopilotUrl, StringComparison.OrdinalIgnoreCase))
        {
            onStatus?.Invoke("Navigating to M365 Copilot...");
            await _page.GotoAsync(CopilotUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.NetworkIdle
            });
        }

        return _page;
    }

    private static async Task<bool> IsCdpRunningAsync(CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage response = await Http.GetAsync($"{CdpUrl}/json/version", ct);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static async Task EnsureEdgeRunningAsync(Action<string>? onStatus, CancellationToken ct)
    {
        onStatus?.Invoke("Checking Edge CDP status...");
        if (await IsCdpRunningAsync(ct))
            return;

        onStatus?.Invoke("Booting Edge with remote debugging...");
        ProcessStartInfo psi = new()
        {
            FileName = "msedge.exe",
            Arguments = $"--remote-debugging-port=9222 --user-data-dir=\"{ProfileDir}\"",
            UseShellExecute = true
        };

        Process.Start(psi);

        // Poll until the CDP port actually opens instead of a fixed sleep
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (await IsCdpRunningAsync(ct))
                return;

            await Task.Delay(250, ct);
        }

        throw new TimeoutException("Edge launched, but CDP port 9222 did not respond in time.");
    }

    private async Task ResetConnectionAsync()
    {
        _page = null;

        if (_browser is not null)
        {
            // On a CDP connection, CloseAsync disconnects Playwright without closing Edge
            try { await _browser.CloseAsync(); } catch { }
            _browser = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetConnectionAsync();
        _playwright?.Dispose();
        _playwright = null;
        _lock.Dispose();
    }
}