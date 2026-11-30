using System.Globalization;
using System.IO;
using System.Text;

namespace ProsoftAutoLogin.Data;

/// <summary>One row of the price input CSV. LineIndex is the zero-based physical line in the file.</summary>
public sealed record PriceCsvRecord(
    int LineIndex,
    string ItemCode,
    string RawPrice,
    decimal? Price,
    string? ResultStatus)
{
    public bool IsCompleted =>
        string.Equals(ResultStatus?.Trim(), PriceCsvReader.CompletedStatus, StringComparison.OrdinalIgnoreCase);

    /// <summary>Price text typed into Prosoft (invariant, no thousands separator).</summary>
    public string PriceText => Price?.ToString("0.####", CultureInfo.InvariantCulture) ?? string.Empty;
}

public static class PriceCsvReader
{
    public const string CompletedStatus = "Completed";
    public const string TimeUseColumn = "Time use";
    public const string StatusColumn = "Status";

    public static List<PriceCsvRecord> ReadAll(
        string filePath,
        string itemCodeColumn = "รหัสสินค้า",
        string priceColumn = "ราคาระดับ1",
        IEnumerable<string>? priceColumnAliases = null)
    {
        var resolved = CsvFile.ResolveCsvPath(filePath);
        if (!File.Exists(resolved))
        {
            throw new FileNotFoundException($"ไม่พบไฟล์ CSV ที่: {resolved}", resolved);
        }

        var (lines, _) = CsvFile.ReadLinesWithDetectedEncoding(resolved);
        if (lines.Count == 0) return [];

        var headers = ReadHeaders(lines[0]);
        int codeIndex = FindHeader(headers, [itemCodeColumn, "รหัสสินค้า", "ItemCode", "Item Code"]);
        if (codeIndex < 0)
        {
            throw new InvalidDataException($"ไม่พบคอลัมน์รหัสสินค้า '{itemCodeColumn}' ในไฟล์ CSV");
        }

        var priceNames = new List<string> { priceColumn };
        if (priceColumnAliases is not null) priceNames.AddRange(priceColumnAliases);
        int priceIndex = FindHeader(headers, priceNames);
        if (priceIndex < 0)
        {
            throw new InvalidDataException(
                $"ไม่พบคอลัมน์ราคา (ลองหา: {string.Join(", ", priceNames.Where(n => !string.IsNullOrWhiteSpace(n)))}) ในไฟล์ CSV");
        }

        int statusIndex = headers.FindLastIndex(h => h.Equals(StatusColumn, StringComparison.OrdinalIgnoreCase));

        var result = new List<PriceCsvRecord>();
        for (int i = 1; i < lines.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            var columns = CsvFile.ParseCsvLine(lines[i]);
            var code = Get(columns, codeIndex);
            if (string.IsNullOrWhiteSpace(code)) continue;

            var rawPrice = Get(columns, priceIndex);
            result.Add(new PriceCsvRecord(i, code, rawPrice, ParsePrice(rawPrice), statusIndex >= 0 ? Get(columns, statusIndex) : null));
        }

        return result;
    }

    public static List<PriceCsvRecord> FilterPending(IEnumerable<PriceCsvRecord> records) =>
        records.Where(r => !r.IsCompleted).ToList();

    public static decimal? ParsePrice(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim().Replace("฿", string.Empty).Replace(" ", string.Empty);
        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) && value >= 0)
        {
            return value;
        }

        return null;
    }

    /// <summary>
    /// Writes "Time use" and "Status" for one row. Missing result columns are appended to the header.
    /// The file is rewritten as UTF-8 with BOM so Excel shows Thai correctly.
    /// </summary>
    public static void UpdateResult(string filePath, PriceCsvRecord record, TimeSpan elapsed, string status)
    {
        var resolved = CsvFile.ResolveCsvPath(filePath);
        var (lines, _) = CsvFile.ReadLinesWithDetectedEncoding(resolved);
        if (lines.Count == 0 || record.LineIndex <= 0 || record.LineIndex >= lines.Count) return;

        var headers = ReadHeaders(lines[0]);
        int timeIndex = headers.FindIndex(h => h.Equals(TimeUseColumn, StringComparison.OrdinalIgnoreCase));
        int statusIndex = headers.FindLastIndex(h => h.Equals(StatusColumn, StringComparison.OrdinalIgnoreCase));
        bool headerChanged = false;
        if (timeIndex < 0) { headers.Add(TimeUseColumn); timeIndex = headers.Count - 1; headerChanged = true; }
        if (statusIndex < 0) { headers.Add(StatusColumn); statusIndex = headers.Count - 1; headerChanged = true; }
        if (headerChanged) lines[0] = string.Join(",", headers.Select(CsvFile.EscapeCsvValue));

        var columns = CsvFile.ParseCsvLine(lines[record.LineIndex]);
        while (columns.Count < headers.Count) columns.Add(string.Empty);
        columns[timeIndex] = elapsed.ToString(@"hh\:mm\:ss");
        columns[statusIndex] = status;
        lines[record.LineIndex] = string.Join(",", columns.Select(CsvFile.EscapeCsvValue));

        using var stream = new FileStream(resolved, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        foreach (var line in lines) writer.WriteLine(line);
    }

    private static List<string> ReadHeaders(string headerLine)
    {
        var headers = CsvFile.ParseCsvLine(headerLine);
        return headers.Select(h => h.Trim().TrimStart('﻿').Trim()).ToList();
    }

    private static int FindHeader(List<string> headers, IEnumerable<string> names)
    {
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)))
        {
            var key = Compact(name);
            int index = headers.FindIndex(h => Compact(h).Equals(key, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) return index;
        }

        return -1;
    }

    private static string Compact(string value) =>
        new(value.Where(c => !char.IsWhiteSpace(c)).ToArray());

    private static string Get(List<string> columns, int index) =>
        index >= 0 && index < columns.Count ? columns[index].Trim() : string.Empty;
}
