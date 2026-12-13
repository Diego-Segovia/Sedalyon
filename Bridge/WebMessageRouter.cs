using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using Sedalyon.Core.Protocol;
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
        private string? _lastMarkdown;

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

                    if (prompt.StartsWith('/'))
                    {
                        await HandleCommandAsync(prompt);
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

        private async Task HandleCommandAsync(string commandLine)
        {
            string[] parts = commandLine.Split(' ', 2, StringSplitOptions.TrimEntries);
            string command = parts[0].ToLowerInvariant();
            string argument = parts.Length > 1 ? parts[1] : string.Empty;

            switch (command)
            {
                case "/copilot":
                    dispatcher.TryEnqueue(() => onOpenCopilotWindow());
                    PostMessage(new { type = "status", text = "Opened M365 Copilot window" });
                    break;

                case "/contract" when argument.Equals("show", StringComparison.OrdinalIgnoreCase):
                    PostMessage(new
                    {
                        type = "reply",
                        markdown = "Paste this into Copilot's Custom Instructions if memory is disabled in your tenant:\n\n````text\n"
                            + SedalyonContract.Text + "\n````"
                    });
                    break;

                case "/contract":
                    await SendContractAsync();
                    break;

                case "/raw":
                    PostRawReply();
                    break;

                default:
                    PostMessage(new { type = "reply", text = $"{command} is not implemented yet." });
                    break;
            }
        }

        private async Task SendContractAsync()
        {
            string markdown = await SendToCopilotAsync(SedalyonContract.Text);
            EditBlockParseResult parsed = EditBlockParser.Parse(markdown);

            PostMessage(new { type = "reply", markdown });
            PostEditSummary(parsed);
            PostMessage(new
            {
                type = "status",
                text = SedalyonContract.IsHandshakeValid(parsed)
                    ? $"Contract v{SedalyonContract.Version} accepted · Copilot ready"
                    : "Contract handshake failed: no tagged sample block in reply. Try /contract again or /contract show."
            });
        }

        private async Task HandlePromptAsync(string prompt)
        {
            string markdown = await SendToCopilotAsync(prompt);
            EditBlockParseResult parsed = EditBlockParser.Parse(markdown);

            PostMessage(new { type = "reply", markdown });
            PostEditSummary(parsed);
        }

        private async Task<string> SendToCopilotAsync(string prompt)
        {
            PostMessage(new { type = "busy", value = true });
            try
            {
                _lastMarkdown = await copilotService.SendPromptAsync(
                    prompt,
                    onStatus: status => PostMessage(new { type = "status", text = status }));
                return _lastMarkdown;
            }
            finally
            {
                PostMessage(new { type = "busy", value = false });
            }
        }

        /// <summary>Shows the last reply's raw markdown exactly as received, so tag formatting can be inspected.</summary>
        private void PostRawReply()
        {
            if (_lastMarkdown is null)
            {
                PostMessage(new { type = "reply", text = "No Copilot reply yet." });
                return;
            }

            // Use a fence longer than any backtick run in the reply so it cannot close early.
            int longestRun = System.Text.RegularExpressions.Regex.Matches(_lastMarkdown, "`+")
                .Select(m => m.Length).DefaultIfEmpty(0).Max();
            string fence = new('`', Math.Max(3, longestRun + 1));

            PostMessage(new { type = "reply", markdown = $"Raw markdown of the last reply:\n\n{fence}text\n{_lastMarkdown}\n{fence}" });
        }

        private void PostEditSummary(EditBlockParseResult parsed)
        {
            if (parsed.Blocks.Count > 0 || parsed.Problems.Count > 0)
            {
                PostMessage(new
                {
                    type = "edits",
                    blocks = parsed.Blocks.Select(b => new
                    {
                        file = b.FilePath,
                        op = b.Op.ToString().ToLowerInvariant(),
                        language = b.Language,
                        line = b.Line
                    }),
                    problems = parsed.Problems
                });
            }

            if (parsed.HasVisibleTags)
            {
                PostMessage(new
                {
                    type = "status",
                    text = "Copilot wrote Sedalyon tags in a visible form. Run /contract to re-send the contract."
                });
            }
            else if (parsed.HasContractDrift)
            {
                PostMessage(new
                {
                    type = "status",
                    text = "Copilot replied without valid Sedalyon tags. Run /contract to re-send the contract."
                });
            }
        }

        private void PostMessage(object payload)
        {
            string json = JsonSerializer.Serialize(payload);
            dispatcher.TryEnqueue(() => _webView?.PostWebMessageAsJson(json));
        }
    }
}
