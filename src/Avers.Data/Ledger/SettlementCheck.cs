using Microsoft.EntityFrameworkCore;

namespace Avers.Data.Ledger;

public sealed record EvidenceAmount(string Id, decimal Amount);
public sealed record EvidenceGap(string Type, string Id, decimal? Statement, decimal? Linked);

public static class SettlementCheck
{
    // Передаются итоги по ключу документа, включая даты/идентификатор банка или ФН/ФД/ФП.
    // Один документ может подтверждать несколько частей оплаты на разных лицевых счетах.
    public static List<EvidenceGap> Compare(LedgerDbContext db, string organization,
        IReadOnlyCollection<EvidenceAmount> receipts, IReadOnlyCollection<EvidenceAmount> bank)
    {
        if (string.IsNullOrWhiteSpace(organization)) throw new ArgumentException("Укажите организацию.");
        var checks = Index(receipts);
        var transfers = Index(bank);
        var receiptIds = checks.Keys.ToArray();
        var bankIds = transfers.Keys.ToArray();
        var rows = (from e in db.Events.AsNoTracking()
                    join a in db.Accounts.AsNoTracking() on e.AccountId equals a.Id
                    where a.Organization == organization && e.Kind == LedgerKind.Settlement
                        && (receiptIds.Contains(e.Receipt!) || bankIds.Contains(e.Bank!))
                    select new { e.Receipt, e.Amount, e.Bank, e.Net }).ToList();
        var gaps = new List<EvidenceGap>();
        Check("Чек", checks, rows.GroupBy(x => x.Receipt!).ToDictionary(g => g.Key, g => g.Sum(x => x.Amount)));
        Check("Банк", transfers, rows.GroupBy(x => x.Bank!).ToDictionary(g => g.Key, g => g.Sum(x => x.Net!.Value)));
        return gaps;

        void Check(string type, Dictionary<string, decimal> expected, Dictionary<string, decimal> linked)
        {
            foreach (var (id, amount) in expected)
                if (!linked.TryGetValue(id, out var actual) || actual != amount)
                    gaps.Add(new(type, id, amount, linked.ContainsKey(id) ? actual : null));
        }
    }

    private static Dictionary<string, decimal> Index(IEnumerable<EvidenceAmount> documents)
    {
        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var d in documents)
            if (string.IsNullOrWhiteSpace(d.Id) || d.Amount < 0 || decimal.Round(d.Amount, 2) != d.Amount || !result.TryAdd(d.Id, d.Amount))
                throw new ArgumentException("Проверьте ключ, сумму и повтор документа.");
        return result;
    }
}
