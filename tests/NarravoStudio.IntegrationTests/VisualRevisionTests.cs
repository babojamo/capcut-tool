using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NarravoStudio.Application;
using NarravoStudio.Domain;
using NarravoStudio.Infrastructure;
using Xunit;

namespace NarravoStudio.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class VisualRevisionTests
{
    [Fact]
    public async Task NarrationEditSynthesizesOnlyTheChangedSegmentAndReusesOtherVoiceCache()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoNarrationEdit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
            await store.InitializeAsync(default);
            var project = new Project(Guid.NewGuid(), "Narration fixture", "original.mp4", "source/original.mp4",
                new string('a', 64), new MediaInfo(60_000, 320, 180, false, 0, "30/1", "h264", null, 60_000, 0, false), DateTimeOffset.UtcNow);
            await store.SaveAsync(project, default);
            var options = new GenerationOptions(30);
            var job = new Job(Guid.NewGuid(), project.Id, options, true, JobStatus.Completed, Stage.Quality, DateTimeOffset.UtcNow);
            await store.SaveAsync(job, default);
            var story = new Story("1.0", "ready", 30_000, "en", "Title", "Summary",
            [
                new Beat("beat-1", "The red scene begins.", ["event-1"], [new CandidateClip("scene-1", 0, 30_000)], .8),
                new Beat("beat-2", "The blue scene follows.", ["event-2"], [new CandidateClip("scene-2", 30_000, 60_000)], .8)
            ], []);
            var provider = new SynthesisProvider();
            var cache = Artifacts.Under(store.ProjectPath(project.Id), "fixture/narration");
            var voices = new List<VoiceAsset>();
            foreach (var beat in story.Segments)
            {
                var key = Artifacts.Key(new { beat.Narration, options.Voice, options.Language, options.Style,
                    speechModelHash = "fixture", Provider = provider.Provenance.Split('|').ElementAtOrDefault(3) ?? provider.Provenance,
                    Prompt = "tts-3-speech-bounds-1" });
                voices.Add(await Artifacts.CachedAsync<VoiceAsset>(cache, key, async () =>
                {
                    await Artifacts.WriteBytesAsync(Artifacts.Under(Artifacts.Under(cache, key), "voice.wav"), new byte[] { 1, 2, 3 }, default);
                    return (new VoiceAsset(key, 720_000, [new Speech(beat.SegmentId, 0, 15_000, beat.Narration)], 1), ["voice.wav"]);
                }, default));
            }
            var timeline = Editing.Build(project, job, story, voices.ToArray());
            var studio = new Studio(store, new RenderOnlyMedia(project.Media), provider, new StudioSettings());
            var edited = await studio.RegenerateNarrationEditAsync(job, story, timeline, "beat-1",
                "A changed opening line arrives.", default);

