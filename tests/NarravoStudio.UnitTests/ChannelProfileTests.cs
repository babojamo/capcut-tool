using NarravoStudio.Application;
using NarravoStudio.Domain;
using Xunit;

namespace NarravoStudio.UnitTests;

public sealed class ChannelProfileTests
{
    [Fact]
    public async Task ProfilesSaveReplaceByNameReloadAndDeleteWithoutCredentials()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoChannelProfiles-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = new ChannelProfile("Travel", true, 60, "Documentary", "Kore", "Minimal",
                "C:\\Music\\licensed-track.mp3", "Licensed from creator; license receipt local.",
                new CaptionDesign("Segoe UI", "#12ABEF", 15));
            var saved = await ChannelProfiles.SaveAsync(root, first, default);
            Assert.Single(saved);
            saved = await ChannelProfiles.SaveAsync(root, first with { Style = "Energetic" }, default);
            Assert.Single(saved);
            Assert.Equal("Energetic", Assert.Single(await ChannelProfiles.ReadAsync(root, default)).Style);
            Assert.Equal("#12ABEF", Assert.Single(await ChannelProfiles.ReadAsync(root, default)).CaptionStyle!.TextColor);
            Assert.Empty(await ChannelProfiles.DeleteAsync(root, "travel", default));
            Assert.Empty(await ChannelProfiles.ReadAsync(root, default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(300, true)]
    [InlineData(60, false)]
    public async Task InvalidProfileDurationFormatPairsAreRejected(int seconds, bool portrait)
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoChannelProfiles-" + Guid.NewGuid().ToString("N"));
        try
        {
            var profile = new ChannelProfile("Invalid", portrait, seconds, "Recap", "Kore", "Phrase");
            await Assert.ThrowsAsync<StudioException>(() => ChannelProfiles.SaveAsync(root, profile, default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LocalMusicCatalogKeepsRightsAndNeverDeletesTheAudioFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoMusicLibrary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var audio = Path.Combine(root, "permitted.wav");
        await File.WriteAllBytesAsync(audio, [1, 2, 3, 4]);
        try
        {
            var entries = await MusicLibrary.AddAsync(root, audio, "Original track by me; owned and cleared.", default);
            Assert.Equal("Original track by me; owned and cleared.", Assert.Single(entries).Rights);
            await Assert.ThrowsAsync<StudioException>(() => MusicLibrary.AddAsync(root, audio, "ok", default));
            await MusicLibrary.DeleteAsync(root, entries[0].Id, default);
            Assert.True(File.Exists(audio));
            Assert.Empty(await MusicLibrary.ReadAsync(root, default));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ProjectRenderingPreferencesPersistSeparatelyFromChannelPresets()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoProjectPreferences-" + Guid.NewGuid().ToString("N"));
        var preferences = new ProjectPreferences(true, 90, "Documentary", "Kore", "Minimal", null, "",
            new CaptionDesign("Segoe UI", "#12ABEF", 15, true));
        try
        {
            Assert.Null(await ProjectPreferenceStore.ReadAsync(root, default));
            await ProjectPreferenceStore.SaveAsync(root, preferences, default);
            Assert.Equal(preferences, await ProjectPreferenceStore.ReadAsync(root, default));
            await Assert.ThrowsAsync<StudioException>(() => ProjectPreferenceStore.SaveAsync(root,
                preferences with { DurationSeconds = 300 }, default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
