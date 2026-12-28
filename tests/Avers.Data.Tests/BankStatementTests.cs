using System.Text;
using Avers.Data.Finance;

namespace Avers.Data.Tests;

public class BankStatementTests
{
    private const string Account = "40702810000000000001";
    private static readonly SberRegister Register = new("00019", new DateOnly(2026, 9, 30), 1720m, 1678.03m, 41.97m, []);
    private const string Document = """
        СекцияДокумент=Платежное поручение
        Номер=19
        Дата=30.09.2026
        Сумма=1678.03
        ДатаПоступило=01.10.2026
        ПолучательСчет=40702810000000000001
        НазначениеПлатежа=Перечисление по реестру
        КонецДокумента
        """;
    private static BankCredit Match(string docs, string end = "КонецФайла", bool dos = false,
        string headerAccount = Account, string sectionAccount = Account)
    {
        var text = $"""
            1CClientBankExchange
            ВерсияФормата=1.02
            Кодировка={(dos ? "DOS" : "Windows")}
            ДатаНачала=01.10.2026
            ДатаКонца=02.10.2026
            РасчСчет={headerAccount}
            СекцияРасчСчет
            РасчСчет={sectionAccount}
            ВсегоПоступило=1678.03
            КонецРасчСчет
            {docs}
            {end}
            """;
        using var stream = new MemoryStream(CodePagesEncodingProvider.Instance.GetEncoding(dos ? 866 : 1251)!.GetBytes(text));
        return BankStatement.Match(stream, Register, Account);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NextQuarterCredit_DoesNotAddFeeTwice(bool dos)
    {
        var credit = Match(Document.Replace("Номер=19", "Номер=20") + "\n" + Document, dos: dos);
        Assert.Equal(new DateOnly(2026, 10, 1), credit.Posted);
        Assert.Equal(Register.Gross, credit.Amount + Register.Fee);
        Assert.Equal(0.01m, Match(Document.Replace("1678.03", "1678,04")).Amount - Register.Net);
    }

    [Theory]
    [InlineData("Номер=19", "Номер=20")]
    [InlineData("30.09.2026", "29.09.2026")]
    [InlineData("01.10.2026", "03.10.2026")]
    [InlineData("ДатаПоступило", "ДатаСписано")]
    [InlineData(Account, "40702810000000000002")]
    [InlineData("1678.03", "1678.031")]
    [InlineData("1678.03", "")]
    [InlineData("Сумма=1678.03", "Сумма=1678.03\nСумма=1678.03")]
    [InlineData("КонецДокумента", "")]
    public void NeverMatchesOnAmountAlone(string from, string to) =>
        Assert.Throws<InvalidDataException>(() => Match(Document.Replace(from, to)));

    [Fact]
    public void ConflictingAccountsCannotConfirmCredit()
    {
        const string other = "40702810000000000002";
        Assert.Throws<InvalidDataException>(() => Match(Document, headerAccount: other));
        Assert.Throws<InvalidDataException>(() => Match(Document, sectionAccount: other));
        var extra = $"СекцияРасчСчет\nРасчСчет={other}\nКонецРасчСчет\n";
        var credit = Match(extra + Document, headerAccount: $"{other}\nРасчСчет={Account}");
        Assert.Equal(Register.Net, credit.Amount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DetailsComeOnlyFromMatchedOrder(bool dos)
    {
        var unrelated = Document.Replace("Номер=19", "Номер=20").Replace("НазначениеПлатежа=", "Плательщик=Другой\nНазначениеПлатежа=");
        var order = Document.Replace("НазначениеПлатежа=Перечисление по реестру",
            "Плательщик1=Банк\nНазначениеПлатежа2=№ 19\nНазначениеПлатежа1=По реестру");
        var credit = Match(unrelated + "\n" + order, dos: dos);
        Assert.Equal("Банк", credit.Payer);
        Assert.Equal("По реестру № 19", credit.Purpose);
        var original = Match(Document.Replace("Номер=19", "Номер=19\nПлательщик=Банк А"), dos: dos);
        Assert.Equal("Банк А", original.Payer);
        Assert.Equal("Перечисление по реестру", original.Purpose);
        Assert.Throws<InvalidDataException>(() => Match(order.Replace("Номер=19", "Номер=19\nПлательщик1=Второй")));
    }

    [Fact]
    public void RejectsDuplicateAndTruncatedStatement()
    {
        Assert.Throws<InvalidDataException>(() => Match(Document + "\n" + Document));
        Assert.Throws<InvalidDataException>(() => Match(Document, ""));
        Assert.Throws<InvalidDataException>(() => Match(Document, "КонецФайла\n" + Document));
    }
}
