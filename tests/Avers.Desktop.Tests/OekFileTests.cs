using Avers.Desktop.Reports;
using ClosedXML.Excel;

namespace Avers.Desktop.Tests;

public class OekFileTests
{
    [Theory]
    [InlineData(6, "не число", "SUMMA_AN")]
    [InlineData(5, "12.123", "NACH_AN")]
    [InlineData(7, "31.09.2026", "DATE_PAY")]
    public void Read_RejectsMalformedValues(int column, string value, string error)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nach082026_an-{Guid.NewGuid():N}.xlsx");
        try
        {
            using var book = new XLWorkbook();
            var sheet = book.AddWorksheet("Лист1");
            string[] headers = ["ACCOUNT", "LS", "ADDRESS", "NKWART", "NACH_AN", "SUMMA_AN", "DATE_PAY"];
            for (var c = 0; c < headers.Length; c++) sheet.Cell(1, c + 1).Value = headers[c];
            sheet.Cell(2, 1).Value = "0011";
            sheet.Cell(2, column).Value = value;
            book.SaveAs(path);
            Assert.Contains(error, Assert.Throws<InvalidDataException>(() => OekFile.Read(path)).Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Read_TakesFieldsByDbfHeaders()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nach082026_an-{Guid.NewGuid():N}.xlsx");
        using (var book = new XLWorkbook())
        {
            var sheet = book.AddWorksheet("Лист1");
            string[] headers = ["ACCOUNT,C,11", "LS,C,11", "ADDRESS,C,100", "NKWART,C,10", "DN,N,10,2", "NACH_AN,N,10,2",
                "TAR,N,8,2", "SUMMA_AN,N,10,2", "DATE_PAY,D"];
            for (var c = 0; c < headers.Length; c++)
                sheet.Cell(1, c + 1).Value = headers[c];
            sheet.Cell(2, 1).Value = "96010170082";
            sheet.Cell(2, 2).Value = "242236";
            sheet.Cell(2, 3).Value = "г. Омск, б-р. Мартынова д. 17, 8";
            sheet.Cell(2, 4).Value = "8";
            sheet.Cell(2, 6).Value = 150;
            sheet.Cell(2, 8).Value = 115.5;
            sheet.Cell(2, 9).Value = new DateTime(2026, 8, 14);
            sheet.Cell(3, 1).Value = "86054026476";
            book.SaveAs(path);
        }

        var rows = OekFile.Read(path);
        File.Delete(path);

        Assert.Equal(2, rows.Count);
        Assert.Equal(new Avers.Data.OekRow("96010170082", "242236", "г. Омск, б-р. Мартынова д. 17, 8", "8", 150, 115.5m, new DateOnly(2026, 8, 14)), rows[0]);
        Assert.Equal(("", 0m, (DateOnly?)null), (rows[1].Account, rows[1].Paid, rows[1].PaidAt));
    }

    [Fact]
    public void Read_NumbersAndDateStoredAsText()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nach082026_an-{Guid.NewGuid():N}.xlsx");
        using (var book = new XLWorkbook())
        {
            var sheet = book.AddWorksheet("Лист1");
            string[] headers = ["ACCOUNT,C,11", "LS,C,11", "ADDRESS,C,100", "NKWART,C,10", "NACH_AN,N,10,2", "SUMMA_AN,N,10,2", "DATE_PAY,D"];
            for (var c = 0; c < headers.Length; c++)
                sheet.Cell(1, c + 1).Value = headers[c];
            sheet.Cell(2, 1).Value = "96010170082";
            sheet.Cell(2, 5).Value = "150,00";
            sheet.Cell(2, 6).Value = "115,50";
            sheet.Cell(2, 7).Value = "14.08.2026";
            sheet.Cell(3, 1).Value = "86054026476";
            sheet.Cell(3, 5).Value = "1 150.5";
            book.SaveAs(path);
        }

        var rows = OekFile.Read(path);
        File.Delete(path);

        Assert.Equal((150m, 115.5m, (DateOnly?)new DateOnly(2026, 8, 14)), (rows[0].Accrued, rows[0].Paid, rows[0].PaidAt));
        Assert.Equal(1150.5m, rows[1].Accrued);
    }
}
