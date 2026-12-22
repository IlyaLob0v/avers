using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avers.Contracts;
using Avers.Data;
using Avers.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Avers.Server.Tests;

public sealed class WorkplaceLoadTests(ITestOutputHelper output)
{
    private sealed class LoadFactAttribute : FactAttribute
    {
        public LoadFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AVERS_TEST_POSTGRES")) ||
                Environment.GetEnvironmentVariable("AVERS_WORKPLACE_LOAD") != "1")
                Skip = "Нужны отдельный AVERS_TEST_POSTGRES и AVERS_WORKPLACE_LOAD=1.";
        }
    }

    private const int BaseId = 1000000;
    private const int Sessions = 50;
    private const int Flats = 200;
    private const int Months = 348;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<int> Seed(AversDbContext db)
    {
        var hash = await db.Users.Where(u => u.Login == "orlov").Select(u => u.PasswordHash).SingleAsync();
        var street = new Street { Id = BaseId, Name = "Нагрузочная" };
        var houses = Enumerable.Range(0, 1000).Select(i => new House
        {
            Id = BaseId + i,
            Street = street,
            Number = (i + 1).ToString(),
            Apartments = Flats
        }).ToArray();
        db.Houses.AddRange(houses);
        for (var i = 0; i < Sessions; i++)
            db.Users.Add(new AppUser
            {
                Id = BaseId + i,
                Login = $"cash{i}",
                PasswordHash = hash,
                DisplayName = $"Кассир {i}",
                Role = UserRole.Dispatcher,
                CanEditAccount = true
            });
        for (var i = 0; i < Flats; i++)
            db.Subscribers.Add(new Subscriber
            {
                Id = BaseId + i,
                House = houses[0],
                Account = $"LOAD-{i}",
                LastName = $"Абонент {i}",
                Apartment = (i + 1).ToString()
            });
        await db.SaveChangesAsync();
        return await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Payments" ("SubscriberId", "Year", "Month", "Tariff", "Amount", "PaidAt", "Revision")
            SELECT s."Id", 1998 + n / 12, 1 + n % 12, 150,
                   CASE WHEN n < 336 THEN 150 END,
                   CASE WHEN n < 336 THEN make_date(1998 + n / 12, 1 + n % 12, 15) END, 0
            FROM "Subscribers" s CROSS JOIN generate_series(0, {Months - 1}) n WHERE s."Id" >= {BaseId}
            """);
    }

    private sealed record Sample(double Ms, int Bytes);

    private enum Route { Snapshot, Full, House, Card }

    private static async Task<Sample> Measure(HttpClient client, int index, int month, Route route, Action<string, double>? stage = null)
    {
        var watch = Stopwatch.StartNew();
        var bytes = 0;
        var id = BaseId + index;
        if (month != 0)
        {
            using var response = await client.PostAsJsonAsync($"/api/subscribers/{id}/payments",
                new RecordPaymentRequest(2026, month, 150m, OperationId: Guid.NewGuid()));
            response.EnsureSuccessStatusCode();
            var receipt = await response.Content.ReadAsByteArrayAsync();
            bytes += receipt.Length;
            Assert.Equal(150m, JsonSerializer.Deserialize<PaymentDto>(receipt, Json)!.Amount);
            stage?.Invoke("payment", watch.Elapsed.TotalMilliseconds);
        }
        if (route is Route.Snapshot or Route.Full)
        {
            var snapshot = await client.GetByteArrayAsync("/api/desktop/snapshot?compact=true");
            stage?.Invoke("snapshot", watch.Elapsed.TotalMilliseconds);
            bytes += snapshot.Length;
            var data = JsonSerializer.Deserialize<AversSnapshot>(snapshot, Json)!.Link();
            Assert.Contains(data.Houses, h => h.Id == BaseId);
            stage?.Invoke("linked", watch.Elapsed.TotalMilliseconds);
        }
        if (month != 0)
        {
            var url = $"/api/houses/{BaseId}/subscribers?subscriberId={id}";
            if (route != Route.Full) url += "&includeSettings=true";
            if (route == Route.Card) url += "&selectedOnly=true";
            var body = await client.GetByteArrayAsync(url);
            bytes += body.Length;
            var house = JsonSerializer.Deserialize<HouseSubscribers>(body, Json)!;
            if (route != Route.Full) Assert.NotNull(house.PaymentConfirmFrom);
            Assert.Equal(route == Route.Card ? 1 : Flats, house.Subscribers.Count);
            var selected = house.Link(new House { Id = BaseId }).Single(s => s.Id == id);
            Assert.Equal(Months, selected.Payments.Count);
            Assert.Equal(150m, selected.Payments.Single(p => p.Year == 2026 && p.Month == month).Amount);
        }
        return new(watch.Elapsed.TotalMilliseconds, bytes);
    }

    [LoadFact]
    public async Task ColdStart_FirstRequests()
    {
        await using var app = new AversApp { UseConnectionPool = true };
        Assert.Equal(Flats * Months, await app.WithDbAsync(Seed));
        var count = Environment.GetEnvironmentVariable("AVERS_COLD_SINGLE") == "1" ? 1 : Sessions;
        var users = await Task.WhenAll(Enumerable.Range(0, count).Select(i => app.LoginAsync($"cash{i}")));
        try
        {
            var full = Environment.GetEnvironmentVariable("AVERS_COLD_FULL") == "1";
            var route = full ? Route.Full : Route.Snapshot;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var wave = new Stopwatch();
            var calls = users.Select(async (client, i) =>
            {
                await start.Task;
                var elapsed = new Dictionary<string, double> { ["queue"] = wave.Elapsed.TotalMilliseconds };
                var sample = await Measure(client, i, full ? 1 : 0, route, (name, ms) => elapsed[name] = ms);
                elapsed["bytes"] = sample.Bytes;
                elapsed["total"] = sample.Ms;
                return elapsed;
            }).ToArray();
            wave.Start();
            start.SetResult();
            var results = await Task.WhenAll(calls);
            foreach (var stage in results[0].Keys)
            {
                var times = results.Select(r => r[stage]).Order().ToArray();
                output.WriteLine($"COLD n={count} route={route} step={stage} p50={times[(count - 1) / 2]:F1} p95={times[(int)Math.Ceiling(count * .95) - 1]:F1} max={times[^1]:F1}");
            }
            Assert.Equal(full ? count : 0, await app.WithDbAsync(db => db.PaymentOperations.CountAsync(o => o.SubscriberId >= BaseId)));
            Assert.Equal(full ? count : 0, await app.WithDbAsync(db => db.Payments.CountAsync(p =>
                p.SubscriberId >= BaseId && p.Year == 2026 && p.Amount != null)));
        }
        finally { foreach (var user in users) user.Dispose(); }
    }

    [LoadFact]
    public async Task Cashiers_SnapshotAndPayment()
    {
        await using var app = new AversApp { UseConnectionPool = true };
        Assert.Equal(Flats * Months, await app.WithDbAsync(Seed));
        var users = await Task.WhenAll(Enumerable.Range(0, Sessions).Select(i => app.LoginAsync($"cash{i}")));
        try
        {
            // Прогрев модели, сериализации и обоих маршрутов до начала замеров.
            await Measure(users[0], 0, 11, Route.Full);
            await Measure(users[0], 0, 12, Route.Card);
            var expected = 2;
            foreach (var parallel in new[] { 1, Sessions })
            {
                var samples = new Dictionary<Route, List<Sample>>();
                async Task Batch(Route route, int month)
                {
                    if (!samples.TryGetValue(route, out var list)) samples[route] = list = [];
                    var n = parallel == 1 ? 20 : Sessions;
                    for (var i = 0; i < n; i += parallel)
                    {
                        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var calls = Enumerable.Range(i, parallel).Select(async j =>
                        {
                            await start.Task;
                            return await Measure(users[j % parallel], j, month, route);
                        }).ToArray();
                        start.SetResult();
                        list.AddRange(await Task.WhenAll(calls));
                    }
                    if (month != 0) expected += n;
                }
                if (parallel == Sessions)
                {
                    await Batch(Route.Full, 10);
                    samples.Clear();
                }
                var first = parallel == 1 ? 1 : 4;
                await Batch(Route.Snapshot, 0);
                await Batch(Route.Full, first);
                await Batch(Route.House, first + 1);
                await Batch(Route.Card, first + 2);
                if (parallel == Sessions)
                {
                    await Batch(Route.Card, 7);
                    await Batch(Route.House, 8);
                    await Batch(Route.Full, 9);
                }
                foreach (var (name, batch) in samples)
                {
                    var ms = batch.Select(s => s.Ms).Order().ToArray();
                    double Percentile(double p) => ms[(int)Math.Ceiling(p * ms.Length) - 1];
                    output.WriteLine($"LOAD sessions={parallel} path={name} n={ms.Length} p50={Percentile(.50):F1} p95={Percentile(.95):F1} bytes={batch.Average(s => s.Bytes):F0}");
                }
            }
            var paid = await app.WithDbAsync(db => db.Payments.CountAsync(p =>
                p.SubscriberId >= BaseId && p.Year == 2026 && p.Amount == 150m));
            Assert.Equal(expected, paid);
            Assert.Equal(expected, await app.WithDbAsync(db => db.PaymentOperations.CountAsync(o => o.SubscriberId >= BaseId)));
        }
        finally { foreach (var user in users) user.Dispose(); }
    }
}
