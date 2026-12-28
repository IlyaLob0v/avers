using System.Security.Cryptography;
using System.Text;
using Avers.Contracts;

namespace Avers.Desktop.Data;

/// <summary>На диске только ключ операции. Реквизиты для повтора остаются в памяти до выхода.</summary>
public sealed class PaymentJournal(string directory, Uri server, int userId, Func<int, Guid, Task<PaymentResolution>> resolve)
{
    public Task<PaymentResolution> ResolveAsync(int subscriberId, Guid id) => resolve(subscriberId, id);

    private string Marker(int subscriberId)
    {
        var scope = FormattableString.Invariant($"{server.AbsoluteUri}\n{userId}\n{subscriberId}");
        return Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))) + ".pending");
    }

    public Guid? Find(int subscriberId)
    {
        try
        {
            var bytes = File.ReadAllBytes(Marker(subscriberId));
            if (bytes.Length != 16 || new Guid(bytes) == Guid.Empty)
                throw new StoreException("Повреждена отметка оплаты. Сверьте журнал с администратором перед новой оплатой.");
            return new Guid(bytes);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new StoreException("Не удалось проверить отметку оплаты на компьютере. Повторите проверку.");
        }
    }

    public void Begin(int subscriberId, Guid id)
    {
        var file = Marker(subscriberId);
        var temp = file + "." + id.ToString("N");
        try
        {
            Directory.CreateDirectory(directory);
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(id.ToByteArray());
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, file); // Другой экземпляр мог начать оплату. Не затираем его ключ.
            }
            finally { File.Delete(temp); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new StoreException("Оплата не отправлена. Проверьте незавершённую операцию, место и права записи на компьютере.");
        }
    }

    public void Finish(int subscriberId, Guid id)
    {
        try
        {
            var file = Marker(subscriberId);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Delete);
            Span<byte> bytes = stackalloc byte[16];
            stream.ReadExactly(bytes);
            if (stream.Length == 16 && new Guid(bytes) == id)
                File.Delete(file);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new StoreException("Отметку на компьютере снять не удалось. Повторите проверку перед следующей оплатой.");
        }
    }
}
