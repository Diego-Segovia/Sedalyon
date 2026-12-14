using System.Security.Cryptography;
using System.Text;

namespace Sedalyon.Core.Changes;

/// <summary>Reads and writes text files byte-faithfully: the encoding and BOM a file had are kept.</summary>
public static class DiskText
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Encoding Utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    public static (string Text, Encoding Encoding) Read(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        Encoding encoding = DetectEncoding(bytes);
        int preamble = encoding.GetPreamble().Length;
        return (encoding.GetString(bytes, preamble, bytes.Length - preamble), encoding);
    }

    /// <summary>Encoding for a new file: UTF-8 without BOM.</summary>
    public static Encoding DefaultEncoding => Utf8NoBom;

    private static Encoding DetectEncoding(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF)
            return Utf8Bom;
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE)
            return new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF)
            return new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
        return Utf8NoBom;
    }

    public static byte[] Encode(string text, Encoding encoding) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

    /// <summary>Writes through a temp file in the same folder, so a crash never leaves a half-written file.</summary>
    public static void WriteAtomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".sedalyon-tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>The newline style of a file next to <paramref name="path"/>, for new files; else the OS default.</summary>
    public static string NewLineNear(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        while (dir is not null && !Directory.Exists(dir))
            dir = Path.GetDirectoryName(dir);
        if (dir is null)
            return Environment.NewLine;

        string? sibling = Directory.EnumerateFiles(dir)
            .FirstOrDefault(f => Path.GetExtension(f) is ".cs" or ".xaml" or ".csproj" or ".json" or ".md");
        if (sibling is null)
            return Environment.NewLine;

        string text = File.ReadAllText(sibling);
        int lf = text.IndexOf('\n');
        return lf < 0 ? Environment.NewLine : lf > 0 && text[lf - 1] == '\r' ? "\r\n" : "\n";
    }
}
