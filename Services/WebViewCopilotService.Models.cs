using Microsoft.Web.WebView2.Core;
using Sedalyon.Core.Copilot;
using System.Diagnostics;
using System.Text.Json;

namespace Sedalyon.Services.Copilot;

/// <summary>
/// Copilot's model picker. On the page it is a Fluent UI menu button labelled "Auto, Model Selector"
/// whose menu holds <c>[role=menuitemradio][data-testid=gptSubMenuModelTrigger-ID]</c> items
/// (IDs seen: Magic = Auto, Chat = Quick Response, Reasoning = Think Deeper); aria-checked marks the current one.
/// </summary>
public sealed partial class WebViewCopilotService
{
    // Matches on the English label; the picker has no stable id or test id of its own.
    private const string ModelButtonSelector = """button[aria-haspopup="menu"][aria-label*="Model Selector" i]""";
    private const string ModelItemSelector = """[role="menuitemradio"][data-testid^="gptSubMenuModelTrigger-"]""";
    private const string ModelItemTestIdPrefix = "gptSubMenuModelTrigger-";

    private string? _chatPath;
    private IReadOnlyList<CopilotModel> _knownModels = [];

    public string? CurrentModel { get; private set; }
    public event Action<string?, bool>? ModelChanged;

    /// <summary>The picker's options as last read, so a /model choice can be matched without opening it.</summary>
    public IReadOnlyList<CopilotModel> KnownModels => _knownModels;

    /// <summary>
    /// Runs in every Copilot page. It posts the model label and the chat's URL whenever either changes:
    /// opening another chat does not reload the page, but it re-renders the picker and changes the URL.
    /// Checks are throttled, because a streaming reply mutates the DOM constantly.
    /// </summary>
    private const string ModelWatcherScript = """
        (() => {
            if (window.top !== window || window.__sedalyonModelWatch) return;
            window.__sedalyonModelWatch = true;
            const SELECTOR = 'button[aria-haspopup="menu"][aria-label*="Model Selector" i]';
            let last = null;
            let timer = 0;
            const report = () => {
                timer = 0;
                const button = document.querySelector(SELECTOR);
                let model = null;
                if (button) {
                    model = (button.getAttribute('aria-label') || '').replace(/,?\s*Model Selector\s*$/i, '').trim()
                        || button.textContent.trim() || null;
                }
                const key = model + '|' + location.pathname;
                if (key === last) return;
                last = key;
                try {
                    window.chrome.webview.postMessage({ sedalyon: 'model', model, url: location.href });
                } catch { }
            };
            const schedule = () => { if (!timer) timer = setTimeout(report, 400); };
            const start = () => {
                new MutationObserver(schedule).observe(document.documentElement, {
                    subtree: true, childList: true, attributes: true, attributeFilter: ['aria-label']
                });
                window.addEventListener('popstate', schedule);
                schedule();
            };
            if (document.documentElement) start();
            else document.addEventListener('DOMContentLoaded', start);
        })();
        """;

    private async Task InitializeModelWatchAsync(CoreWebView2 webView)
    {
        await webView.AddScriptToExecuteOnDocumentCreatedAsync(ModelWatcherScript);
        webView.WebMessageReceived += OnCopilotPageMessage;
    }

    private void OnCopilotPageMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        // Only our watcher, and only on Copilot's own pages.
        if (!IsOnCopilotDomain(args.Source))
            return;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(args.WebMessageAsJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("sedalyon", out JsonElement kind) || kind.GetString() != "model")
                return;

            string? model = root.TryGetProperty("model", out JsonElement m) && m.ValueKind == JsonValueKind.String
                ? m.GetString() : null;
            string? url = root.TryGetProperty("url", out JsonElement u) ? u.GetString() : null;
            UpdateModel(model, url);
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>
    /// Records what the picker shows. A missing picker (null) while the page re-renders keeps the last
    /// model; a different chat path is reported as a chat change even when the model is the same.
    /// </summary>
    private void UpdateModel(string? model, string? url)
    {
        string? path = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.AbsolutePath.TrimEnd('/') : null;
        bool chatChanged = path is not null && _chatPath is not null &&
                           !string.Equals(path, _chatPath, StringComparison.OrdinalIgnoreCase);
        if (path is not null)
            _chatPath = path;

        bool modelChanged = model is not null && model != CurrentModel;
        if (modelChanged)
            CurrentModel = model;

        if (modelChanged || chatChanged)
            ModelChanged?.Invoke(CurrentModel, chatChanged);
    }

