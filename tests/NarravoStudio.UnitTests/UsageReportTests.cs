using NarravoStudio.Application;
using NarravoStudio.Domain;
using Xunit;

namespace NarravoStudio.UnitTests;

public sealed class UsageReportTests
{
    [Fact]
    public void CsvEscapesProviderFieldsAndUsesInvariantDecimals()
    {
        var entry = new UsageEntry(Guid.NewGuid(), new CloudUse(Guid.NewGuid(), "story", "Gemini, Inc", "free",
            "model\"x", 100, 50, "cache"), DateTimeOffset.Parse("2026-12-15T10:20:30+08:00"), .125m, .25m,
            "completed", new Meter(12, 8, 3, 0, Reasoning: 2));
        var csv = UsageReports.ToCsv([entry]);
        Assert.Contains("\"Gemini, Inc\"", csv);
        Assert.Contains("\"model\"\"x\"", csv);
        Assert.Contains("0.125000,0.250000,completed", csv);
        Assert.Contains("2026-12-15T02:20:30.0000000Z", csv);
    }

    [Fact]
    public void StaleAnalysisPruningStaysInsideApprovedCacheFolders()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoCache-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "Projects", Guid.NewGuid().ToString("N"));
        var oldCache = Path.Combine(project, "analysis", "old-key");
        var newCache = Path.Combine(project, "scripts", "new-key");
        var evidence = Path.Combine(project, "evidence", "local-key");
        var narration = Path.Combine(project, "narration", "voice-key");
        var render = Path.Combine(project, "revisions", Guid.NewGuid().ToString("N"));
        foreach (var path in new[] { oldCache, newCache, evidence, narration, render }) Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(oldCache, "checkpoint.json"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(newCache, "checkpoint.json"), [5, 6]);
        File.WriteAllBytes(Path.Combine(evidence, "proxy.mp4"), [7, 8, 9]);
        File.WriteAllBytes(Path.Combine(narration, "voice.wav"), [10, 11, 12, 13, 14]);
        File.WriteAllBytes(Path.Combine(render, "result.mp4"), [15, 16, 17]);
        Directory.SetLastWriteTimeUtc(oldCache, DateTime.UtcNow.AddDays(-90));
        var cutoff = DateTimeOffset.UtcNow.AddDays(-60);
        try
        {
            var before = CacheManagement.Inspect(root, cutoff);
            Assert.Equal(14, before.Bytes);
            Assert.Equal(4, before.PrunableBytes);
            Assert.Equal(1, before.PrunableDirectories);
            Assert.Equal(4, CacheManagement.PruneStaleAnalysisAndScripts(root, cutoff));
            Assert.False(Directory.Exists(oldCache));
            Assert.True(File.Exists(Path.Combine(newCache, "checkpoint.json")));
            Assert.True(File.Exists(Path.Combine(evidence, "proxy.mp4")));
            Assert.True(File.Exists(Path.Combine(narration, "voice.wav")));
            Assert.True(File.Exists(Path.Combine(render, "result.mp4")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
