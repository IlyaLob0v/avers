using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Avers.Data.Finance;

// Предварительная сверка одного поручения. Содержимое выписки не сохраняется.
public sealed record BankCredit(DateOnly Posted, decimal Amount, string? Payer = null, string? Purpose = null);

public static class BankStatement
{
    public static BankCredit Match(Stream input, SberRegister register, string account)
    {
        if (account.Length != 20 || !account.All(char.IsAsciiDigit))
            throw new InvalidDataException("Укажите 20 цифр расчётного счёта получателя.");
        using var buffer = new MemoryStream();
        var block = new byte[81920];
        int size;
        while ((size = input.Read(block)) > 0)
        {
            if (buffer.Length + size > 12 * 1024 * 1024) throw new InvalidDataException("Выписка больше 12 МБ.");
            buffer.Write(block, 0, size);
        }
        var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(1251)!;
        var dos = CodePagesEncodingProvider.Instance.GetEncoding(866)!;
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) encoding = Encoding.UTF8;
        else if (bytes[..Math.Min(bytes.Length, 1024)].IndexOf(dos.GetBytes("Кодировка=DOS")) >= 0) encoding = dos;
        buffer.Position = 0;
        using var reader = new StreamReader(buffer, encoding);
        if (reader.ReadLine()?.Trim() != "1CClientBankExchange")
            throw new InvalidDataException("Нужна текстовая выписка 1CClientBankExchange.");

        var header = new Dictionary<string, string>();
        var section = new Dictionary<string, string>();
        var headerAccounts = new HashSet<string>();
        var sectionAccounts = new HashSet<string>();
        string? kind = null;
        BankCredit? match = null;
        var end = false;
        var line = 1;
        InvalidDataException Error(string reason) => new($"Выписка, строка {line}. {reason}");
        DateOnly Date(string? s) => DateOnly.TryParseExact(s, "dd.MM.yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var value) ? value : throw Error("Неверная дата.");
        while (reader.ReadLine() is { } raw)
        {
            line++;
            var text = raw.Trim();
            if (text.Length == 0) continue;
            if (end || text.Length > 8192) throw Error("Лишние данные или слишком длинная строка.");
            if (text == "КонецФайла" && kind == null) { end = true; continue; }
            if (text == "КонецРасчСчет" && kind == "СекцияРасчСчет")
            {
                if (section.TryGetValue("РасчСчет", out var number)) sectionAccounts.Add(number);
                kind = null;
                continue;
            }
            if (text == "КонецДокумента" && kind == "СекцияДокумент")
            {
                kind = null;
                if (string.IsNullOrEmpty(section.GetValueOrDefault("ДатаПоступило")) ||
                    section.GetValueOrDefault("ПолучательСчет") != account ||
                    section.GetValueOrDefault("СекцияДокумент") != "Платежное поручение") continue;
                var order = section.GetValueOrDefault("Номер");
                if (string.IsNullOrEmpty(order) || order.TrimStart('0') != register.Order.TrimStart('0') ||
                    Date(section.GetValueOrDefault("Дата")) != register.OrderDate) continue;
                if (match != null) throw Error("Найдено несколько поручений с этим номером и датой. Проверьте выписку вручную.");
                var posted = Date(section["ДатаПоступило"]);
                if (posted < register.OrderDate || posted < Date(header.GetValueOrDefault("ДатаНачала")) ||
                    posted > Date(header.GetValueOrDefault("ДатаКонца"))) throw Error("Проверьте дату зачисления и период выписки.");
                var amount = section.GetValueOrDefault("Сумма");
                if (amount == null || !Regex.IsMatch(amount, @"^[0-9]{1,15}([.,][0-9]{1,2})?$") ||
                    !decimal.TryParse(amount.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var sum) || sum <= 0)
                    throw Error("Проверьте сумму зачисления.");
                var payer = section.GetValueOrDefault("Плательщик");
                if (string.IsNullOrEmpty(payer)) payer = section.GetValueOrDefault("Плательщик1");
                var purpose = section.GetValueOrDefault("НазначениеПлатежа");
                if (string.IsNullOrEmpty(purpose))
                    purpose = string.Join(" ", Enumerable.Range(1, 6)
                        .Select(i => section.GetValueOrDefault($"НазначениеПлатежа{i}")).Where(s => !string.IsNullOrEmpty(s)));
                match = new BankCredit(posted, sum, payer, purpose);
                continue;
            }
            if (text == "СекцияРасчСчет" || text.StartsWith("СекцияДокумент=", StringComparison.Ordinal))
            {
                if (kind != null) throw Error("Не закончена предыдущая секция.");
                section.Clear();
                kind = text.Split('=')[0];
                if (kind == "СекцияРасчСчет") continue;
            }
            var split = text.IndexOf('=');
            if (split <= 0) throw Error("Неизвестная строка или неверная граница секции.");
            var key = text[..split];
            var field = text[(split + 1)..].Trim();
            if (kind == null && key == "РасчСчет") { headerAccounts.Add(field); continue; }
            if (key is "ВерсияФормата" or "ДатаНачала" or "ДатаКонца" or "СекцияДокумент" or "РасчСчет" or
                "Номер" or "Дата" or "ПолучательСчет" or "ДатаПоступило" or "Сумма" or "Плательщик" or "Плательщик1" or
                "НазначениеПлатежа" or "НазначениеПлатежа1" or "НазначениеПлатежа2" or "НазначениеПлатежа3" or
                "НазначениеПлатежа4" or "НазначениеПлатежа5" or "НазначениеПлатежа6")
                if (!(kind == null ? header : section).TryAdd(key, field)) throw Error($"Повтор поля «{key}».");
        }
        if (!end || kind != null) throw Error("Файл оборван. Проверьте наличие строки «КонецФайла».");
        if (header.GetValueOrDefault("ВерсияФормата") is not ("1.02" or "1.03"))
            throw new InvalidDataException("Ожидается формат 1CClientBankExchange 1.02 или 1.03.");
        if (!headerAccounts.Contains(account) && !sectionAccounts.Contains(account))
            throw new InvalidDataException("Указанного счёта нет в выписке.");
        if (headerAccounts.Count > 0 && sectionAccounts.Count > 0 &&
            (!headerAccounts.Contains(account) || !sectionAccounts.Contains(account)))
            throw new InvalidDataException("Счёт получателя указан только в одной части выписки. Проверьте заголовок и разделы расчётных счетов.");
        return match ?? throw new InvalidDataException("Зачисление с таким счётом, номером и датой поручения не найдено. Проверьте соседние дни.");
    }
}
