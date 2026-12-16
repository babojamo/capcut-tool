using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NarravoStudio.Application;
using NarravoStudio.Domain;
using NarravoStudio.Infrastructure;
using Xunit;

namespace NarravoStudio.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class RestartResumeTests
{
    [Fact]
    public async Task LowConfidenceEventUsesTargetedVideoEvidenceAndCachesAValidatedImprovement()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoTargetedReview-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
            await store.InitializeAsync(default);
            var id = Guid.NewGuid();
            var projectRoot = store.ProjectPath(id);
            var sourceRelative = "source/original.mp4";
            var source = Artifacts.Under(projectRoot, sourceRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllBytesAsync(source, [1, 2, 3, 4]);
            var sourceHash = await Artifacts.HashAsync(source, default);
            var mediaInfo = new MediaInfo(60_000, 320, 180, false, 0, "30/1", "h264", null, 60_000, 0, false);
            await store.SaveAsync(new Project(id, "Targeted fixture", "original.mp4", sourceRelative, sourceHash, mediaInfo,
                DateTimeOffset.UtcNow), default);
            var job = new Job(Guid.NewGuid(), id, new GenerationOptions(30), false, JobStatus.Queued, Stage.Inspect, DateTimeOffset.UtcNow);
            await store.SaveAsync(job, default);
            var whisper = Artifacts.Under(root, "whisper-model.bin");
            await File.WriteAllBytesAsync(whisper, [1, 2, 3]);
            var provider = new ResumeProvider(() => { }, lowConfidence: true);
            var media = new ResumeMedia(mediaInfo);

            var result = await new Studio(store, media, provider, new StudioSettings { WhisperModel = whisper })
                .RunAsync(job.Id, false, null, default);

            Assert.True(result.Status == JobStatus.Completed, $"Targeted review job failed at {result.Stage}: {result.Message}");
            Assert.Equal(1, provider.AnalysisCalls);
            Assert.Equal(1, provider.VideoReviewCalls);
            Assert.True(provider.ScriptUsedVideoReviewedEvent);
            var projectPath = store.ProjectPath(id);
            var temporaryReview = Artifacts.Under(projectPath, "review-temp");
            Assert.Empty(Directory.Exists(temporaryReview) ? Directory.GetFiles(temporaryReview) : []);
            using var report = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(
                Artifacts.Under(projectPath, Studio.Revision(job.Id) + "/generation-report.json")));
            Assert.Contains(report.RootElement.GetProperty("report").GetProperty("warnings").EnumerateArray(), warning =>
                warning.GetString()!.Contains("1 event(s) improved", StringComparison.Ordinal));
            Assert.Single(Directory.GetFiles(Artifacts.Under(projectPath, "video-review"), "checkpoint.json", SearchOption.AllDirectories));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RestartAfterAnalysisReusesCompletedAnalysisWithoutAnotherProviderCall()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoRestartResume-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
            await store.InitializeAsync(default);
            var id = Guid.NewGuid();
            var projectRoot = store.ProjectPath(id);
            var sourceRelative = "source/original.mp4";
            var source = Artifacts.Under(projectRoot, sourceRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllBytesAsync(source, [1, 2, 3, 4]);
            var sourceHash = await Artifacts.HashAsync(source, default);
            var mediaInfo = new MediaInfo(60_000, 320, 180, false, 0, "30/1", "h264", null, 60_000, 0, false);
            var project = new Project(id, "Restart fixture", "original.mp4", sourceRelative, sourceHash, mediaInfo, DateTimeOffset.UtcNow);
            await store.SaveAsync(project, default);
            var job = new Job(Guid.NewGuid(), id, new GenerationOptions(30), true, JobStatus.Queued, Stage.Inspect, DateTimeOffset.UtcNow);
            await store.SaveAsync(job, default);

            var pause = false;
            var provider = new ResumeProvider(() => pause = true);
            var media = new ResumeMedia(mediaInfo);
            var first = new Studio(store, media, provider, new StudioSettings());
            var stopped = await first.RunAsync(job.Id, true, null, default, () => pause);
            Assert.True(stopped.Status == JobStatus.Paused, $"Expected a pause after analysis but got {stopped.Status} at {stopped.Stage} after {provider.AnalysisCalls} analysis call(s): {stopped.Message}");
            Assert.Equal(Stage.Analyze, stopped.Stage);
            Assert.Equal(1, provider.AnalysisCalls);
            Assert.Equal(0, provider.StoryCalls);

            SqliteConnection.ClearAllPools();
            var reopened = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
            var resumed = new Studio(reopened, media, provider, new StudioSettings());
            await resumed.InitializeAsync(default);
            var result = await resumed.RunAsync(job.Id, true, null, default);

            Assert.True(result.Status == JobStatus.Completed, $"Resumed job ended {result.Status} at {result.Stage}: {result.Message}");
            Assert.Equal(1, provider.AnalysisCalls);
            Assert.Equal(1, provider.StoryCalls);
            Assert.Equal(1, provider.SpeechCalls);
            using var report = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(
                Artifacts.Under(reopened.ProjectPath(id), Studio.Revision(job.Id) + "/generation-report.json")));
            Assert.Equal(1, report.RootElement.GetProperty("cacheHits").GetProperty("analysis").GetInt32());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task MeasuredVoiceDurationRefitExpandsToLinkedSceneAndReusesUnchangedSpeech()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoMeasuredFootage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
            await store.InitializeAsync(default);
            var id = Guid.NewGuid();
            var projectRoot = store.ProjectPath(id);
            var sourceRelative = "source/original.mp4";
            var source = Artifacts.Under(projectRoot, sourceRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllBytesAsync(source, [1, 2, 3, 4]);
            var sourceHash = await Artifacts.HashAsync(source, default);
            var mediaInfo = new MediaInfo(60_000, 320, 180, false, 0, "30/1", "h264", null, 60_000, 0, false);
            await store.SaveAsync(new Project(id, "Measured footage", "original.mp4", sourceRelative, sourceHash, mediaInfo,
                DateTimeOffset.UtcNow), default);
            var job = new Job(Guid.NewGuid(), id, new GenerationOptions(30), false, JobStatus.Queued, Stage.Inspect, DateTimeOffset.UtcNow);
            await store.SaveAsync(job, default);
            var whisper = Artifacts.Under(root, "whisper-model.bin");
            await File.WriteAllBytesAsync(whisper, [1, 2, 3]);
            var provider = new ResumeProvider(() => { }, shortFirstCandidate: true);
            var result = await new Studio(store, new ResumeMedia(mediaInfo), provider, new StudioSettings { WhisperModel = whisper })
                .RunAsync(job.Id, false, null, default);

            Assert.True(result.Status == JobStatus.Completed, $"Measured-duration refit ended {result.Status} at {result.Stage}: {result.Message}");
            Assert.Equal(2, provider.StoryCalls);
            Assert.Equal(1, provider.SpeechCalls);
            Assert.True(File.Exists(Artifacts.Under(projectRoot, Studio.Revision(job.Id) + "/timeline.json")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 3)]
    public async Task RepairedOutOfBoundsStoryClipIsSafelyBoundedAndGenerationContinues(int invalidRepairs, int expectedStoryCalls)
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoBoundedStoryClip-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
            await store.InitializeAsync(default);
            var id = Guid.NewGuid();
            var projectRoot = store.ProjectPath(id);
            var sourceRelative = "source/original.mp4";
            var source = Artifacts.Under(projectRoot, sourceRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllBytesAsync(source, [1, 2, 3, 4]);
            var sourceHash = await Artifacts.HashAsync(source, default);
            var mediaInfo = new MediaInfo(60_000, 320, 180, false, 0, "30/1", "h264", null, 60_000, 0, false);
            await store.SaveAsync(new Project(id, "Bounded clip", "original.mp4", sourceRelative, sourceHash, mediaInfo,
                DateTimeOffset.UtcNow), default);
            var job = new Job(Guid.NewGuid(), id, new GenerationOptions(30), false, JobStatus.Queued, Stage.Inspect, DateTimeOffset.UtcNow);
            await store.SaveAsync(job, default);
            var whisper = Artifacts.Under(root, "whisper-model.bin");
            await File.WriteAllBytesAsync(whisper, [1, 2, 3]);
            var provider = new ResumeProvider(() => { }, outOfBoundsClip: true, invalidRepairCount: invalidRepairs);

            var result = await new Studio(store, new ResumeMedia(mediaInfo), provider, new StudioSettings { WhisperModel = whisper })
                .RunAsync(job.Id, false, null, default);

            Assert.True(result.Status == JobStatus.Completed, $"Bounded-clip job ended {result.Status} at {result.Stage}: {result.Message}");
            Assert.Equal(expectedStoryCalls, provider.StoryCalls);
            Assert.Equal(1, provider.SpeechCalls);
            var timeline = await Artifacts.ReadAsync<Timeline>(Artifacts.Under(projectRoot, Studio.Revision(job.Id) + "/timeline.json"), default);
            var savedStory = await Artifacts.ReadAsync<Story>(Artifacts.Under(projectRoot, Studio.Revision(job.Id) + "/script.json"), default);
            if (invalidRepairs == 0)
                Assert.Contains("verified scene limits", Assert.Single(savedStory.Warnings));
            Assert.All(timeline.Segments.SelectMany(s => s.Clips), clip =>
            {
                Assert.True(clip.SourceStartMs >= 0);
                Assert.True(clip.SourceEndMs <= mediaInfo.DurationMs);
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task UncertainAnalysisRequestSplitsAndCachesSmallerSceneBatches()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoAnalysisSplit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
            await store.InitializeAsync(default);
            var id = Guid.NewGuid();
            var projectRoot = store.ProjectPath(id);
            var sourceRelative = "source/original.mp4";
            var source = Artifacts.Under(projectRoot, sourceRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllBytesAsync(source, [1, 2, 3, 4]);
            var sourceHash = await Artifacts.HashAsync(source, default);
            var mediaInfo = new MediaInfo(60_000, 320, 180, false, 0, "30/1", "h264", null, 60_000, 0, false);
            await store.SaveAsync(new Project(id, "Analysis split", "original.mp4", sourceRelative, sourceHash, mediaInfo,
                DateTimeOffset.UtcNow), default);
            var job = new Job(Guid.NewGuid(), id, new GenerationOptions(30), false, JobStatus.Queued, Stage.Inspect, DateTimeOffset.UtcNow);
            await store.SaveAsync(job, default);
            var whisper = Artifacts.Under(root, "whisper-model.bin");
            await File.WriteAllBytesAsync(whisper, [1, 2, 3]);
            var provider = new ResumeProvider(() => { }, multipleEventScenes: true, unknownForMultiSceneBatch: true);

            var result = await new Studio(store, new ResumeMedia(mediaInfo, multipleScenes: true), provider,
                new StudioSettings { WhisperModel = whisper }).RunAsync(job.Id, false, null, default);

            Assert.Equal(JobStatus.Completed, result.Status);
            Assert.Equal(3, provider.AnalysisCalls);
            Assert.Equal(1, provider.StoryCalls);
            Assert.Equal(1, provider.SpeechCalls);
            var cachedAnalysis = Directory.GetFiles(Artifacts.Under(projectRoot, "analysis"), "checkpoint.json", SearchOption.AllDirectories);
            Assert.True(cachedAnalysis.Length >= 3);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FootageShortageRepairExpandsOnlyItsCitedSceneAndCompletes()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoFootageShortage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
            await store.InitializeAsync(default);
            var id = Guid.NewGuid();
            var projectRoot = store.ProjectPath(id);
            var sourceRelative = "source/original.mp4";
            var source = Artifacts.Under(projectRoot, sourceRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllBytesAsync(source, [1, 2, 3, 4]);
            var sourceHash = await Artifacts.HashAsync(source, default);
            var mediaInfo = new MediaInfo(60_000, 320, 180, false, 0, "30/1", "h264", null, 60_000, 0, false);
            await store.SaveAsync(new Project(id, "Footage shortage", "original.mp4", sourceRelative, sourceHash, mediaInfo,
                DateTimeOffset.UtcNow), default);
            var job = new Job(Guid.NewGuid(), id, new GenerationOptions(30), false, JobStatus.Queued, Stage.Inspect, DateTimeOffset.UtcNow);
            await store.SaveAsync(job, default);
            var whisper = Artifacts.Under(root, "whisper-model.bin");
            await File.WriteAllBytesAsync(whisper, [1, 2, 3]);
            var provider = new ResumeProvider(() => { }, tinyCandidate: true);

            var result = await new Studio(store, new ResumeMedia(mediaInfo), provider, new StudioSettings { WhisperModel = whisper })
                .RunAsync(job.Id, false, null, default);

            Assert.True(result.Status == JobStatus.Completed, $"Footage-shortage retry ended {result.Status} at {result.Stage}: {result.Message}");
            Assert.Equal(2, provider.StoryCalls);
            Assert.Equal(1, provider.SpeechCalls);
            var savedStory = await Artifacts.ReadAsync<Story>(Artifacts.Under(projectRoot, Studio.Revision(job.Id) + "/script.json"), default);
            Assert.Contains("full verified scene limits", Assert.Single(savedStory.Warnings));
            var timeline = await Artifacts.ReadAsync<Timeline>(Artifacts.Under(projectRoot, Studio.Revision(job.Id) + "/timeline.json"), default);
            Assert.All(timeline.Segments.SelectMany(s => s.Clips), clip => Assert.InRange(clip.SourceEndMs, clip.SourceStartMs + 1, mediaInfo.DurationMs));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FootageShortageRepairAddsOtherScenesAlreadyLinkedToCitedEvent()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoLinkedSceneFallback-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Workspace(Path.Combine(root, "data"), Path.Combine(root, "workspace"));
            await store.InitializeAsync(default);
            var id = Guid.NewGuid();
            var projectRoot = store.ProjectPath(id);
            var sourceRelative = "source/original.mp4";
            var source = Artifacts.Under(projectRoot, sourceRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllBytesAsync(source, [1, 2, 3, 4]);
            var sourceHash = await Artifacts.HashAsync(source, default);
            var mediaInfo = new MediaInfo(60_000, 320, 180, false, 0, "30/1", "h264", null, 60_000, 0, false);
            await store.SaveAsync(new Project(id, "Linked scene fallback", "original.mp4", sourceRelative, sourceHash, mediaInfo,
                DateTimeOffset.UtcNow), default);
            var job = new Job(Guid.NewGuid(), id, new GenerationOptions(30), false, JobStatus.Queued, Stage.Inspect, DateTimeOffset.UtcNow);
            await store.SaveAsync(job, default);
            var whisper = Artifacts.Under(root, "whisper-model.bin");
            await File.WriteAllBytesAsync(whisper, [1, 2, 3]);
            var provider = new ResumeProvider(() => { }, tinyCandidate: true, multipleEventScenes: true);

            var result = await new Studio(store, new ResumeMedia(mediaInfo, multipleScenes: true), provider,
                new StudioSettings { WhisperModel = whisper })
                .RunAsync(job.Id, false, null, default);

            Assert.True(result.Status == JobStatus.Completed, $"Linked-scene fallback ended {result.Status} at {result.Stage}: {result.Message}");
            Assert.Equal(2, provider.StoryCalls);
            Assert.Equal(1, provider.SpeechCalls);
            var story = await Artifacts.ReadAsync<Story>(Artifacts.Under(projectRoot, Studio.Revision(job.Id) + "/script.json"), default);
            Assert.Equal(new[] { "scene-1", "scene-2" }, story.Segments[0].CandidateClips.Select(c => c.SceneId));
            Assert.Contains(story.Warnings, warning => warning.Contains("additional analyzed scene", StringComparison.Ordinal));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    sealed class ResumeProvider(Action analyzed, bool lowConfidence = false, bool shortFirstCandidate = false,
        bool outOfBoundsClip = false, bool tinyCandidate = false, bool multipleEventScenes = false, int invalidRepairCount = 0,
        bool unknownForMultiSceneBatch = false, int shortCandidateResponses = 0) : IProvider
    {
        public int AnalysisCalls { get; private set; }
        public int VideoReviewCalls { get; private set; }
        public int StoryCalls { get; private set; }
        public int SpeechCalls { get; private set; }
        public bool ScriptUsedVideoReviewedEvent { get; private set; }
        public string Provenance => "test-resume-provider-v1";
        public Task CheckAsync(GenerationOptions options, CancellationToken ct) => Task.CompletedTask;
        public Task<Analysis> AnalyzeAsync(AiContext context, Scene[] scenes, Speech[] speech, string batch, string? repair, CancellationToken ct)
        {
            AnalysisCalls++;
            analyzed();
            if (unknownForMultiSceneBatch && scenes.Length > 1)
                throw new StudioException(Failure.UnknownCharge, "Synthetic unknown outcome for oversized scene group.");
            var scene = scenes[0];
            var related = multipleEventScenes ? scenes.Take(2).ToArray() : [scene];
            return Task.FromResult(new Analysis("1.0", batch, "A source-backed fixture event.",
                [new AnalysisEvent("event-1", "A visible event unfolds.", lowConfidence ? "inferred" : "observed", lowConfidence ? .3 : .95,
                    related.Select(s => s.SceneId).ToArray(), [scene.Frames[0].FrameId], [], related[0].StartMs, related[^1].EndMs, .9)], []));
        }
        public Task<Analysis> AnalyzeVideoChunkAsync(AiContext context, string videoPath, Scene[] scenes, Speech[] speech,
            string batch, long chunkStartMs, string? repair, CancellationToken ct)
        {
            VideoReviewCalls++;
            var scene = scenes[0];
            return Task.FromResult(new Analysis("1.0", batch, "A visible event is confirmed by the short video.",
                [new AnalysisEvent("review-event", "A visible event unfolds.", "observed", .98, [scene.SceneId],
                    [scene.Frames[0].FrameId], [], scene.StartMs, scene.EndMs, .95)], []));
        }
        public Task<Story> StoryAsync(AiContext context, GenerationOptions options, AnalysisEvent[] events, Scene[] scenes,
            int wordGoal, string? repair, Story? previous, CancellationToken ct)
        {
            StoryCalls++;
            ScriptUsedVideoReviewedEvent = events.Any(e => e.Confidence == .98 && e.Certainty == "observed");
            var narration = string.Join(' ', Enumerable.Repeat("A visible event unfolds naturally here.", 8));
            var scene = scenes[0];
            var end = tinyCandidate ? scene.StartMs + 1_000 : shortFirstCandidate &&
                (previous is null || StoryCalls <= shortCandidateResponses + 1) ? scene.StartMs + 24_000 : scene.EndMs;
            var invalidClip = outOfBoundsClip && (previous is null || previous is not null && invalidRepairCount == 0);
            var candidateSceneId = previous is not null && StoryCalls <= invalidRepairCount + 1
                ? "unlinked-scene" : scene.SceneId;
            var status = previous is not null && StoryCalls <= invalidRepairCount + 1 ? "invalid" : "ready";
            var start = invalidClip
                ? previous is null ? scene.EndMs + 1_000 : scene.StartMs - 1_000
                : scene.StartMs;
            if (invalidClip) end = previous is null ? scene.EndMs + 2_000 : scene.EndMs + 1_000;
            return Task.FromResult(new Story("1.0", status, options.TargetMs, options.Language, "Fixture title", "Fixture summary",
                [new Beat("beat-1", narration, [events[0].EventId],
                    [new CandidateClip(candidateSceneId, start, end)], .9)], []));
        }
        public Task<byte[]> SynthesizeAsync(AiContext context, GenerationOptions options, string text, CancellationToken ct)
        {
            SpeechCalls++;
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }
    }

    sealed class ResumeMedia(MediaInfo info, bool multipleScenes = false) : IMedia
    {
        public Task<DoctorResult> DoctorAsync(CancellationToken ct) =>
            Task.FromResult(new DoctorResult("fixture-ffmpeg", "fixture-ffprobe", true, false, true, []));
        public Task<MediaInfo> ProbeAsync(string path, CancellationToken ct) => Task.FromResult(info);
        public Task VerifyInputAsync(string path, CancellationToken ct) => Task.CompletedTask;
        public async Task<Evidence> EvidenceAsync(string source, Project project, string directory, bool fixture, CancellationToken ct)
        {
            await Artifacts.WriteBytesAsync(Artifacts.Under(directory, "proxy.mp4"), new byte[] { 5, 6, 7 }, ct);
            var image = Artifacts.Under(directory, "frames/frame-1.jpg");
            await Artifacts.WriteBytesAsync(image, new byte[] { 1, 2, 3, 4 }, ct);
            var hash = await Artifacts.HashAsync(image, ct);
            var frame = new Frame("frame-1", 1_000, "frames/frame-1.jpg", hash);
            if (!multipleScenes)
            {
                var scene = new Scene("scene-1", 0, project.Media.DurationMs, [frame], []);
                return new Evidence(new SceneManifest("1.0", project.SourceHash, project.Media.DurationMs, [scene]), []);
            }
            var split = project.Media.DurationMs / 2;
            var secondImage = Artifacts.Under(directory, "frames/frame-2.jpg");
            await Artifacts.WriteBytesAsync(secondImage, new byte[] { 4, 3, 2, 1 }, ct);
            var secondHash = await Artifacts.HashAsync(secondImage, ct);
            var secondFrame = new Frame("frame-2", split + 1_000, "frames/frame-2.jpg", secondHash);
            var firstScene = new Scene("scene-1", 0, split, [frame], []);
            var secondScene = new Scene("scene-2", split, project.Media.DurationMs, [secondFrame], []);
            return new Evidence(new SceneManifest("1.0", project.SourceHash, project.Media.DurationMs, [firstScene, secondScene]), []);
        }
        public async Task ExtractReviewClipAsync(string source, long startMs, long endMs, string destination, CancellationToken ct)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllBytesAsync(destination, new byte[128], ct);
        }
        public Task<CropAnchor[]> SubjectAnchorsAsync(string evidenceDirectory, Scene[] scenes, double targetAspect, CancellationToken ct) =>
            Task.FromResult(Array.Empty<CropAnchor>());
        public async Task<VoiceAsset> PrepareVoiceAsync(byte[] wav, string approved, string id, string directory, bool fixture, CancellationToken ct)
        {
            await Artifacts.WriteBytesAsync(Artifacts.Under(directory, "voice.wav"), wav, ct);
            return new VoiceAsset(id, 1_440_000, [new Speech("aligned-1", 0, 30_000, approved)], 1);
        }
        public async Task<Quality> RenderAsync(string source, string directory, Timeline timeline, GenerationOptions options,
            IReadOnlyDictionary<string, string> audioPaths, int cueCount, IProgress<StageProgress>? progress, CancellationToken ct)
        {
            var video = Artifacts.Under(directory, "result.mp4");
            await Artifacts.WriteBytesAsync(video, new byte[] { 9, 8, 7 }, ct);
            return new Quality("1.0", true, info with { VideoMs = 30_000, AudioMs = 30_000, VideoFrames = 900 },
                timeline.Segments.Sum(s => s.Clips.Length), cueCount, await Artifacts.HashAsync(video, ct), "fixture", [], -16, -2);
        }
    }
}
