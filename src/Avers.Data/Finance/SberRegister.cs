using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Avers.Data.Finance;

public sealed record SberTransfer(DateOnly Date, TimeOnly Time, string Id, string Account, decimal Gross, decimal Net, decimal Fee);

// Приложение 2, ТШ24. Проверка входящего реестра без импорта на лицевые счета.
// ФИО и адрес не нужны для сверки и не покидают входной поток.
public sealed record SberRegister(string Order, DateOnly OrderDate, decimal Gross, decimal Net, decimal Fee, List<SberTransfer> Transfers)
{
    public static SberRegister Read(Stream input)
    {
        const int maxBytes = 12 * 1024 * 1024;
        using var buffer = new MemoryStream();
        var block = new byte[81920];
        int size;
        while ((size = input.Read(block)) > 0)
        {
            if (buffer.Length + size > maxBytes) throw new InvalidDataException("Реестр Сбера больше 12 МБ.");
            buffer.Write(block, 0, size);
        }
        buffer.Position = 0;
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(1251)!;
        using var reader = new StreamReader(buffer, encoding, detectEncodingFromByteOrderMarks: true);
        var transfers = new List<SberTransfer>();
        var ids = new HashSet<string>();
        var line = 0;
        InvalidDataException Error(string message) => new($"Сбер, строка {line}. {message}");
        static bool Digits(string s) => s.Length is > 0 and <= 80 && s.All(char.IsAsciiDigit);
        DateOnly Date(string s) => DateOnly.TryParseExact(s, "dd-MM-yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var value) ? value : throw Error("Неверная дата, ожидается ДД-ММ-ГГГГ.");
        decimal Amount(string field)
        {
            if (field.Length > 18 || !Regex.IsMatch(field, @"^[0-9]+[,.][0-9]{2}$") ||
                !decimal.TryParse(field.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
                throw Error("Ожидается сумма с двумя знаками после запятой.");
            return value;
        }

        SberRegister? result = null;
        while (reader.ReadLine() is { } raw)
        {
            line++;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (result != null) throw Error("После контрольной строки обнаружены данные.");
            if (raw.Length > 4096) throw Error("Слишком длинная строка.");
            var fields = raw.Trim().Split(';', StringSplitOptions.TrimEntries);
            if (fields[^1] == "") fields = fields[..^1];
            if (fields[0].StartsWith('='))
            {
                if (fields[0] == "=") fields = fields[1..];
                else fields[0] = fields[0][1..];
                if (fields.Length != 6 || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                    || count != transfers.Count || count == 0 || !Digits(fields[4]))
                    throw Error("Проверьте число платежей и номер платёжного поручения.");
                result = new(fields[4], Date(fields[5]), Amount(fields[1]), Amount(fields[2]), Amount(fields[3]), transfers);
                if (result.Gross != transfers.Sum(x => x.Gross) || result.Net != transfers.Sum(x => x.Net)
                    || result.Fee != transfers.Sum(x => x.Fee))
                    throw Error("Оборот, перечисление или комиссия расходятся с итогами реестра.");
                continue;
            }
            if (fields.Length != 11 || !Digits(fields[2]) || !Digits(fields[3]) || !Digits(fields[4])
                || fields[5].Length is < 3 or > 30 || transfers.Count >= 100000)
                throw Error("Проверьте 11 полей, отделение, терминал, СУИП и лицевой счёт.");
            if (!ids.Add(fields[4])) throw Error("СУИП встречается повторно. Нужна проверка.");
            if (!TimeOnly.TryParseExact(fields[1], "HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                throw Error("Неверное время, ожидается ЧЧ-ММ-СС.");
            var item = new SberTransfer(Date(fields[0]), time, fields[4], fields[5], Amount(fields[8]), Amount(fields[9]), Amount(fields[10]));
            if (item.Gross != item.Net + item.Fee) throw Error("Перечисление и комиссия не равны сумме операции.");
            transfers.Add(item);
        }
        return result ?? throw new InvalidDataException("Нет контрольной строки «=» в реестре Сбера.");
    }
}
