using NarravoStudio.Application;
using NarravoStudio.Domain;
using Xunit;

namespace NarravoStudio.UnitTests;

public sealed class EditingTests
{
    [Theory]
    [InlineData(30, true)] [InlineData(60, true)] [InlineData(90, true)] [InlineData(180, true)]
    [InlineData(300, false)] [InlineData(600, false)]
    public void SupportedTargetsHaveExactScheduledEndpoints(int seconds, bool portrait)
    {
        var options = new GenerationOptions(seconds, portrait);
        options.Validate(false);
        var project = Project(seconds * 3000);
        var id = Guid.NewGuid();
        var target = seconds * 48000L;
        var script = Story(options.TargetMs, [new Beat("a", "A view.", ["e"], [new("s", 0, options.TargetMs)], .8)]);
        var timeline = Editing.Build(project, new Job(id, project.Id, options, true, JobStatus.Running, Stage.Timeline,
            DateTimeOffset.UtcNow), script, [new VoiceAsset("a", target, [], 1)]);
        Assert.Equal(seconds * 30, timeline.TotalFrames);
        Assert.Equal(target, timeline.TotalFrames * 1600);
        Assert.Equal(options.Width, timeline.Width);
        Assert.Equal(options.Height, timeline.Height);
        Assert.Equal(options.TargetMs, timeline.Segments[0].Clips[0].SourceEndMs);
    }

    [Fact]
    public void FixtureDurationRequiresExplicitFixtureMode()
    {
        Assert.Throws<StudioException>(() => new GenerationOptions(6).Validate(false));
        new GenerationOptions(6).Validate(true);
        Assert.Throws<StudioException>(() => new GenerationOptions(30, false).Validate(false));
    }

    [Fact]
    public void CumulativeSchedulingPreservesSamplesAndAvoidsUsedSourceRanges()
    {
        var project = Project(12_000);
        var options = new GenerationOptions(6);
        var job = new Job(Guid.NewGuid(), project.Id, options, true, JobStatus.Running, Stage.Timeline, DateTimeOffset.UtcNow);
        var script = Story(6000, Enumerable.Range(0, 7).Select(i => new Beat($"b{i}", "Narration.",
            ["e"], [new("s", 0, 12000)], .8)).ToArray());
        var voices = script.Segments.Select(b => new VoiceAsset(b.SegmentId, 30_001, [], 1)).ToArray();
        var result = Editing.Build(project, job, script, voices);
        var total = 7 * 30_001 + 6 * 5760;
        Assert.Equal((total + 1599) / 1600, result.TotalFrames);
        var clips = result.Segments.SelectMany(b => b.Clips).ToArray();
        Assert.All(clips.Zip(clips.Skip(1)), pair =>
        {
            Assert.Equal(pair.First.OutputStartFrame + pair.First.OutputFrameCount, pair.Second.OutputStartFrame);
            Assert.True(pair.First.SourceEndMs <= pair.Second.SourceStartMs);
        });
    }

    [Fact]
    public void PortraitCropUsesOnlyConfidentSubjectAnchorsAndManualOverridePersists()
    {
        var project = Project(60_000);
        var options = new GenerationOptions(30, true);
        var job = new Job(Guid.NewGuid(), project.Id, options, false, JobStatus.Running, Stage.Timeline, DateTimeOffset.UtcNow);
        var story = Story(30_000, [new Beat("a", "A view.", ["e"], [new("s", 0, 30_000)], .8)]);
        var voice = new VoiceAsset("voice", 1_440_000, [], 1);
        var automatic = Editing.Build(project, job, story, [voice], [new CropAnchor("s", .83, .5, .82)]);
        Assert.Equal("smart", automatic.Segments[0].Clips[0].CropMode);
        Assert.Equal(.83, automatic.Segments[0].Clips[0].CropX);
        var fallback = Editing.Build(project, job, story, [voice], [new CropAnchor("s", .83, .5, .55)]);
        Assert.Equal("fit", fallback.Segments[0].Clips[0].CropMode);
        var manual = Editing.SetManualCropAnchor(fallback, "a", 0, .2, .6);
        Assert.Equal("smart", manual.Segments[0].Clips[0].CropMode);
        Assert.True(manual.Segments[0].Clips[0].CropManual);
        Assert.Equal(.2, manual.Segments[0].Clips[0].CropX);
        Assert.Equal("fit", Editing.SetCropFit(manual, "a", 0).Segments[0].Clips[0].CropMode);
    }

