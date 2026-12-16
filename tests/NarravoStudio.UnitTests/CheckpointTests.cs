using NarravoStudio.Application;
using Xunit;

namespace NarravoStudio.UnitTests;

public sealed class CheckpointTests
{
    [Fact]
    public async Task ReusesValidatedFileAndRegeneratesAfterCorruptionOrInputChange()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoTest-" + Guid.NewGuid().ToString("N"));
        var key = Artifacts.Key(new { Model = "model-v1", Prompt = "p1", Source = "fixture" });
        var ct = TestContextToken();
        var builds = 0;
        async Task<string> Run(string id) => await Artifacts.CachedAsync<string>(root, id, async () =>
        {
            builds++;
            await Artifacts.WriteBytesAsync(Path.Combine(root, id, "clip"), new byte[] { 1, 2 }, ct);
            return ("valid", ["clip"]);
        }, ct);
        try
        {
            Assert.Equal("valid", await Run(key));
            await Run(key);
            Assert.Equal(1, builds);
            await File.WriteAllBytesAsync(Path.Combine(root, key, "clip"), [9], ct);
            await Run(key);
            Assert.Equal(2, builds);
            await Run(Artifacts.Key(new { Model = "model-v2", Prompt = "p1", Source = "fixture" }));
            Assert.Equal(3, builds);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RejectsEscapingWorkspace() => Assert.Throws<NarravoStudio.Domain.StudioException>(() =>
        Artifacts.Under(Path.GetTempPath(), "../outside"));

    static CancellationToken TestContextToken() => new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token;
}

