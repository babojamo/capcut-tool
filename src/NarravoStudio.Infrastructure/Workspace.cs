using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;


using NarravoStudio.Application;
using NarravoStudio.Domain;


using System.Text.Json;

namespace NarravoStudio.Infrastructure;

public sealed class Workspace : IStore
{
    readonly string data;
    public string Root { get; }
    readonly DbContextOptions<StudioDb> database;

    public Workspace(string data, string root)
    {
        this.data = Path.GetFullPath(data);
        Root = Path.GetFullPath(root);
        Artifacts.SafePath(this.data);
        Artifacts.SafePath(Root);
        database = new DbContextOptionsBuilder<StudioDb>().UseSqlite(new SqliteConnectionStringBuilder
        {
            DataSource = Artifacts.Under(this.data, "studio.db"), ForeignKeys = true, DefaultTimeout = 10
        }.ToString()).Options;
    }

    public string ProjectPath(Guid id) => Artifacts.Under(Root, $"Projects/{id:N}");

    public IDisposable Lock()
    {
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Root);
        FileStream? databaseLease = null;
        try
        {
            databaseLease = new FileStream(Artifacts.Under(data, ".database-worker"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var mediaLease = new FileStream(Artifacts.Under(Root, ".worker"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new WorkerLease(databaseLease, mediaLease);
        }
        catch (IOException)
        {
            databaseLease?.Dispose();
            throw new StudioException(Failure.Busy, "Another Narravo window or CLI job holds this database or workspace. Try again when it finishes.");
        }
        catch
        {
            databaseLease?.Dispose();
            throw;
        }
    }

    sealed record WorkerLease(FileStream Data, FileStream Media) : IDisposable
    {
        public void Dispose()
        {
            Media.Dispose();
            Data.Dispose();
        }
    }
    public async Task InitializeAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Root);
        using var lease = Lock();
        await using var db = new StudioDb(database);
        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
    }

    public async Task<Project[]> ProjectsAsync(CancellationToken ct)
    {
        await using var db = new StudioDb(database);
        return (await db.Projects.OrderByDescending(r => r.Updated).Select(r => r.Json).ToArrayAsync(ct))
            .Select(Read<Project>).ToArray();
    }

    public async Task<Job[]> JobsAsync(CancellationToken ct)
    {
        await using var db = new StudioDb(database);
        return (await db.Jobs.OrderByDescending(r => r.Updated).Select(r => r.Json).ToArrayAsync(ct))
            .Select(Read<Job>).ToArray();
    }

    public async Task<UsageEntry[]> UsageAsync(CancellationToken ct)
    {
        await using var db = new StudioDb(database);
        return (await db.Usage.OrderByDescending(r => r.At).Select(r => r.Json).ToArrayAsync(ct))
            .Select(Read<UsageEntry>).ToArray();
    }

    public async Task SaveAsync(Project project, CancellationToken ct)
    {
        await using var db = new StudioDb(database);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO Projects (Id, Updated, Json) VALUES ({project.Id}, {project.UpdatedUtc.UtcTicks}, {Serialize(project)})
            ON CONFLICT(Id) DO UPDATE SET Updated=excluded.Updated, Json=excluded.Json
            """, ct);
    }

    public async Task SaveAsync(Job job, CancellationToken ct)
    {
        await using var db = new StudioDb(database);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO Jobs (Id, ProjectId, Status, Updated, Json)
            VALUES ({job.Id}, {job.ProjectId}, {(int)job.Status}, {job.UpdatedUtc.UtcTicks}, {Serialize(job)})
            ON CONFLICT(Id) DO UPDATE SET Status=excluded.Status, Updated=excluded.Updated, Json=excluded.Json
            """, ct);
    }

    public async Task ReorderQueuedJobAsync(Guid jobId, int direction, CancellationToken ct)
    {
        if (direction is not (-1 or 1)) throw new StudioException(Failure.InvalidInput, "Queue movement must be one position.");
        using var lease = Lock();
        var jobs = await JobsAsync(ct);
        var queued = jobs.Where(j => j.Status == JobStatus.Queued).ToArray();
        var index = Array.FindIndex(queued, j => j.Id == jobId);
        var other = index + direction;
        if (index < 0 || other < 0 || other >= queued.Length)
            throw new StudioException(Failure.InvalidInput, "Select a queued job with another queued item in that direction.");
        var selected = queued[index];
        var neighbor = queued[other];
        if (selected.UpdatedUtc == neighbor.UpdatedUtc)
            throw new StudioException(Failure.Busy, "Queued jobs have identical order timestamps. Refresh the queue and retry.");
        await SaveAsync(selected with { UpdatedUtc = neighbor.UpdatedUtc }, ct);
        await SaveAsync(neighbor with { UpdatedUtc = selected.UpdatedUtc }, ct);
    }

    public async Task SaveAsync(UsageEntry usage, CancellationToken ct)
    {
        await using var db = new StudioDb(database);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO Usage (Id, JobId, Provider, At, Json)
            VALUES ({usage.Id}, {usage.Call.JobId}, {usage.Call.Provider}, {usage.At.UtcTicks}, {Serialize(usage)})
            ON CONFLICT(Id) DO UPDATE SET Json=excluded.Json
            """, ct);
    }

    public async Task DeleteAsync(Guid projectId, CancellationToken ct)
    {
        using var lease = Lock();
        var directory = ProjectPath(projectId);
        if (Directory.Exists(directory)) ValidateTree(directory);
        await using var db = new StudioDb(database);
        // Keep the spending ledger after deleting media so usage caps cannot be reset by deletion.
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        await db.Projects.Where(p => p.Id == projectId).ExecuteDeleteAsync(ct);
    }

    static void ValidateTree(string directory)
    {
        Artifacts.SafePath(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new StudioException(Failure.InvalidInput, "Remove the reparse point manually before deleting this project.");
            if (Directory.Exists(entry)) ValidateTree(entry);
        }
    }

    static string Serialize<T>(T item) => JsonSerializer.Serialize(item, Artifacts.Json);
    static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Artifacts.Json) ?? throw new JsonException();
}

public sealed class StudioDb(DbContextOptions<StudioDb> options) : DbContext(options)
{
    public DbSet<ProjectRow> Projects => Set<ProjectRow>();
    public DbSet<JobRow> Jobs => Set<JobRow>();
    public DbSet<UsageRow> Usage => Set<UsageRow>();

    protected override void OnModelCreating(ModelBuilder model) => Configure(model);

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<ProjectRow>().ToTable("Projects").HasIndex(x => x.Updated);
        model.Entity<JobRow>().ToTable("Jobs").HasIndex(x => new { x.Status, x.Updated });
        model.Entity<JobRow>().HasOne<ProjectRow>().WithMany().HasForeignKey(x => x.ProjectId);
        model.Entity<UsageRow>().ToTable("Usage").HasIndex(x => new { x.Provider, x.At });
        model.Entity<UsageRow>().HasIndex(x => x.JobId);
    }
}

public sealed record ProjectRow(Guid Id, long Updated, string Json);
public sealed record JobRow(Guid Id, Guid ProjectId, int Status, long Updated, string Json);
public sealed record UsageRow(Guid Id, Guid JobId, string Provider, long At, string Json);




