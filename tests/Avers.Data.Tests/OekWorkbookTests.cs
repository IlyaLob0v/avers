using Avers.Data.Finance;
using ClosedXML.Excel;

namespace Avers.Data.Tests;

public class OekWorkbookTests
{
    private static MemoryStream Create(Action<IXLWorksheet> setup)
    {
        using var book = new XLWorkbook();
        book.AddWorksheet("Сводка").Cell(1, 1).Value = "В сводке нет платежей";
        var sheet = book.AddWorksheet("04-06");
        string[] columns = ["ACCOUNT,C,11", "LS", "PERIOD", "DATE_PAY,D", "SUMMA_AN", "SUM_P_AN",
            "SUMMA_DMF", "SUM_P_DMF", "KVIT_ID", "TYPE_PL"];
        for (var i = 0; i < columns.Length; i++) sheet.Cell(1, i + 1).Value = columns[i];
        for (var i = 2; i < 4; i++)
        {
            sheet.Cell(i, 1).Value = "0011";
            sheet.Cell(i, 3).Value = "0826";
            sheet.Cell(i, 4).Value = new DateTime(2026, 9, 5);
            sheet.Cell(i, 5).Value = "1 150,50";
            sheet.Cell(i, 6).Value = 0;
            sheet.Cell(i, 7).Value = 50;
            sheet.Cell(i, 8).Value = 1.89;
            sheet.Cell(i, 9).Value = $"00{i}";
            sheet.Cell(i, 10).Value = "Банк";
        }
        sheet.Cell(4, 5).FormulaA1 = "SUM(E2:E3)";
        setup(sheet);
        var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;
        return stream;
    }

    [Fact]
    public void Parse_PreservesMultiplicityAndIgnoresSummary()
    {
        using var file = Create(s => s.Cell(3, 10).Value = "Касса");
        var rows = OekWorkbook.Read(file);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Null(row.Error);
            Assert.True(row.PossibleDuplicate);
            Assert.Equal(1202.39m, row.Total);
            Assert.Equal(("0011", "", "0826", new DateOnly(2026, 9, 5)), (row.Account, row.Ls, row.ServicePeriod, row.PaidAt));
        });
        var hash = OekWorkbook.Fingerprint(rows);
        Assert.Equal(hash, OekWorkbook.Fingerprint(rows.AsEnumerable().Reverse().Select(r => r with { Sheet = "05", Line = r.Line + 3 })));
        Assert.NotEqual(hash, OekWorkbook.Fingerprint(rows.Take(1)));
        Assert.NotEqual(hash, OekWorkbook.Fingerprint(rows.Select(r => r with { Intercom = 49.99m })));
    }

    [Theory]
    [InlineData(4, "31.09.2026", "DATE_PAY")]
    [InlineData(5, "12x", "SUMMA_AN")]
    [InlineData(5, "10.005", "SUMMA_AN")]
    [InlineData(5, "1 2", "SUMMA_AN")]
    [InlineData(6, "1.25", "SUM_P_AN")]
    [InlineData(7, "", "SUMMA_DMF")]
    public void BadFields_AreFlaggedWithoutDiscardingTheRow(int index, string value, string error)
    {
        using var file = Create(s => s.Cell(2, index).Value = value);
        var rows = OekWorkbook.Read(file);
        Assert.Equal(2, rows.Count);
        Assert.Contains(error, rows[0].Error);
        Assert.Null(rows[1].Error);
    }

    [Fact]
    public void BrokenDailySheet_RejectsEntireFile()
    {
        using var file = Create(s => s.Cell(1, 4).Value = "");
        Assert.Contains("DATE_PAY", Assert.Throws<InvalidDataException>(() => OekWorkbook.Read(file)).Message);
        using var corrupt = new MemoryStream([1, 2, 3]);
        Assert.Throws<InvalidDataException>(() => OekWorkbook.Read(corrupt));
    }

    [Fact]
    public void September2026_LocalBooks()
    {
        var path = Environment.GetEnvironmentVariable("AVERS_OEK_TEST_DIR");
        if (string.IsNullOrEmpty(path)) return;
        var files = Directory.GetFiles(path, "ОЭК 092026 моя*.xlsx");
        Assert.Equal(2, files.Length);
        string? first = null;
        foreach (var file in files)
        {
            using var stream = File.OpenRead(file);
            var rows = OekWorkbook.Read(stream);
            Assert.Equal(33518, rows.Count);
            var errors = rows.Where(r => r.Error != null).Select(r => r.Error).Distinct().ToList();
            Assert.Empty(errors);
            var sep = rows.Where(r => r.PaidAt is { Year: 2026, Month: 9 }).ToList();
            Assert.Equal(33442, sep.Count);
            Assert.Equal(5275941.19m, sep.Sum(r => r.Total));
            Assert.Equal(2020, sep.Count(r => r.Ls == ""));
            Assert.Equal(237194.97m, sep.Where(r => r.Ls == "").Sum(r => r.Total));
            Assert.Equal(5, sep.Count(r => r.ServicePeriod == ""));
            var hash = OekWorkbook.Fingerprint(rows);
            first ??= hash;
            Assert.Equal(first, hash);
        }
    }
}
