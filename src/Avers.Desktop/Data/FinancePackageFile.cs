using System.Text.Json;
using Avers.Data.Finance;

namespace Avers.Desktop.Data;

public static class FinancePackageFile
{
    private sealed record Package(string Format, Guid PackageId, string SnapshotHash, string Organization,
        int Period, string Currency, bool PostingAllowed, Guid? Replaces, int Count, decimal Total,
        AgentCheck? Agent, MonthControl Control, FinanceRow[] Lines);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    private static void Validate(byte[] bytes, FinancePeriod period)
    {
        var data = JsonSerializer.Deserialize<Package>(bytes, Options);
        if (data is not { Format: "avers.oek.reconciliation.v1", Currency: "RUB", PostingAllowed: false, Lines: not null }
            || !period.Released || period.Control == null || data.PackageId != period.Id
            || data.SnapshotHash != period.Hash || data.Organization != period.Organization
            || data.Period != period.Year * 100 + period.Month || data.Replaces != period.Changes?.PreviousId
            || data.Agent != period.Agent || data.Control != period.Control
            || data.Count != period.Control.Count || data.Total != period.Control.Total
            || data.Lines.Length != data.Count || !data.Lines.SequenceEqual(period.Rows.Where(row =>
                row.PaidAt is { } date && date.Year == period.Year && date.Month == period.Month)))
            throw new IOException("Пакет не совпадает с разрешённой сверкой. Откройте месяц заново.");
    }

    public static async Task<bool> SaveAsync(string path, byte[] bytes, FinancePeriod period, Func<bool> stillCurrent)
    {
        await Task.Run(() => Validate(bytes, period));
        if (!stillCurrent()) return false;
        // Временный файл рядом с назначением, чтобы замена не превратилась в копирование между дисками.
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".oek-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.WriteThrough))
                await stream.WriteAsync(bytes);
            if (!stillCurrent()) return false;
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
            return true;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
