using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Sedalyon.Core.Text;

public static class FormatValidator
{
    private static readonly HashSet<string> XmlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xaml", ".xml", ".csproj", ".vbproj", ".fsproj", ".props", ".targets", ".config",
        ".resx", ".manifest", ".appxmanifest", ".nuspec", ".slnx", ".runsettings",
    };

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <returns>Null if the file parses or its format is not checked.</returns>
    public static string? Validate(string path, string text)
    {
        string ext = Path.GetExtension(path);
        try
        {
            if (XmlExtensions.Contains(ext))
                XDocument.Parse(text, LoadOptions.PreserveWhitespace);
            else if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                JsonDocument.Parse(text, JsonOptions).Dispose();
            return null;
        }
        catch (XmlException ex)
        {
            return $"not well-formed XML: line {ex.LineNumber}, position {ex.LinePosition}: {ex.Message}";
        }
        catch (JsonException ex)
        {
            return $"not valid JSON: line {ex.LineNumber + 1}: {ex.Message}";
        }
    }
}
