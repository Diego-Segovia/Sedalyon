using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using Sedalyon.Services;
using System.Text.Json;

namespace Sedalyon.Bridge
{
    public sealed class WebMessageRouter(
        ICopilotService copilotService,
        DispatcherQueue dispatcher,
        Action onOpenCopilotWindow)
    {
        private CoreWebView2? _webView;

        public void Attach(CoreWebView2 webView)
        {
            _webView = webView;
            _webView.WebMessageReceived += OnWebMessageReceived;
        }

        private async void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(args.WebMessageAsJson);
                JsonElement root = doc.RootElement;

                if (!root.TryGetProperty("type", out JsonElement typeProp))
                    return;

                if (typeProp.GetString() == "prompt" &&
                    root.TryGetProperty("text", out JsonElement textProp))
                {
                    string prompt = (textProp.GetString() ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(prompt))
                        return;

                    if (prompt.Equals("/copilot", StringComparison.OrdinalIgnoreCase))
                    {
                        dispatcher.TryEnqueue(() => onOpenCopilotWindow());
                        PostMessage(new { type = "status", text = "Opened M365 Copilot window" });
                        return;
                    }

                    await HandlePromptAsync(prompt);
                }
            }
            catch (Exception ex)
            {
                PostMessage(new { type = "reply", text = $"[Error] {ex.Message}" });
                PostMessage(new { type = "status", text = "Error occurred · Copilot ready" });
            }
        }

        private async Task HandlePromptAsync(string prompt)
        {
            PostMessage(new { type = "busy", value = true });
            try
            {
                string markdown = await copilotService.SendPromptAsync(
                    prompt,
                    onStatus: status => PostMessage(new { type = "status", text = status }));

                PostMessage(new { type = "reply", markdown });
            }
            finally
            {
                PostMessage(new { type = "busy", value = false });
            }
        }

        private void PostMessage(object payload)
        {
            string json = JsonSerializer.Serialize(payload);
            dispatcher.TryEnqueue(() => _webView?.PostWebMessageAsJson(json));
        }
    }
}