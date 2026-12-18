using EventPass.Core;
using EventPass.Core.Entities;
using EventPass.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EventPass.Tests;

public sealed class ControlledTime : TimeProvider
{
    private DateTimeOffset _now;
    public ControlledTime(DateTimeOffset now) => _now = now;
    public void Set(DateTimeOffset now) => _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
}

/// <summary>A temporary SQLite file database per test class (IClassFixture), deleted on dispose.</summary>
public sealed class DbFixture : IAsyncLifetime
{
    public static readonly DateTimeOffset T0 = new(2030, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"eventpass-test-{Guid.NewGuid():N}.db");
    public ControlledTime Time { get; } = new(T0);
    public IDbContextFactory<EventPassDbContext> Factory { get; private set; } = default!;
    public TicketingService Service { get; private set; } = default!;

    public async Task InitializeAsync()
    {
        // Default Timeout = SQLite busy timeout in seconds: writers wait for the lock instead of failing with SQLITE_BUSY.
        var cs = new SqliteConnectionStringBuilder { DataSource = _path, DefaultTimeout = 30, Pooling = false }.ToString();
        var services = new ServiceCollection_();
        Factory = services.Build(cs);
        await EventPassDbContext.InitializeAsync(Factory);
        Service = new TicketingService(Factory, Time);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(f)) File.Delete(f);
        return Task.CompletedTask;
    }

    /// <summary>Creates an event (default: ends 2 h after T0) with one ticket type; returns (eventId, typeId).</summary>
    public async Task<(int EventId, int TypeId)> SeedAsync(int capacity, TimeSpan? endsAfterT0 = null)
    {
        await using var db = await Factory.CreateDbContextAsync();
        var ev = new Event
        {
            Name = "E" + Guid.NewGuid().ToString("N")[..6], IsPublished = true, // stage 2C: only published, running events can be bought

            StartsAtUtc = T0.UtcDateTime, EndsAtUtc = T0.UtcDateTime + (endsAfterT0 ?? TimeSpan.FromHours(2))
        };
        ev.TicketTypes.Add(new TicketType { Name = "GA", Capacity = capacity });
        db.Events.Add(ev);
        await db.SaveChangesAsync();
        return (ev.Id, ev.TicketTypes[0].Id);
    }

    public async Task<int> SoldAsync(int typeId)
    {
        await using var db = await Factory.CreateDbContextAsync();
        return await db.TicketTypes.AsNoTracking().Where(t => t.Id == typeId).Select(t => t.Sold).SingleAsync();
    }

    public async Task<int> TicketCountAsync(int typeId)
    {
        await using var db = await Factory.CreateDbContextAsync();
        return await db.Tickets.CountAsync(t => t.TicketTypeId == typeId);
    }
}

internal sealed class ServiceCollection_
{
    public IDbContextFactory<EventPassDbContext> Build(string cs)
    {
        var opts = new DbContextOptionsBuilder<EventPassDbContext>().UseSqlite(cs).Options;
        return new SimpleFactory(opts);
    }

    private sealed class SimpleFactory(DbContextOptions<EventPassDbContext> o) : IDbContextFactory<EventPassDbContext>
    {
        public EventPassDbContext CreateDbContext() => new(o);
    }
}
