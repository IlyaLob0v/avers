using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;

namespace Avers.Data.Finance;

/// <summary>Дневной реестр. Итоги книги и формулы не являются источником платежей.</summary>
public static class OekWorkbook
{
    private static readonly string[] Fields = ["ACCOUNT", "LS", "PERIOD", "DATE_PAY", "SUMMA_AN",
        "SUM_P_AN", "SUMMA_DMF", "SUM_P_DMF", "KVIT_ID", "TYPE_PL"];

    public static List<FinanceRow> Read(Stream input)
    {
        try
        {
            using var source = new MemoryStream();
            var buffer = new byte[81920];
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                if (source.Length + count > 12 * 1024 * 1024)
                    throw new InvalidDataException("Файл ОЭК больше 12 МБ.");
                source.Write(buffer, 0, count);
            }
            source.Position = 0;
            using (var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true))
            {
                if (zip.Entries.Count > 500 || zip.Entries.Sum(x => x.Length) > 64 * 1024 * 1024 ||
                    zip.GetEntry("xl/workbook.xml") is null ||
                    zip.Entries.Any(e => e.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Нужна книга XLSX без макросов, до 64 МБ после распаковки.");
            }

            source.Position = 0;
            using var book = new XLWorkbook(source);
            var rows = new List<FinanceRow>();
            foreach (var sheet in book.Worksheets)
            {
                var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var cell in sheet.Row(1).CellsUsed(XLCellsUsedOptions.Contents))
                {
                    if (cell.HasFormula || cell.DataType != XLDataType.Text) continue;
                    var field = cell.GetString().Split(',')[0].Trim();
                    if (Fields.Contains(field, StringComparer.OrdinalIgnoreCase) && !columns.TryAdd(field, cell.Address.ColumnNumber))
                        throw new InvalidDataException($"Лист «{sheet.Name}» содержит два столбца {field}.");
                }
                // Проверяем даже испорченные дневные листы, иначе выпадает целый день.
                if (columns.Count < 2 && !Regex.IsMatch(sheet.Name, @"^\d{1,2}(-\d{1,2})?$")) continue;
                var missing = Fields.Where(f => !columns.ContainsKey(f)).ToArray();
                if (missing.Length != 0)
                    throw new InvalidDataException($"Лист «{sheet.Name}». Нет столбцов {string.Join(", ", missing)}.");

                foreach (var row in sheet.RowsUsed(XLCellsUsedOptions.Contents).Where(r => r.RowNumber() > 1))
                {
                    var cells = Fields.Select(f => row.Cell(columns[f])).ToArray();
                    if (cells.All(c => c.HasFormula || c.IsEmpty(XLCellsUsedOptions.Contents))) continue;
                    if (rows.Count >= 100_000) throw new InvalidDataException("В книге больше 100 000 операций.");
                    rows.Add(Parse(sheet.Name, row.RowNumber(), cells));
                }
            }
            if (rows.Count == 0) throw new InvalidDataException("Не найдены строки дневного реестра ОЭК.");
            // Одинаковая сумма не доказывает дубль. Сохраняем обе строки, в том числе из разных каналов.
            foreach (var group in rows.Select((r, i) => (r, i)).Where(x => x.r.Error is null)
                .GroupBy(x => (x.r.Account, x.r.ServicePeriod, x.r.PaidAt, x.r.Antenna, x.r.Intercom, x.r.Extra)))
            {
                if (group.Count() < 2) continue;
                foreach (var (_, index) in group) rows[index] = rows[index] with { PossibleDuplicate = true };
            }
            return rows;
        }
        catch (InvalidDataException) { throw; }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            throw new InvalidDataException("Не удалось прочитать книгу ОЭК. Проверьте формат XLSX и целостность файла.", ex);
        }
    }

    private static FinanceRow Parse(string sheet, int line, IXLCell[] cells)
    {
        var errors = new List<string>();
        string Text(int i)
        {
            var cell = cells[i];
            if (cell.HasFormula || cell.DataType is XLDataType.Error or XLDataType.Boolean)
            {
                errors.Add($"{Fields[i]} — нужна исходная величина без формулы");
                return "";
            }
            var value = cell.DataType == XLDataType.Number
                ? cell.GetFormattedString(CultureInfo.InvariantCulture).Trim() : cell.GetString().Trim();
            if (value.Length > 256) throw new InvalidDataException($"Лист «{sheet}», строка {line}. Слишком длинное поле {Fields[i]}.");
            return value;
        }

        decimal Money(int i)
        {
            var cell = cells[i];
            if (!cell.HasFormula && TryMoney(cell, out var value)) return value;
            errors.Add($"{Fields[i]} — нужна сумма в рублях с точностью до копейки");
            return 0m;
        }

        var account = Text(0);
        if (account == "") errors.Add("Нет номера ОЭК");
        var ls = Text(1);
        var period = Text(2);
        // Пустой PERIOD не отменяет поступление. Распределять его по месяцу без основания нельзя.
        if (period != "" && !Regex.IsMatch(period, @"^(0[1-9]|1[0-2])[0-9]{2}$")) errors.Add("PERIOD — ожидается ММГГ");
        DateOnly? date = null;
        if (!cells[3].HasFormula && cells[3].DataType == XLDataType.DateTime)
            date = DateOnly.FromDateTime(cells[3].GetDateTime());
        else if (DateOnly.TryParseExact(Text(3), ["dd.MM.yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture,
                     DateTimeStyles.None, out var parsed))
            date = parsed;
        else errors.Add("DATE_PAY — неверная дата оплаты");

        var antenna = Money(4);
        if (Money(5) != 0) errors.Add("Ненулевая SUM_P_AN требует проверки бухгалтерией");
        var intercom = Money(6);
        var extra = Money(7);
        var receipt = Text(8);
        var channel = Text(9);
        if (channel == "") errors.Add("Не указан канал платежа");
        return new FinanceRow(sheet, line, account, ls, period, date, antenna, intercom, extra, receipt, channel,
            errors.Count == 0 ? null : string.Join(". ", errors));
    }

    public static bool TryMoney(IXLCell cell, out decimal amount)
    {
        amount = 0;
        if (cell.HasFormula) return false;
        if (cell.DataType == XLDataType.Number)
        {
            if (!cell.TryGetValue(out amount)) return false;
        }
        else
        {
            if (cell.DataType != XLDataType.Text) return false;
            var text = cell.GetString().Trim().Replace('\u00A0', ' ');
            if (text.Length > 32 || !Regex.IsMatch(text, @"^[+-]?(?:[0-9]+|[0-9]{1,3}(?: [0-9]{3})+)(?:[.,][0-9]{1,2})?$") ||
                !decimal.TryParse(text.Replace(" ", "").Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out amount)) return false;
        }
        return amount is >= -9_999_999_999.99m and <= 9_999_999_999.99m && decimal.Round(amount, 2) == amount;
    }

    // Не включаем лист и позицию. Сортировка сохраняет кратность, в том числе одинаковых оплат.
    public static string Fingerprint(IEnumerable<FinanceRow> rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var key in rows.Select(r => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            r.Account,
            r.Ls,
            r.ServicePeriod,
            r.PaidAt,
            Antenna = (long)(r.Antenna * 100),
            Intercom = (long)(r.Intercom * 100),
            Extra = (long)(r.Extra * 100),
            r.Receipt,
            r.Channel,
            r.Error
        }))).Order(ByteArrayComparer.Instance))
            hash.AppendData(key);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }
}
