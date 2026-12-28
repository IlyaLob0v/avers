using System.Text;
using Avers.Data.Finance;

namespace Avers.Data.Tests;

public sealed class SberRegisterTests
{
    private const string First = "30-11-2026;09-04-00;1;002;00123;00015;;;150,00;144,00;6,00";
    private const string Second = "30-11-2026;11-05-01;1;002;00124;00016;;;540,00;518,40;21,60";
    private const string Footer = "=;2;690,00;662,40;27,60;00019;01-12-2026";
    private static SberRegister Load(string input) => SberRegister.Read(new MemoryStream(Encoding.ASCII.GetBytes(input)));

    [Fact]
    public void SeparatesNetCommissionAndPaymentDates()
    {
        var result = Load($"{First}\r\n{Second}\r\n{Footer}\r\n");
        Assert.Equal(("00019", new DateOnly(2026, 12, 1), 690m, 662.40m, 27.60m),
            (result.Order, result.OrderDate, result.Gross, result.Net, result.Fee));
        Assert.Equal(("00015", "00123", new DateOnly(2026, 11, 30)),
            (result.Transfers[0].Account, result.Transfers[0].Id, result.Transfers[0].Date));
    }

    [Theory]
    [InlineData("=;2", "=;3")]
    [InlineData("27,60", "27,61")]
    [InlineData("00124", "00123")]
    [InlineData("144,00", "144,01")]
    [InlineData("30-11-2026", "31-11-2026")]
    [InlineData("6,00", "6,001")]
    [InlineData(Footer, "")]
    [InlineData(Footer, Footer + "\n" + First)]
    public void RejectsUnbalancedOrMalformedFiles(string from, string to) =>
        Assert.Throws<InvalidDataException>(() => Load($"{First}\n{Second}\n{Footer}".Replace(from, to)));
}
