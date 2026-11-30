using System.IO;
using System.Text;
using ProsoftAutoLogin.Automation;
using ProsoftAutoLogin.Configuration;
using ProsoftAutoLogin.Data;

namespace ProsoftAutoLogin.Tests;

public sealed class PriceCsvReaderTests
{
    private static string WriteTemp(string content, bool bom = true)
    {
        var path = Path.Combine(Path.GetTempPath(), $"price-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, content, new UTF8Encoding(bom));
        return path;
    }

    [Fact]
    public void ReadAll_ParsesCodesPricesAndSkipsCompleted()
    {
        var path = WriteTemp(
            "รหัสสินค้า,ราคาระดับ1,Time use,Status\n" +
            "NTS1-SN0506,400,,\n" +
            "NTS1-HTB-GY,\"1,250.50\",00:00:10,Completed\n" +
            "\n" +
            "NTS1-CD-04,abc,,\n");
        try
        {
            var all = PriceCsvReader.ReadAll(path);
            Assert.Equal(3, all.Count);
            Assert.Equal("NTS1-SN0506", all[0].ItemCode);
            Assert.Equal("400", all[0].PriceText);
            Assert.Equal(1250.50m, all[1].Price);
            Assert.True(all[1].IsCompleted);
            Assert.Null(all[2].Price);

            var pending = PriceCsvReader.FilterPending(all);
            Assert.Equal(["NTS1-SN0506", "NTS1-CD-04"], pending.Select(p => p.ItemCode));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReadAll_UsesPriceAliasWhenMainColumnMissing()
    {
        var path = WriteTemp("รหัสสินค้า,ราคาขาย\nA-1,99.5\n", bom: false);
        try
        {
            var record = Assert.Single(PriceCsvReader.ReadAll(path, priceColumnAliases: new ProductPriceOptions().PriceColumnAliases));
            Assert.Equal("99.5", record.PriceText);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReadAll_ThrowsWhenPriceColumnMissing()
    {
        var path = WriteTemp("รหัสสินค้า,จำนวน\nA-1,3\n");
        try
        {
            Assert.Throws<InvalidDataException>(() => PriceCsvReader.ReadAll(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UpdateResult_AppendsMissingResultColumnsAndWritesRow()
    {
        var path = WriteTemp("รหัสสินค้า,ราคาระดับ1\nA-1,10\nB-2,20\n");
        try
        {
            var records = PriceCsvReader.ReadAll(path);
            PriceCsvReader.UpdateResult(path, records[1], TimeSpan.FromSeconds(75), "Completed");

            var lines = File.ReadAllLines(path, Encoding.UTF8);
            Assert.Equal("รหัสสินค้า,ราคาระดับ1,Time use,Status", lines[0].TrimStart('﻿'));
            Assert.Equal("A-1,10", lines[1]);
            Assert.Equal("B-2,20,00:01:15,Completed", lines[2]);

            var reread = PriceCsvReader.ReadAll(path);
            Assert.Equal("A-1", Assert.Single(PriceCsvReader.FilterPending(reread)).ItemCode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("400", "400")]
    [InlineData("400.00", "400")]
    [InlineData(" 1,234.5 ", "1234.5")]
    [InlineData("฿12", "12")]
    public void ParsePrice_NormalizesNumbers(string raw, string expected)
    {
        var value = PriceCsvReader.ParsePrice(raw);
        Assert.NotNull(value);
        Assert.Equal(expected, new PriceCsvRecord(1, "X", raw, value, null).PriceText);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-5")]
    [InlineData("abc")]
    public void ParsePrice_RejectsInvalid(string raw)
    {
        Assert.Null(PriceCsvReader.ParsePrice(raw));
    }

    [Fact]
    public void ToScreenPoint_HandlesTopAndBottomOffsets()
    {
        var rect = new Win32Native.RECT { Left = 23, Top = 4, Right = 807, Bottom = 484 };
        Assert.Equal((222, 470), ProsoftAutomationService.ToScreenPoint(rect, new WindowOffset { X = 199, Y = 14, FromBottom = true }));
        Assert.Equal((468, 194), ProsoftAutomationService.ToScreenPoint(rect, new WindowOffset { X = 445, Y = 190 }));
    }

    [Theory]
    [InlineData("กำหนดรหัส\r\nสินค้า", "กำหนดรหัสสินค้า")]
    [InlineData("&Save", "Save")]
    [InlineData(" Price Level ", "PriceLevel")]
    public void CompactLabel_RemovesWhitespaceAndAccelerators(string input, string expected)
    {
        Assert.Equal(expected, ProsoftAutomationService.CompactLabel(input));
    }

    [Theory]
    [InlineData("Error", "", true)]
    [InlineData("myAccount", "ไม่สามารถบันทึกได้", true)]
    [InlineData("myAccount", "บันทึกเรียบร้อย", false)]
    public void IsProductSaveError_DetectsErrors(string title, string message, bool expected)
    {
        Assert.Equal(expected, ProsoftAutomationService.IsProductSaveError(title, message));
    }
}
