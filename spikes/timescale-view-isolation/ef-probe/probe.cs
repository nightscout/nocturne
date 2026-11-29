#:package Npgsql.EntityFrameworkCore.PostgreSQL@10.0.3
// Run from outside the repo: its central package management rejects the version above.
#:property PublishAot=false

// Does EF Core, configured as nocturne configures it (unqualified table name, tenant GUC written on
// every connection open), work unchanged when nocturne_app's search_path puts tenant_views ahead of
// public? Run: dotnet run probe.cs -- "<connection string as nocturne_app>" <tenant uuid> <other tenant uuid>
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

var (cs, tenant, other) = (args[0], Guid.Parse(args[1]), Guid.Parse(args[2]));
var sqlLog = new List<string>();

async Task Step(string name, Func<Probe, Task<string>> body)
{
    await using var db = new Probe(cs, tenant, sqlLog);
    var sw = Stopwatch.StartNew();
    try { Console.WriteLine($"{name}: {await body(db)} ({sw.ElapsedMilliseconds} ms)"); }
    catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg) { Console.WriteLine($"{name}: {pg.SqlState} {pg.MessageText} ({sw.ElapsedMilliseconds} ms)"); }
    catch (PostgresException pg) { Console.WriteLine($"{name}: {pg.SqlState} {pg.MessageText} ({sw.ElapsedMilliseconds} ms)"); }
}

var batch = Enumerable.Range(1, 100).Select(i => new Reading
{
    Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = DateTime.UtcNow.AddMinutes(5 * i), Mgdl = 100 + i, DataSource = "ef-probe",
}).ToList();
var old = DateTime.UtcNow.AddDays(-100);

await Step("relation EF resolves", async db => string.Join(",", await db.Database.SqlQueryRaw<string>(
    "SELECT 'search_path=' || current_setting('search_path') || ' sensor_glucose=' || to_regclass('sensor_glucose')::text AS \"Value\"").ToListAsync()));
await Step("count own rows", async db => (await db.Readings.CountAsync()).ToString());
await Step("count other tenant rows (filter off)", async db => (await db.Readings.IgnoreQueryFilters().CountAsync(r => r.TenantId == other)).ToString());
await Step("AddRange 100 + SaveChanges (INSERT ... RETURNING sys_created_at)", async db =>
{
    db.Readings.AddRange(batch);
    var n = await db.SaveChangesAsync();
    return $"{n} saved, sys_created_at filled: {batch.All(b => b.SysCreatedAt > DateTime.MinValue)}";
});
await Step("tracked update of one", async db =>
{
    var r = await db.Readings.SingleAsync(x => x.Id == batch[0].Id);
    r.Mgdl = 42;
    return $"{await db.SaveChangesAsync()} updated";
});
await Step("ExecuteUpdate soft delete of an old (compressed) day", async db =>
    (await db.Readings.Where(r => r.Timestamp >= old && r.Timestamp < old.AddDays(1))
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, DateTime.UtcNow))).ToString());
await Step("ExecuteUpdate restore it", async db =>
    (await db.Readings.Where(r => r.Timestamp >= old && r.Timestamp < old.AddDays(1))
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, (DateTime?)null))).ToString());
await Step("FromSql raw unqualified SELECT", async db =>
    (await db.Readings.FromSql($"SELECT * FROM sensor_glucose WHERE \"timestamp\" > now() - interval '1 day'").CountAsync()).ToString());
await Step("insert a row for another tenant", async db =>
{
    db.Readings.Add(new Reading { Id = Guid.CreateVersion7(), TenantId = other, Timestamp = DateTime.UtcNow, Mgdl = 1 });
    return $"{await db.SaveChangesAsync()} saved";
});
await Step("ExecuteDelete of the batch", async db =>
{
    var ids = batch.Select(b => b.Id).ToList();
    return (await db.Readings.Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync()).ToString();
});
await Step("ExecuteDelete targeting other tenant", async db =>
    (await db.Readings.IgnoreQueryFilters().Where(r => r.TenantId == other).ExecuteDeleteAsync()).ToString());

Console.WriteLine("-- SQL EF sent (first line of each distinct statement):");
foreach (var s in sqlLog.Select(s => s.Split('\n')[0].Trim()).Distinct().Take(14)) Console.WriteLine("   " + s);

sealed class Reading
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public DateTime Timestamp { get; set; }
    public double Mgdl { get; set; }
    public string? DataSource { get; set; }
    public DateTime? DeletedAt { get; set; }
    public DateTime SysCreatedAt { get; set; }
}

sealed class Probe(string cs, Guid tenant, List<string> sqlLog) : DbContext
{
    public DbSet<Reading> Readings => Set<Reading>();

    protected override void OnConfiguring(DbContextOptionsBuilder b) => b
        .UseNpgsql(cs)
        .AddInterceptors(new TenantGuc(tenant))
        .LogTo(m => { var i = m.IndexOf("SELECT", StringComparison.Ordinal); if (m.Contains("Executed DbCommand")) sqlLog.Add(m[(m.IndexOf(']', m.IndexOf("CommandTimeout", StringComparison.Ordinal)) + 1)..].Trim()); },
            [DbLoggerCategory.Database.Command.Name]);

    protected override void OnModelCreating(ModelBuilder m) => m.Entity<Reading>(e =>
    {
        e.ToTable("sensor_glucose");
        e.HasQueryFilter(r => r.TenantId == tenant); // nocturne's tenant query filter
        e.HasKey(r => r.Id);
        e.Property(r => r.Id).HasColumnName("id");
        e.Property(r => r.TenantId).HasColumnName("tenant_id");
        e.Property(r => r.Timestamp).HasColumnName("timestamp");
        e.Property(r => r.Mgdl).HasColumnName("mgdl");
        e.Property(r => r.DataSource).HasColumnName("data_source");
        e.Property(r => r.DeletedAt).HasColumnName("deleted_at");
        e.Property(r => r.SysCreatedAt).HasColumnName("sys_created_at").HasDefaultValueSql("CURRENT_TIMESTAMP").ValueGeneratedOnAdd();
    });
}

sealed class TenantGuc(Guid tenant) : DbConnectionInterceptor
{
    public override async Task ConnectionOpenedAsync(DbConnection c, ConnectionEndEventData e, CancellationToken ct = default)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT set_config('app.current_tenant_id', '{tenant}', false)";
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
