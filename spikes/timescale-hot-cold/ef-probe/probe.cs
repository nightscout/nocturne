#:package Npgsql.EntityFrameworkCore.PostgreSQL@10.0.3
#:property PublishAot=false
// Run from outside the repo (its central package management rejects the version above):
//   dotnet run probe.cs -- "<cs as nocturne_app>" <tenant> <other tenant> view|ref|split
// view : entity mapped to unqualified "sensor_glucose" -> tenant_views.sensor_glucose (hot ∪ cold, INSTEAD OF trigger)
// ref  : entity mapped to ref.sensor_glucose (today's single table, RLS) for the baseline
// split: ToTable("sensor_glucose", "public").ToView("sensor_glucose"): writes to hot, reads the union;
//        prints the SQL EF emits for each write shape
// Every write step runs in a transaction that is rolled back, so the modes see the same data.
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

var (cs, tenant, other, mode) = (args[0], Guid.Parse(args[1]), Guid.Parse(args[2]), args[3]);
var sqlLog = new List<string>();

async Task Step(string name, Func<Probe, Task<string>> body, bool rollback = true)
{
    await using var db = new Probe(cs, tenant, sqlLog, mode);
    await using var tx = rollback ? await db.Database.BeginTransactionAsync() : null;
    sqlLog.Clear();
    var sw = Stopwatch.StartNew();
    string result;
    try { result = await body(db); }
    catch (DbUpdateConcurrencyException ex) { result = $"DbUpdateConcurrencyException: {ex.Message.Split('.')[0]}"; }
    catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg) { result = $"{pg.SqlState} {pg.MessageText}"; }
    catch (PostgresException pg) { result = $"{pg.SqlState} {pg.MessageText}"; }
    catch (InvalidOperationException ex) { result = $"InvalidOperationException: {ex.Message.Split('\n')[0]}"; }
    var ms = sw.ElapsedMilliseconds;
    Console.WriteLine($"{name}: {result} ({ms} ms)");
    if (mode == "split")
        foreach (var s in sqlLog.Where(s => !s.StartsWith("SELECT set_config")).Select(s => s.Replace("\n", " ").Replace("\r", "")).Distinct().Take(3))
            Console.WriteLine("    sql: " + (s.Length > 160 ? s[..160] + "..." : s));
}

var now = DateTime.UtcNow;
Reading Old(Probe db, int daysAgo) => db.Readings.AsNoTracking().Where(r => r.Timestamp < now.AddDays(-daysAgo)).OrderByDescending(r => r.Timestamp).First();
var oldDay = now.AddDays(-100).Date;

