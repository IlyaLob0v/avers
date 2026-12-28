using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Data.Tests;

public class TicketNumberConcurrencyTests
{
    [Fact]
    public async Task ParallelAccepts_CommitEveryTicketWithUniqueConsecutiveNumbers()
    {
        var path = Path.Combine(Path.GetTempPath(), $"avers-ticket-numbers-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<AversDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False;Default Timeout=30").Options;
        try
        {
            int houseId;
            using (var seed = new AversDbContext(options))
            {
                seed.Database.EnsureCreated();
                var house = new House { Number = "1", Street = new Street { Name = "Тестовая" } };
                seed.Houses.Add(house);
                seed.SaveChanges();
                houseId = house.Id;
                Tickets.Accept(seed, new WorkTicket { HouseId = houseId, Fault = "Первая" });
            }

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 20).Select(async i =>
            {
                await start.Task;
                return await Task.Run(() =>
                {
                    using var db = new AversDbContext(options);
                    return Tickets.Accept(db, new WorkTicket { HouseId = houseId, Fault = $"Заявка {i}" }).Number;
                });
            }).ToArray();
            start.SetResult();
            var numbers = await Task.WhenAll(tasks);
            Assert.Equal(Enumerable.Range(2, 20), numbers.Order());
            using var verify = new AversDbContext(options);
            Assert.Equal(21, verify.Tickets.Count());
            Assert.Equal(21, verify.Tickets.Select(t => t.Fault).Distinct().Count());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void FailedAccept_RollsBackAndReleasesNumber()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var house = new House { Number = "1", Street = new Street { Name = "Тестовая" } };
        db.Houses.Add(house);
        db.SaveChanges();
        Assert.Throws<DbUpdateException>(() =>
            Tickets.Accept(db, new WorkTicket { HouseId = int.MaxValue, Fault = "Ошибка адреса" }));
        db.ChangeTracker.Clear();
        var saved = Tickets.Accept(db, new WorkTicket { HouseId = house.Id, Fault = "Верный адрес" });
        Assert.Equal(1, saved.Number);
        Assert.Single(db.Tickets);
    }
}