    private async Task RefreshModelAsync()
    {
        if (_coreWebView is null)
            return;
        const string script = """
            (() => {
                const b = document.querySelector('button[aria-haspopup="menu"][aria-label*="Model Selector" i]');
                if (!b) return null;
                return (b.getAttribute('aria-label') || '').replace(/,?\s*Model Selector\s*$/i, '').trim()
                    || b.textContent.trim() || null;
            })()
            """;
        string json = await _coreWebView.ExecuteScriptAsync(script);
        string? model = JsonSerializer.Deserialize<string?>(json);
        UpdateModel(model, _coreWebView.Source);
    }

    public async Task<IReadOnlyList<CopilotModel>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        CoreWebView2 webView = RequireReadyForModels();
        await _lock.WaitAsync(cancellationToken);
        try
        {
            await OpenModelMenuAsync(webView, cancellationToken);
            try
            {
                return await ReadModelItemsAsync(webView);
            }
            finally
            {
                await CloseModelMenuAsync(webView, cancellationToken);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SelectModelAsync(CopilotModel model, CancellationToken cancellationToken = default)
    {
        CoreWebView2 webView = RequireReadyForModels();
        await _lock.WaitAsync(cancellationToken);
        try
        {
            await OpenModelMenuAsync(webView, cancellationToken);
            IReadOnlyList<CopilotModel> items = await ReadModelItemsAsync(webView);
            CopilotModel? target = items.FirstOrDefault(i => i.Id == model.Id);
            if (target is null)
            {
                await CloseModelMenuAsync(webView, cancellationToken);
                throw new InvalidOperationException(
                    $"Copilot's picker no longer offers {model.Name}. Options: {string.Join(", ", items.Select(i => i.Name))}.");
            }
            if (target.IsCurrent)
            {
                await CloseModelMenuAsync(webView, cancellationToken);
                return;
            }

            string click = $$"""
                ((id) => {
                    const el = document.querySelector('[role="menuitemradio"][data-testid="{{ModelItemTestIdPrefix}}' + CSS.escape(id) + '"]');
                    if (!el) return false;
                    el.click();
                    return true;
                })({{JsonSerializer.Serialize(target.Id)}})
                """;
            if (await webView.ExecuteScriptAsync(click) != "true")
                throw new InvalidOperationException($"Could not click {target.Name} in Copilot's model picker.");

            // The picker's label is the proof: it is what the watcher and the next prompt go by.
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(150, cancellationToken);
                await RefreshModelAsync();
                if (string.Equals(CurrentModel, target.Name, StringComparison.OrdinalIgnoreCase))
                    break;
            }

            await CloseModelMenuAsync(webView, cancellationToken);
            if (!string.Equals(CurrentModel, target.Name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Copilot did not switch to {target.Name}; its picker still says {CurrentModel ?? "nothing"}. Try /copilot to do it by hand.");
        }
        finally
        {
            _lock.Release();
        }
    }

    private CoreWebView2 RequireReadyForModels()
    {
        if (_coreWebView is null)
            throw new InvalidOperationException("Copilot WebView2 has not been initialized.");
        return State switch
        {
            CopilotState.Ready => _coreWebView,
            CopilotState.Busy => throw new InvalidOperationException("Copilot is answering a prompt; change the model once the Copilot dot is green."),
            CopilotState.SigningIn => throw new InvalidOperationException("Copilot is waiting for you to sign in: run /copilot."),
            _ => throw new InvalidOperationException("Copilot is not ready yet; wait for the green Copilot dot."),
        };
    }

    /// <summary>
    /// Opens the picker. A DOM click is enough for Fluent UI's menu trigger; if the menu does not
    /// appear, a real mouse click is sent through the DevTools protocol, as for the Send button.
    /// </summary>
    private static async Task OpenModelMenuAsync(CoreWebView2 webView, CancellationToken ct)
    {
        string open = $$"""
            (() => {
                if (document.querySelector('{{ModelItemSelector}}')) return { found: true, open: true };
                const button = document.querySelector('{{ModelButtonSelector}}');
                if (!button) return { found: false };
                button.scrollIntoView({ block: 'center' });
                const r = button.getBoundingClientRect();
                button.click();
                return { found: true, open: false, x: r.left + r.width / 2, y: r.top + r.height / 2 };
            })()
            """;

        using JsonDocument doc = JsonDocument.Parse(await webView.ExecuteScriptAsync(open));
        JsonElement root = doc.RootElement;
        if (!root.GetProperty("found").GetBoolean())
            throw new InvalidOperationException(
                "Copilot's model picker is not on the page. Open a chat in /copilot; the picker sits next to the chat box.");
        if (root.GetProperty("open").GetBoolean())
            return;

        if (await WaitForModelMenuAsync(webView, TimeSpan.FromSeconds(1.5), ct))
            return;

        await webView.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", """{"enabled":true}""");
        try
        {
            await DispatchClickAsync(webView, root.GetProperty("x").GetDouble(), root.GetProperty("y").GetDouble());
            if (await WaitForModelMenuAsync(webView, TimeSpan.FromSeconds(3), ct))
                return;
        }
        finally
        {
            await webView.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", """{"enabled":false}""");
        }

        throw new InvalidOperationException("Copilot's model picker did not open.");
    }

    private static async Task<bool> WaitForModelMenuAsync(CoreWebView2 webView, TimeSpan timeout, CancellationToken ct)
    {
        string present = $$"""!!document.querySelector('{{ModelItemSelector}}')""";
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (await webView.ExecuteScriptAsync(present) == "true")
                return true;
            await Task.Delay(100, ct);
        }
        return false;
    }

    private async Task<IReadOnlyList<CopilotModel>> ReadModelItemsAsync(CoreWebView2 webView)
    {
        string read = $$"""
            (() => [...document.querySelectorAll('{{ModelItemSelector}}')].map(el => {
                const text = sel => (el.querySelector(sel)?.textContent || '').trim();
                return {
                    id: el.getAttribute('data-testid').slice({{ModelItemTestIdPrefix.Length}}),
                    name: text('.fai-CapabilityPickerMenuItem__primaryContentWrapper') || text('.fui-MenuItem__content') || el.textContent.trim(),
                    description: text('.fui-MenuItem__subText'),
                    current: el.getAttribute('aria-checked') === 'true'
                };
            }))()
            """;

        using JsonDocument doc = JsonDocument.Parse(await webView.ExecuteScriptAsync(read));
        List<CopilotModel> models = [];
        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            string? description = item.GetProperty("description").GetString();
            models.Add(new CopilotModel(
                item.GetProperty("id").GetString() ?? "",
                item.GetProperty("name").GetString() ?? "",
                string.IsNullOrWhiteSpace(description) ? null : description,
                item.GetProperty("current").GetBoolean()));
        }

        _knownModels = models;
        return models;
    }

    /// <summary>Closes the picker if it is still open: Escape on the menu first, then the button again as a toggle.</summary>
    private static async Task CloseModelMenuAsync(CoreWebView2 webView, CancellationToken ct)
    {
        string escape = $$"""
            (() => {
                const item = document.querySelector('{{ModelItemSelector}}');
                if (!item) return true;
                const menu = item.closest('[role="menu"]') || item;
                const target = menu.contains(document.activeElement) ? document.activeElement : item;
                target.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape', keyCode: 27, bubbles: true, cancelable: true }));
                return false;
            })()
            """;
        string toggle = $$"""
            (() => { document.querySelector('{{ModelButtonSelector}}')?.click(); return true; })()
            """;

        foreach (string script in new[] { escape, toggle })
        {
            if (await webView.ExecuteScriptAsync(script) == "true" && script == escape)
                return;
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(1))
            {
                await Task.Delay(100, ct);
                if (await webView.ExecuteScriptAsync($$"""!document.querySelector('{{ModelItemSelector}}')""") == "true")
                    return;
            }
        }
        // Left open: harmless, the next prompt's click on the chat box dismisses it.
    }
}
