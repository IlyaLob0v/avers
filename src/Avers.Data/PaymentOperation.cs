namespace Avers.Data;

/// <summary>Завершённая кассовая операция. Ключ сохраняется и при отмене, и при закрытии без оплаты.</summary>
public sealed class PaymentOperation
{
    public const string ClosedWithoutPayment = "null";
    public Guid Id { get; set; }
    public int UserId { get; set; }
    public int SubscriberId { get; set; }
    public string Request { get; set; } = "";
    public string Receipt { get; set; } = "";
}
