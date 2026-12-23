using System.Globalization;
using System.Text.RegularExpressions;
using Avers.Data;
using Avers.Data.Finance;
using ClosedXML.Excel;

namespace Avers.Desktop.Reports;

/// <summary>
/// Файл начислений ОЭК (nachMMYYYY_an, DBF, сохранённый в Excel): первая строка — поля DBF вида «ACCOUNT,C,11».
/// Нужны ACCOUNT, LS, ADDRESS, NKWART, NACH_AN, SUMMA_AN и DATE_PAY.
/// </summary>
public static class OekFile
{
    private static readonly string[] Required = ["ACCOUNT", "LS", "ADDRESS", "NKWART", "NACH_AN", "SUMMA_AN", "DATE_PAY"];

    /// <summary>Строки файла; если какого-то поля нет — <see cref="InvalidDataException"/> с его названием.</summary>
    public static List<OekRow> Read(string path)
    {
        using var book = new XLWorkbook(path);
        var sheet = book.Worksheet(1);
        var columns = new Dictionary<string, int>();
        foreach (var cell in sheet.Row(1).CellsUsed())
        {
            var name = cell.GetString().Split(',')[0].Trim().ToUpperInvariant();
            if (!columns.TryAdd(name, cell.Address.ColumnNumber) && Required.Contains(name))
                throw new InvalidDataException($"В файле два столбца {name}.");
        }
        var missing = Required.Where(c => !columns.ContainsKey(c)).ToList();
        if (missing.Count > 0)
            throw new InvalidDataException($"В файле нет полей: {string.Join(", ", missing)}. Нужен файл начислений ОЭК (nachMMYYYY_an).");

        var rows = new List<OekRow>();
        foreach (var row in sheet.RowsUsed().Skip(1))
        {
            string Text(string c) => row.Cell(columns[c]).GetFormattedString().Trim();
            // Суммы и даты бывают и текстом («115,50», «14.08.2026»): запятая — десятичная, а не разделитель тысяч.
            decimal Money(string c)
            {
                var cell = row.Cell(columns[c]);
                if (cell.IsEmpty(XLCellsUsedOptions.Contents)) return 0;
                return OekWorkbook.TryMoney(cell, out var value) ? value
                    : throw new InvalidDataException($"Строка {row.RowNumber()}, {c} — неверная сумма.");
            }
            var account = Text("ACCOUNT");
            if (account == "")
                continue;
            var date = row.Cell(columns["DATE_PAY"]);
            DateOnly? paidAt = null;
            if (date.HasFormula) throw new InvalidDataException($"Строка {row.RowNumber()}, DATE_PAY — формула вместо даты.");
            if (date.DataType == XLDataType.DateTime)
                paidAt = DateOnly.FromDateTime(date.GetDateTime());
            else if (DateOnly.TryParseExact(Text("DATE_PAY"), "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                paidAt = t;
            else if (!date.IsEmpty(XLCellsUsedOptions.Contents))
                throw new InvalidDataException($"Строка {row.RowNumber()}, DATE_PAY — неверная дата.");
            rows.Add(new OekRow(account, Text("LS"), Text("ADDRESS"), Text("NKWART"), Money("NACH_AN"), Money("SUMMA_AN"), paidAt));
        }
        return rows;
    }

    /// <summary>Месяц из имени файла: nach082026_an — 08.2026; имя не в таком виде — null.</summary>
    public static DateOnly? MonthFromName(string path)
    {
        var m = Regex.Match(Path.GetFileName(path), @"^nach(\d{2})(\d{4})", RegexOptions.IgnoreCase);
        return m.Success && int.Parse(m.Groups[1].Value) is >= 1 and <= 12 and var month
            ? new DateOnly(int.Parse(m.Groups[2].Value), month, 1)
            : null;
    }
}