    [Theory]
    [InlineData(31000, 30000, true)] [InlineData(31001, 30000, false)]
    [InlineData(612000, 600000, true)] [InlineData(612001, 600000, false)]
    public void TargetTolerance(long actual, long target, bool acceptable) => Assert.Equal(acceptable, Editing.WithinTarget(actual, target));

    [Fact]
    public void MeasuredSpeechCanReduceWordGoalBelowTheFormerHardFloor()
    {
        var firstPass = Editing.FitWordBudget(67, 30_000, 42_933, 47, 90);
        var secondPass = Editing.FitWordBudget(firstPass, 30_000, 30_500, 47, 90);

        Assert.Equal(47, firstPass);
        Assert.Equal(47, secondPass);
    }

    [Fact]
    public void AlignmentPenalizesMissingAndInventedSpeech()
    {
        var (map, match) = Editing.Align(["A", "square", "suddenly", "appears."], ["A", "blue", "square", "appears"]);
        Assert.Equal([0, 2, -1, 3], map);
        Assert.Equal(.75, match);
        Assert.Equal("｛⧵pos(1,2)｝\\NCaption", Editing.AssText("{\\pos(1,2)}\nCaption"));
    }

    [Fact]
    public async Task CaptionBrandingUsesValidatedFontColorAndSafeAreaInAss()
    {
        var temp = Path.Combine(Path.GetTempPath(), "narravo-captions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var project = Project(60_000);
            var story = Story(30_000, [new Beat("beat-1", "A view.", ["event-1"], [new("scene-1", 0, 30_000)], .8)]);
            var timeline = Editing.Build(project, new Job(Guid.NewGuid(), project.Id, new GenerationOptions(30), false,
                JobStatus.Completed, Stage.Quality, DateTimeOffset.UtcNow), story,
                [new VoiceAsset("voice-1", 1_440_000, [new Speech("cue-1", 0, 1500, "A view.")], 1)]);
            var design = new CaptionDesign("Segoe UI", "#12ABEF", 15);

            var count = await Editing.CaptionsAsync(temp, timeline,
                [new VoiceAsset("voice-1", 1_440_000, [new Speech("cue-1", 0, 1500, "A view.")], 1)], "Phrase", default,
                design, [new CaptionTextOverride("beat-1", "cue-1", "An edited caption.")]);

            var ass = await File.ReadAllTextAsync(Path.Combine(temp, "captions.ass"));
            Assert.Equal(1, count);
            Assert.Contains("Style: Narration,Segoe UI,46,&H00EFAB12", ass);
            Assert.Contains(",162,162,288,1", ass);
            Assert.Contains("An edited caption.", ass);
            Assert.DoesNotContain("Dialogue: 0,0:00:00.00,0:00:01.50,Narration,,0,0,0,,A view.", ass);
            Assert.Throws<StudioException>(() => new GenerationOptions(30, CaptionStyle: new CaptionDesign("Untrusted\\NStyle", "red", 3)).Validate(false));
        }
        finally { Directory.Delete(temp, true); }
    }

    [Fact]
    public void ShorteningAClipAddsDistinctUnusedFootageAndKeepsBeatSchedule()
    {
        var timeline = new Timeline("1.0", "source", "revision", 60_000, 1000, 1080, 1920, 30, 48000, 30,
            [new TimelineBeat("beat-1", "voice-1", 0, 48_000, 0, 30,
                [new Cut("scene-1", 0, 1000, 0, 30, "fit")])]);

        var revised = Editing.SplitCut(timeline, "beat-1", 0, "scene-1", 0, 500,
            new CandidateClip("scene-2", 5000, 6000));

        Assert.Equal(timeline.TotalFrames, revised.TotalFrames);
        Assert.Equal(2, revised.Segments[0].Clips.Length);
        Assert.Equal(15, revised.Segments[0].Clips[0].OutputFrameCount);
        Assert.Equal(15, revised.Segments[0].Clips[1].OutputFrameCount);
        Assert.Equal(15, revised.Segments[0].Clips[1].OutputStartFrame);
        Assert.Equal("scene-2", revised.Segments[0].Clips[1].SceneId);
        Assert.Throws<StudioException>(() => Editing.SplitCut(timeline, "beat-1", 0, "scene-1", 0, 500,
            new CandidateClip("scene-1", 5000, 6000)));
    }