            Assert.Equal(1, provider.SpeechCalls);
            Assert.Equal(voices[1].AudioAssetId, edited.Timeline.Segments[1].AudioAssetId);
            Assert.NotEqual(voices[0].AudioAssetId, edited.Timeline.Segments[0].AudioAssetId);
            Assert.Equal("A changed opening line arrives.", edited.Story.Segments[0].Narration);
            Assert.Equal(timeline.Segments[1].AudioSampleCount, edited.Timeline.Segments[1].AudioSampleCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task VisualRevisionCreatesNewJobAndKeepsOriginalWithoutProviderCalls()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoVisualEdit-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data");
        var workspaceRoot = Path.Combine(root, "workspace");
        Directory.CreateDirectory(root);
        try
        {
            var store = new Workspace(data, workspaceRoot);
            await store.InitializeAsync(default);
            var sourceRelative = "source/original.mp4";
            var project = new Project(Guid.NewGuid(), "Edit fixture", "original.mp4", sourceRelative,
                new string('a', 64), new MediaInfo(60_000, 320, 180, false, 0, "30/1", "h264", null, 60_000, 0, false),
                DateTimeOffset.UtcNow);
            var projectRoot = store.ProjectPath(project.Id);
            var source = Artifacts.Under(projectRoot, sourceRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllBytesAsync(source, [1, 2, 3]);
            await store.SaveAsync(project, default);
            var options = new GenerationOptions(30);
            var original = new Job(Guid.NewGuid(), project.Id, options, false, JobStatus.Completed, Stage.Quality, DateTimeOffset.UtcNow);
            await store.SaveAsync(original, default);
            var story = new Story("1.0", "ready", 30_000, "en", "Title", "Summary",
                [new Beat("beat-1", "A view.", ["event-1"], [new CandidateClip("scene-1", 0, 30_000)], .8)], []);
            var timeline = new Timeline("1.0", project.SourceHash, original.Id.ToString("N"), 60_000, 30_000,
                1080, 1920, 30, 48000, 900,
                [new TimelineBeat("beat-1", "voice-1", 0, 1_440_000, 0, 900,
                    [new Cut("scene-1", 0, 30_000, 0, 900, "fit")])]);
            var priorDir = Artifacts.Under(projectRoot, Studio.Revision(original.Id));
            Directory.CreateDirectory(priorDir);
            var originalVideo = Artifacts.Under(priorDir, "result.mp4");
            await File.WriteAllBytesAsync(originalVideo, [4, 5, 6]);
            var originalHash = await Artifacts.HashAsync(originalVideo, default);
            var mediaInfo = project.Media with { VideoMs = 30_000, AudioMs = 30_000, VideoFrames = 900 };
            await Artifacts.WriteAsync(Artifacts.Under(priorDir, "qc.json"),
                new Quality("1.0", true, mediaInfo, 1, 0, originalHash, "fixture", [], -16, -2), default);
            await Artifacts.WriteAsync(Artifacts.Under(priorDir, "script.json"), story, default);
            await Artifacts.WriteAsync(Artifacts.Under(priorDir, "timeline.json"), timeline, default);
            await File.WriteAllTextAsync(Artifacts.Under(priorDir, "captions.srt"), "");
            await File.WriteAllTextAsync(Artifacts.Under(priorDir, "captions.ass"), "");
            var narrationCache = Artifacts.Under(projectRoot, "narration");
            await Artifacts.CachedAsync<VoiceAsset>(narrationCache, "voice-1", async () =>
            {
                await Artifacts.WriteBytesAsync(Artifacts.Under(Artifacts.Under(narrationCache, "voice-1"), "voice.wav"), Array.Empty<byte>(), default);
                return (new VoiceAsset("voice-1", 1_440_000, [], 1), ["voice.wav"]);
            }, default);

            var fakeMedia = new RenderOnlyMedia(mediaInfo);
            var studio = new Studio(store, fakeMedia, null!, new StudioSettings());
            var visualEdit = Editing.Replace(timeline, "beat-1", 0, new CandidateClip("scene-2", 30_000, 60_000));
            var child = await studio.RenderVisualEditAsync(original, story, visualEdit, null, default);

            Assert.Equal(JobStatus.Completed, child.Status);
            Assert.NotEqual(original.Id, child.Id);
            Assert.Equal(originalHash, await Artifacts.HashAsync(originalVideo, default));
            var childDirectory = Artifacts.Under(projectRoot, Studio.Revision(child.Id));
            Assert.True(File.Exists(Artifacts.Under(childDirectory, "result.mp4")));
            var savedTimeline = await Artifacts.ReadAsync<Timeline>(Artifacts.Under(childDirectory, "timeline.json"), default);
            Assert.Equal("scene-2", savedTimeline.Segments[0].Clips[0].SceneId);
            Assert.Equal(1, fakeMedia.RenderCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    sealed class RenderOnlyMedia(MediaInfo info) : IMedia
    {
        public int RenderCount { get; private set; }
        public Task<DoctorResult> DoctorAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<MediaInfo> ProbeAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task VerifyInputAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<Evidence> EvidenceAsync(string source, Project project, string directory, bool fixture, CancellationToken ct) => throw new NotSupportedException();
        public Task ExtractReviewClipAsync(string source, long startMs, long endMs, string destination, CancellationToken ct) => throw new NotSupportedException();
        public Task<CropAnchor[]> SubjectAnchorsAsync(string evidenceDirectory, Scene[] scenes, double targetAspect, CancellationToken ct) => Task.FromResult(Array.Empty<CropAnchor>());
        public async Task<VoiceAsset> PrepareVoiceAsync(byte[] wav, string approved, string id, string directory, bool fixture, CancellationToken ct)
        {
            await Artifacts.WriteBytesAsync(Artifacts.Under(directory, "voice.wav"), wav, ct);
            return new VoiceAsset(id, 720_000, [new Speech(id, 0, 15_000, approved)], 1);
        }
        public async Task<Quality> RenderAsync(string source, string directory, Timeline timeline, GenerationOptions options,
            IReadOnlyDictionary<string, string> audioPaths, int cueCount, IProgress<StageProgress>? progress, CancellationToken ct)
        {
            RenderCount++;
            var output = Artifacts.Under(directory, "result.mp4");
            await File.WriteAllBytesAsync(output, [7, 8, 9], ct);
            var hash = await Artifacts.HashAsync(output, ct);
            return new Quality("1.0", true, info, timeline.Segments.Sum(s => s.Clips.Length), cueCount, hash, "fixture", [], -16, -2);
        }
    }

    sealed class SynthesisProvider : IProvider
    {
        public int SpeechCalls { get; private set; }
        public string Provenance => "fixture|analysis|story|tts-provider";
        public Task CheckAsync(GenerationOptions options, CancellationToken ct) => Task.CompletedTask;
        public Task<Analysis> AnalyzeAsync(AiContext context, Scene[] scenes, Speech[] speech, string batch, string? repair, CancellationToken ct) => throw new NotSupportedException();
        public Task<Story> StoryAsync(AiContext context, GenerationOptions options, AnalysisEvent[] events, Scene[] scenes,
            int wordGoal, string? repair, Story? previous, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> SynthesizeAsync(AiContext context, GenerationOptions options, string text, CancellationToken ct)
        {
            SpeechCalls++;
            return Task.FromResult(new byte[] { 9, 8, 7 });
        }
    }
}
