using Microsoft.Web.WebView2.Core;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sedalyon.Services.Copilot;

public sealed partial class CopilotFileExtractor
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HashSet<string> _seenBlobUrls = new(StringComparer.Ordinal);

    private sealed record ExtractedBlobDto(
        string BlobUrl,
        string FileName,
        string ContentType,
        string Base64,
        string? Error);

    [GeneratedRegex(@"sandbox:/+[^\s\)\]\""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex SandboxPathRegex();

    public async Task SnapshotExistingBlobsAsync(CoreWebView2 webView)
    {
        const string script = """
            Array.from(document.querySelectorAll('a[href^="blob:"]')).map(a => a.href)
            """;

        string json = await webView.ExecuteScriptAsync(script);
        List<string>? urls = JsonSerializer.Deserialize<List<string>>(json);
        if (urls is null)
            return;

        foreach (string url in urls)
            _seenBlobUrls.Add(url);
    }

    public async Task<IReadOnlyList<CopilotFile>> ExtractNewFilesAsync(
        CoreWebView2 webView,
        string markdown,
        CancellationToken ct)
    {
        int expectedCount = SandboxPathRegex().Matches(markdown).Count;

        // If the reply references sandbox:// files, give Copilot's frontend a moment
        // to finish downloading them and creating the blob: anchor tags.
        TimeSpan waitWindow = expectedCount > 0
            ? TimeSpan.FromSeconds(8)
            : TimeSpan.FromMilliseconds(400);

        Stopwatch sw = Stopwatch.StartNew();
        List<ExtractedBlobDto> harvested = [];

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            harvested = await ReadUnseenBlobsAsync(webView);
            if (harvested.Count >= Math.Max(1, expectedCount) || sw.Elapsed >= waitWindow)
                break;

            await Task.Delay(250, ct);
        }

        List<CopilotFile> files = [];
        foreach (ExtractedBlobDto dto in harvested)
        {
            _seenBlobUrls.Add(dto.BlobUrl);

            if (!string.IsNullOrEmpty(dto.Error) || string.IsNullOrEmpty(dto.Base64))
                continue;

            byte[] bytes = Convert.FromBase64String(dto.Base64);
            files.Add(new CopilotFile(
                Id: Guid.NewGuid().ToString("N"),
                FileName: SanitizeFileName(dto.FileName),
                ContentType: dto.ContentType,
                Bytes: bytes));
        }

        return files;
    }

    private async Task<List<ExtractedBlobDto>> ReadUnseenBlobsAsync(CoreWebView2 webView)
    {
        string seenJson = JsonSerializer.Serialize(_seenBlobUrls);

        string expression = $$"""
            (async () => {
                const seen = new Set({{seenJson}});
                const links = Array.from(document.querySelectorAll('a[href^="blob:"]'))
                    .filter(a => !seen.has(a.href));

                const results = [];
                for (const a of links) {
                    const rawName = (
                        a.getAttribute('download') ||
                        a.getAttribute('aria-label') ||
                        a.textContent ||
                        'file'
                    ).trim();

                    const fileName = rawName.replace(/^Download\s+/i, '').trim() || 'file';

                    try {
                        const resp = await fetch(a.href);
                        const blob = await resp.blob();
                        const base64 = await new Promise((resolve, reject) => {
                            const reader = new FileReader();
                            reader.onloadend = () => {
                                const dataUrl = typeof reader.result === 'string' ? reader.result : '';
                                const commaIdx = dataUrl.indexOf(',');
                                resolve(commaIdx >= 0 ? dataUrl.slice(commaIdx + 1) : '');
                            };
                            reader.onerror = () => reject(reader.error || new Error('FileReader failed'));
                            reader.readAsDataURL(blob);
                        });

                        results.push({
                            blobUrl: a.href,
                            fileName,
                            contentType: blob.type || 'application/octet-stream',
                            base64,
                            error: null
                        });
                    } catch (err) {
                        results.push({
                            blobUrl: a.href,
                            fileName,
                            contentType: 'application/octet-stream',
                            base64: '',
                            error: String(err)
                        });
                    }
                }

                return results;
            })()
            """;

        string cdpParams = JsonSerializer.Serialize(new
        {
            expression,
            awaitPromise = true,
            returnByValue = true
        });

        string rawCdpResponse = await webView.CallDevToolsProtocolMethodAsync("Runtime.evaluate", cdpParams);
        using JsonDocument doc = JsonDocument.Parse(rawCdpResponse);

        if (!doc.RootElement.TryGetProperty("result", out JsonElement resultElem) ||
            !resultElem.TryGetProperty("value", out JsonElement valueElem) ||
            valueElem.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return valueElem.Deserialize<List<ExtractedBlobDto>>(JsonOptions) ?? [];
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new([.. name.Select(c => invalid.Contains(c) ? '_' : c)]);
        return string.IsNullOrWhiteSpace(cleaned) ? "copilot-file.txt" : cleaned;
    }
}