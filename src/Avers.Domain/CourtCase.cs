using System.Text.Json.Serialization;

namespace Avers.Domain;

public sealed class CourtCase
{
    public int Id { get; set; }
    public long Revision { get; set; }
    public int SubscriberId { get; set; }
    /// <summary>Только для базы: по сети дело идёт без абонента, иначе описание API уходит в бесконечную вложенность.</summary>
    [JsonIgnore]
    public Subscriber Subscriber { get; set; } = null!;
    public string OrderNumber { get; set; } = "";
    public DateOnly OrderDate { get; set; }
    public string Court { get; set; } = "";
    public decimal Amount { get; set; }
    public string Status { get; set; } = "";
    public decimal StateDuty { get; set; }

    /// <summary>Куда направлен исполнительный документ: ОСП или ОСФР (пенсионный).</summary>
    public string WritSentTo { get; set; } = "";
    public DateOnly? WritSentDate { get; set; }

    /// <summary>Поступления по делу, как в таблице юристов: «901,58-28.11.24 + 214,93-24.12.24».</summary>
    public string Receipts { get; set; } = "";
    public string Notes { get; set; } = "";
    [JsonIgnore]
    public string Title => $"{OrderNumber} от {OrderDate:dd.MM.yyyy} — {Status}";
}