await Step("count own rows", async db => (await db.Readings.CountAsync()).ToString(), rollback: false);
await Step("AddRange 500 + SaveChanges (INSERT ... RETURNING sys_created_at)", async db =>
{
    var batch = Enumerable.Range(1, 500).Select(i => new Reading
    {
        Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = now.AddSeconds(-i * 7), Mgdl = 100 + i % 50, DataSource = "ef-probe",
    }).ToList();
    db.Readings.AddRange(batch);
    var n = await db.SaveChangesAsync();
    return $"{n} saved, sys_created_at filled: {batch.All(b => b.SysCreatedAt > DateTime.MinValue)}";
});
await Step("tracked update of a hot row", async db =>
{
    var r = await db.Readings.Where(x => x.Timestamp > now.AddDays(-2)).OrderBy(x => x.Timestamp).FirstAsync();
    r.Mgdl += 1;
    return $"{await db.SaveChangesAsync()} updated";
});
await Step("tracked update of a cold row (100 days old)", async db =>
{
    var r = await db.Readings.Where(x => x.Timestamp < now.AddDays(-100)).OrderByDescending(x => x.Timestamp).FirstAsync();
    r.Mgdl += 1;
    return $"{await db.SaveChangesAsync()} updated";
});
await Step("tracked update moving a cold row's timestamp by 1 h", async db =>
{
    var r = await db.Readings.Where(x => x.Timestamp < now.AddDays(-100)).OrderByDescending(x => x.Timestamp).FirstAsync();
    r.Timestamp = r.Timestamp.AddHours(1);
    var n = await db.SaveChangesAsync();
    var visible = await db.Readings.CountAsync(x => x.Id == r.Id && x.Timestamp == r.Timestamp);
    return $"{n} updated, visible at new time: {visible}";
});
await Step("tracked delete of a cold row", async db =>
{
    var r = await db.Readings.Where(x => x.Timestamp < now.AddDays(-120)).OrderByDescending(x => x.Timestamp).FirstAsync();
    db.Readings.Remove(r);
    return $"{await db.SaveChangesAsync()} deleted";
});
await Step("stale update (row does not exist)", async db =>
{
    var ghost = new Reading { Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = now.AddDays(-100), Mgdl = 1 };
    db.Readings.Attach(ghost);
    db.Entry(ghost).Property(x => x.Mgdl).IsModified = true;
    return $"{await db.SaveChangesAsync()} updated";
});
await Step("ExecuteUpdate soft delete of one cold day", async db =>
    (await db.Readings.Where(r => r.Timestamp >= oldDay && r.Timestamp < oldDay.AddDays(1))
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, now))).ToString());
await Step("ExecuteUpdate soft delete of one hot day", async db =>
    (await db.Readings.Where(r => r.Timestamp >= now.AddDays(-3) && r.Timestamp < now.AddDays(-2))
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, now))).ToString());
await Step("ExecuteUpdate 2 days straddling the hot/cold boundary", async db =>
    (await db.Readings.Where(r => r.Timestamp >= now.AddDays(-21) && r.Timestamp < now.AddDays(-19))
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsSecondaryStream, true))).ToString());
await Step("ExecuteUpdate 200 cold rows by id list (no time hint)", async db =>
{
    var ids = await db.Readings.AsNoTracking().Where(r => r.Timestamp >= oldDay.AddDays(-20) && r.Timestamp < oldDay.AddDays(-19))
        .OrderBy(r => r.Timestamp).Take(200).Select(r => r.Id).ToListAsync();
    return (await db.Readings.Where(r => ids.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsSecondaryStream, true))).ToString();
});
await Step("ExecuteDelete 200 cold rows by id list", async db =>
{
    var ids = await db.Readings.AsNoTracking().Where(r => r.Timestamp >= oldDay.AddDays(-30) && r.Timestamp < oldDay.AddDays(-29))
        .OrderBy(r => r.Timestamp).Take(200).Select(r => r.Id).ToListAsync();
    return (await db.Readings.Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync()).ToString();
});
await Step("ExecuteUpdate soft delete of the whole source (all history)", async db =>
{
    var src = await db.Readings.Select(r => r.DataSource).FirstAsync(s => s != "ef-probe");
    return (await db.Readings.Where(r => r.DataSource == src).ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, now))).ToString();
});
await Step("insert a row for another tenant", async db =>
{
    db.Readings.Add(new Reading { Id = Guid.CreateVersion7(), TenantId = other, Timestamp = now, Mgdl = 1 });
    return $"{await db.SaveChangesAsync()} saved";
});
await Step("ExecuteUpdate other tenant's rows (filter off)", async db =>
    (await db.Readings.IgnoreQueryFilters().Where(r => r.TenantId == other).ExecuteUpdateAsync(s => s.SetProperty(r => r.Mgdl, 1))).ToString());

sealed class Reading
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public DateTime Timestamp { get; set; }
    public double Mgdl { get; set; }
    public string? DataSource { get; set; }
    public DateTime? DeletedAt { get; set; }
    public bool IsSecondaryStream { get; set; }
    public DateTime SysCreatedAt { get; set; }
}

sealed class Probe(string cs, Guid tenant, List<string> sqlLog, string mode) : DbContext
{
    public DbSet<Reading> Readings => Set<Reading>();

    protected override void OnConfiguring(DbContextOptionsBuilder b) => b
        .UseNpgsql(cs, o => o.CommandTimeout(900))
        .AddInterceptors(new TenantGuc(tenant))
        .LogTo(m => { if (m.Contains("Executed DbCommand")) sqlLog.Add(m[(m.IndexOf(']', m.IndexOf("CommandTimeout", StringComparison.Ordinal)) + 1)..].Trim()); },
            [DbLoggerCategory.Database.Command.Name]);

    protected override void OnModelCreating(ModelBuilder m) => m.Entity<Reading>(e =>
    {
        switch (mode)
        {
            case "ref": e.ToTable("sensor_glucose", "ref"); break;
            case "split": e.ToTable("sensor_glucose", "public").ToView("sensor_glucose"); break;
            default: e.ToTable("sensor_glucose"); break;
        }
        e.HasQueryFilter(r => r.TenantId == tenant);
        e.HasKey(r => r.Id);
        e.Property(r => r.Id).HasColumnName("id");
        e.Property(r => r.TenantId).HasColumnName("tenant_id");
        e.Property(r => r.Timestamp).HasColumnName("timestamp");
        e.Property(r => r.Mgdl).HasColumnName("mgdl");
        e.Property(r => r.DataSource).HasColumnName("data_source");
        e.Property(r => r.DeletedAt).HasColumnName("deleted_at");
        e.Property(r => r.IsSecondaryStream).HasColumnName("is_secondary_stream");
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
