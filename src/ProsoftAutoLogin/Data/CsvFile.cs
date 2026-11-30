using System.IO;
using System.Text;

namespace ProsoftAutoLogin.Data;

/// <summary>Shared CSV helpers: path resolution, quoting, and UTF-8 / Windows-874 (Thai) detection.</summary>
public static class CsvFile
{
    public static string ResolveCsvPath(string relativeOrFullPath)
    {
        if (Path.IsPathRooted(relativeOrFullPath) && File.Exists(relativeOrFullPath))
        {
            return relativeOrFullPath;
        }

        // 1. Current directory
        var path1 = Path.GetFullPath(relativeOrFullPath);
        if (File.Exists(path1)) return path1;

        // 2. Base directory
        var path2 = Path.Combine(AppContext.BaseDirectory, relativeOrFullPath);
        if (File.Exists(path2)) return Path.GetFullPath(path2);

        // 3. Project root fallback
        var path3 = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", relativeOrFullPath));
        if (File.Exists(path3)) return path3;

        var path4 = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", relativeOrFullPath));
        if (File.Exists(path4)) return path4;

        return path1;
    }

    internal static string EscapeCsvValue(string value)
    {
        return value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
    }

    internal static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        bool inQuotes = false;
        var current = new StringBuilder();

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '\"')
                {
                    current.Append('\"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == ',' && !inQuotes)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        result.Add(current.ToString());
        return result;
    }

    private static List<string> ReadLinesWithShare(string path, Encoding encoding)
    {
        var result = new List<string>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, encoding);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            result.Add(line);
        }
        return result;
    }

    internal static (List<string> Lines, Encoding Encoding) ReadLinesWithDetectedEncoding(string path)
    {
        var utf8 = new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: false,
            throwOnInvalidBytes: true);

        try
        {
            return (ReadLinesWithShare(path, utf8), utf8);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var windows874 = Encoding.GetEncoding(874);
            return (ReadLinesWithShare(path, windows874), windows874);
        }
    }
}
