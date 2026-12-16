using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NarravoStudio.Domain;
using NarravoStudio.Infrastructure;
using Xunit;

namespace NarravoStudio.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class QueueOrderingTests
{
    [Fact]
    public async Task QueuedJobsCanBeMovedPersistentlyWithoutChangingStatus()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoQueueOrder-" + Guid.NewGuid().ToString("N"));
        var store = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
        try
        {
            await store.InitializeAsync(default);
            var project = new Project(Guid.NewGuid(), "Queue", "source.mp4", "source.mp4", new string('a', 64),
                new MediaInfo(120_000, 640, 360, false, 0, "30/1", "h264", null, 0, 0, false), DateTimeOffset.UtcNow);
            await store.SaveAsync(project, default);
            var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
            var first = new Job(Guid.NewGuid(), project.Id, new GenerationOptions(60), false, JobStatus.Queued, Stage.Inspect, t0);
            var second = first with { Id = Guid.NewGuid(), UpdatedUtc = t0.AddMinutes(1) };
            var third = first with { Id = Guid.NewGuid(), UpdatedUtc = t0.AddMinutes(2) };
            await store.SaveAsync(first, default);
            await store.SaveAsync(second, default);
            await store.SaveAsync(third, default);
            Assert.Equal([third.Id, second.Id, first.Id], (await store.JobsAsync(default)).Select(j => j.Id));

            await store.ReorderQueuedJobAsync(first.Id, -1, default);

            var reopened = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
            var jobs = await reopened.JobsAsync(default);
            Assert.Equal([third.Id, first.Id, second.Id], jobs.Select(j => j.Id));
            Assert.All(jobs, job => Assert.Equal(JobStatus.Queued, job.Status));
            await Assert.ThrowsAsync<StudioException>(() => reopened.ReorderQueuedJobAsync(third.Id, -1, default));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
