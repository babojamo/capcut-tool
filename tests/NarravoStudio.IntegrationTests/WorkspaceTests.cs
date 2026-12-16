using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NarravoStudio.Application;
using NarravoStudio.Domain;
using NarravoStudio.Infrastructure;
using Xunit;

namespace NarravoStudio.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class WorkspaceTests
{
    [Fact]
    public async Task ReopenRecoversInterruptedJobAndPreservesUsageAfterDelete()
    {
        using var fixture = new WorkspaceFixture();
        var store = fixture.Open();
        await store.InitializeAsync(default);
        var source = Path.Combine(fixture.Root, "user-original.mp4");
        await File.WriteAllTextAsync(source, "external original");
        var id = Guid.NewGuid();
        var projectDir = store.ProjectPath(id);
        Directory.CreateDirectory(projectDir);
        await File.WriteAllTextAsync(Path.Combine(projectDir, "original.mp4"), "workspace copy");
        var project = new Project(id, "Fixture", "original.mp4", "original.mp4", "hash",
            new MediaInfo(60000, 320, 180, false, 0, "30/1", "h264", null, 60000, 0, false), DateTimeOffset.UtcNow);
        await store.SaveAsync(project, default);
        var job = new Job(Guid.NewGuid(), id, new GenerationOptions(), false, JobStatus.Running, Stage.Voice, DateTimeOffset.UtcNow);
        await store.SaveAsync(job, default);
        await store.SaveAsync(new UsageEntry(Guid.NewGuid(), new CloudUse(job.Id, "tts", "Gemini", "fixture", "test-tts", 10, 20, "tts"),
            DateTimeOffset.UtcNow, .1m, null, "reserved", null), default);

        using (store.Lock())
            Assert.Equal(Failure.Busy, Assert.Throws<StudioException>(() => fixture.Open().Lock()).Code);
        var reopened = fixture.Open();
        var studio = new Studio(reopened, null!, null!, new StudioSettings());
        await studio.InitializeAsync(default);
        Assert.Equal(project.Id, Assert.Single(await reopened.ProjectsAsync(default)).Id);
        var resumed = Assert.Single(await reopened.JobsAsync(default));
        Assert.Equal(JobStatus.Paused, resumed.Status);
        Assert.Equal(Stage.Voice, resumed.Stage);
        var paused = await studio.RunAsync(job.Id, false, null, default, () => true);
        Assert.Equal(JobStatus.Paused, paused.Status);
        Assert.Equal(Stage.Voice, paused.Stage);
        Assert.Equal("unknown", Assert.Single(await reopened.UsageAsync(default)).Outcome);

        await reopened.DeleteAsync(id, default);
        Assert.False(Directory.Exists(projectDir));
        Assert.Empty(await reopened.ProjectsAsync(default));
        Assert.Empty(await reopened.JobsAsync(default));
        Assert.Equal(.1m, Assert.Single(await reopened.UsageAsync(default)).Reserved);
        Assert.Equal("external original", await File.ReadAllTextAsync(source));
    }

    [Fact]
    public async Task DpapiCredentialIsProfileBoundAndStoredEncrypted()
    {
        using var fixture = new WorkspaceFixture();
        var secrets = new WindowsSecrets(fixture.Root);
        const string key = "fixture-sample-secret";
        Assert.Null(await secrets.ReadAsync("Gemini", "a", default));
        await secrets.SaveAsync("Gemini", "a", key, default);
        Assert.Equal(key, (await secrets.ReadAsync("Gemini", "a", default))!.Value);
        Assert.Null(await secrets.ReadAsync("Gemini", "b", default));
        var path = Assert.Single(Directory.EnumerateFiles(Path.Combine(fixture.Root, "secrets")));
        Assert.DoesNotContain(key, await File.ReadAllTextAsync(path));
        await secrets.SaveAsync("Gemini", "a", null, default);
        Assert.Null(await secrets.ReadAsync("Gemini", "a", default));
    }

    sealed class WorkspaceFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "NarravoDb-" + Guid.NewGuid().ToString("N"));
        public Workspace Open() => new(Path.Combine(Root, "data"), Path.Combine(Root, "workspace"));
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }
}


