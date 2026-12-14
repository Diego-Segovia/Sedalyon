using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Sedalyon.Core.Text;

/// <summary>Checks that an edited XML-family or JSON file still parses.</summary>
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

    /// <summary>Returns the parse error, or null if the file parses or its format is not checked.</summary>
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
