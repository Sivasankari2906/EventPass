using EventPass.Core.Entities;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace EventPass.Core;

public class EventPassDbContext : IdentityDbContext<AppUser>
{
    public EventPassDbContext(DbContextOptions<EventPassDbContext> options) : base(options) { }

    public DbSet<Event> Events => Set<Event>();
    public DbSet<TicketType> TicketTypes => Set<TicketType>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Ticket> Tickets => Set<Ticket>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<AppUser>(u => u.HasIndex(x => x.OrganiserId));
        b.Entity<Event>(e =>
        {
            e.HasIndex(x => x.Slug).IsUnique();
            e.HasIndex(x => x.OrganiserId);
            e.Property(x => x.Slug).HasMaxLength(100);
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Venue).HasMaxLength(200);
            e.Property(x => x.Description).HasMaxLength(4000);
            e.Property(x => x.TimeZoneId).HasMaxLength(64);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.OrganiserId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<Order>(o =>
        {
            o.Property(x => x.UserId).HasMaxLength(450);
            o.Property(x => x.IdempotencyKey).HasMaxLength(36);
            o.Property(x => x.PaymentMethod).HasMaxLength(16);
            o.Property(x => x.Total).HasPrecision(10, 2);
            o.HasIndex(x => x.UserId);
            // NULLs are distinct in SQLite, so stage-1 orders (no user/key) never collide.
            o.HasIndex(x => new { x.UserId, x.IdempotencyKey, x.TicketTypeId }).IsUnique();
            o.HasOne(x => x.TicketType).WithMany().HasForeignKey(x => x.TicketTypeId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<AppUser>().Property(x => x.FirstName).HasMaxLength(50);
        b.Entity<Ticket>(t =>
        {
            t.HasOne(x => x.Order).WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);
            t.HasIndex(x => x.PublicId).IsUnique();
            t.Property(x => x.PublicId).HasMaxLength(22).IsRequired();
            t.HasOne(x => x.Event).WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
            t.HasOne(x => x.TicketType).WithMany().HasForeignKey(x => x.TicketTypeId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<TicketType>(t =>
        {
            t.HasOne(x => x.Event).WithMany(e => e.TicketTypes).HasForeignKey(x => x.EventId);
            t.Property(x => x.Price).HasPrecision(10, 2);
            t.ToTable(tb => tb.HasCheckConstraint("CK_TicketType_Sold", "Sold >= 0 AND Sold <= Capacity"));
        });
    }

    /// <summary>
    /// Applies the EF Core migrations (creates the schema on a fresh database) and switches SQLite to WAL
    /// (readers do not block the writer). WAL is stored in the database file, so it is set once, on one connection,
    /// and only when the file is not in WAL mode yet. Callers decide WHEN this runs (see Program.cs: Development and
    /// tests always, other environments only with EventPass__AutoMigrate=true).
    /// </summary>
    public static async Task InitializeAsync(IDbContextFactory<EventPassDbContext> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        try
        {
            await using var read = conn.CreateCommand();
            read.CommandText = "PRAGMA journal_mode;";
            var mode = (string?)await read.ExecuteScalarAsync();
            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                await using var set = conn.CreateCommand();
                set.CommandText = "PRAGMA journal_mode=WAL;";
                await set.ExecuteNonQueryAsync();
            }
        }
        finally { await conn.CloseAsync(); }
    }

    /// <summary>True when the database file exists and has no migration left to apply (read-only check, creates nothing).</summary>
    public static async Task<(bool FileExists, int Pending)> MigrationStateAsync(IDbContextFactory<EventPassDbContext> factory, string dbPath)
    {
        if (!File.Exists(dbPath)) return (false, -1);
        await using var db = await factory.CreateDbContextAsync();
        return (true, (await db.Database.GetPendingMigrationsAsync()).Count());
    }
}

/// <summary>Used only by "dotnet ef" (design time). The connection string is never opened by "migrations add".</summary>
public sealed class EventPassDesignTimeFactory : Microsoft.EntityFrameworkCore.Design.IDesignTimeDbContextFactory<EventPassDbContext>
{
    public EventPassDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<EventPassDbContext>().UseSqlite("Data Source=design-time-never-opened.db").Options);
}
