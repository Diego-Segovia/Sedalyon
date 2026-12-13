using Sedalyon.Models;
using System.Diagnostics;
using System.Text.Json;

namespace Sedalyon.Services.Copilot;

public static class CopilotSignalRParser
{
    public readonly record struct FrameResult(string? Markdown, bool IsComplete);

    public static IEnumerable<FrameResult> ParsePayload(string payloadData)
    {
        Debug.WriteLine($"[PAYLOAD]:{payloadData}");
        string[] segments = payloadData.Split(GlobalConstants.SingalRRecordSeparator, StringSplitOptions.RemoveEmptyEntries);

        foreach (string segment in segments)
        {
            if (TryParseFrame(segment, out FrameResult result))
            {
                yield return result;
            }
        }
    }

    private static bool TryParseFrame(string json, out FrameResult result)
    {
        result = default;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (!root.TryGetProperty("type", out JsonElement typeProp) ||
                typeProp.ValueKind != JsonValueKind.Number)
            {
                return false;
            }

            int signalRType = typeProp.GetInt32();

            // 6 = SignalR ping/keepalive
            if (signalRType == 6)
            {
                return false;
            }

            string? markdown = null;

            // Type 1: Invocation (live updates under arguments[0].messages)
            if (signalRType == 1 &&
                root.TryGetProperty("arguments", out JsonElement args) &&
                args.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement arg in args.EnumerateArray())
                {
                    markdown ??= ExtractBotMarkdown(arg);
                }
            }

            // Type 2: StreamItem / Type 3: Completion (final snapshot under item.messages)
            if (root.TryGetProperty("item", out JsonElement item))
            {
                markdown ??= ExtractBotMarkdown(item);
            }

            bool isComplete = signalRType == 3;

            if (markdown is not null || isComplete)
            {
                result = new FrameResult(markdown, isComplete);
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ExtractBotMarkdown(JsonElement container)
    {
        if (!container.TryGetProperty("messages", out JsonElement messages) ||
            messages.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? latestText = null;

        foreach (JsonElement msg in messages.EnumerateArray())
        {
            if (!msg.TryGetProperty("author", out JsonElement authorProp) ||
                !string.Equals(authorProp.GetString(), "bot", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Skip internal tool/search/card messages; keep standard chat replies
            if (msg.TryGetProperty("messageType", out JsonElement msgTypeProp))
            {
                string? msgType = msgTypeProp.GetString();
                if (!string.IsNullOrEmpty(msgType) &&
                    !string.Equals(msgType, "Chat", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (msg.TryGetProperty("text", out JsonElement textProp))
            {
                string? text = textProp.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    latestText = text;
                }
            }
        }

        return latestText;
    }
}