    [Fact]
    public async Task HighConfidenceWordAlignmentProducesKaraokePhrases()
    {
        var temp = Path.Combine(Path.GetTempPath(), "narravo-karaoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var timeline = new Timeline("1.0", "source", "revision", 60_000, 1000, 1080, 1920, 30, 48000, 30,
                [new TimelineBeat("beat-1", "voice-1", 0, 48_000, 0, 30,
                    [new Cut("scene-1", 0, 1000, 0, 30, "fit")])]);
            var voice = new VoiceAsset("voice-1", 48_000, [new Speech("w1", 0, 420, "Hello"), new Speech("w2", 430, 900, "world!")], 1);
            await Editing.CaptionsAsync(temp, timeline, [voice], "Phrase", default, new CaptionDesign(HighlightWords: true));
            var ass = await File.ReadAllTextAsync(Path.Combine(temp, "captions.ass"));
            var srt = await File.ReadAllTextAsync(Path.Combine(temp, "captions.srt"));
            Assert.Contains("{\\k42}Hello {\\k47}world!", ass);
            Assert.Contains("Hello world!", srt);
        }
        finally { Directory.Delete(temp, true); }
    }

    [Fact]
    public async Task CutEditsPreserveScheduleAndHistorySurvivesReloadUndoAndRedo()
    {
        var project = Project(60_000);
        var jobId = Guid.NewGuid();
        var options = new GenerationOptions(30);
        var story = Story(30_000, [new Beat("beat-1", "A view.", ["event-1"], [new("scene-1", 0, 30_000)], .8)]);
        var timeline = Editing.Build(project, new Job(jobId, project.Id, options, false, JobStatus.Completed, Stage.Quality,
            DateTimeOffset.UtcNow), story, [new VoiceAsset("voice-1", 1_440_000, [], 1)]);
        var trimmed = Editing.Trim(timeline, "beat-1", 0, 500, 30_500);
        Assert.Equal(timeline.TotalFrames, trimmed.TotalFrames);
        Assert.Equal(timeline.Segments[0].OutputFrameCount, trimmed.Segments[0].OutputFrameCount);
        Assert.Throws<StudioException>(() => Editing.Trim(timeline, "beat-1", 0, -1, 30_500));
        var replaced = Editing.Replace(trimmed, "beat-1", 0, new CandidateClip("scene-2", 30_000, 60_000));
        Assert.Equal("scene-2", replaced.Segments[0].Clips[0].SceneId);

        var temp = Path.Combine(Path.GetTempPath(), "narravo-edits-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var history = await RevisionHistory.OpenAsync(temp, project.Id, jobId, story, timeline, default);
            var overrides = new[] { new CaptionTextOverride("beat-1", "cue-1", "Locally edited phrase.") };
            history = await RevisionHistory.CommitAsync(temp, history, story, replaced, "Replace source shot", default, overrides);
            var reopened = await RevisionHistory.OpenAsync(temp, project.Id, jobId, story, timeline, default);
            Assert.Equal(Artifacts.Key(replaced), Artifacts.Key(reopened.Current.Timeline));
            Assert.Equal(overrides, reopened.Current.CaptionOverrides);
            Assert.True(reopened.CanUndo);
            reopened = await RevisionHistory.UndoAsync(temp, reopened, default);
            Assert.Equal(Artifacts.Key(timeline), Artifacts.Key(reopened.Current.Timeline));
            reopened = await RevisionHistory.RedoAsync(temp, reopened, default);
            Assert.Equal(Artifacts.Key(replaced), Artifacts.Key(reopened.Current.Timeline));
        }
        finally { Directory.Delete(temp, true); }
    }

    static Project Project(long duration) => new(Guid.NewGuid(), "Fixture", "fixture.mp4", "original.mp4",
        new string('a', 64), new MediaInfo(duration, 320, 180, false, 0, "30/1", "h264", null, duration, 0, false),
        DateTimeOffset.UtcNow);
    static Story Story(long duration, Beat[] beats) => new("1.0", "ready", duration, "en", "Title", "Summary", beats, []);
}

