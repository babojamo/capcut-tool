using System.IO;
using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using LibVLCSharp.Shared;
using Microsoft.Data.Sqlite;
using NarravoStudio.AI;
using NarravoStudio.Application;
using NarravoStudio.Domain;
using NarravoStudio.MediaEngine;
using Xunit;
using Xunit.Abstractions;

namespace NarravoStudio.WindowsTests;

public sealed class NativeTests
{
    readonly ITestOutputHelper output;
    public NativeTests(ITestOutputHelper output) => this.output = output;

    [NativeFixture("NARRAVO_TEST_MP4")]
    public async Task LibVlcPlaysActualRenderedMp4()
    {
        Core.Initialize();
        using var vlc = new LibVLC("--vout=dummy", "--aout=dummy", "--no-video-title-show");
        using var player = new MediaPlayer(vlc);
        using var media = new Media(vlc, Path.GetFullPath(Read("NARRAVO_TEST_MP4")), FromType.FromPath);
        player.Media = media;
        Assert.True(player.Play());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while ((player.Time < 500 || player.Length <= 0) && player.State is not VLCState.Error)
            await Task.Delay(100, timeout.Token);
        Assert.True(player.Length > 1000);
        Assert.True(player.Time >= 500);
        Assert.False(player.State == VLCState.Error);
        player.Stop();
    }

    [NativeFixture("NARRAVO_TEST_WHISPER", "NARRAVO_TEST_SPEECH", "NARRAVO_TEST_FFMPEG", "NARRAVO_TEST_FFPROBE")]
    public async Task WhisperCpuAlignsRealSpeechToApprovedText()
    {
        var settings = new StudioSettings
        {
            WhisperModel = Read("NARRAVO_TEST_WHISPER"), Ffmpeg = Read("NARRAVO_TEST_FFMPEG"),
            Ffprobe = Read("NARRAVO_TEST_FFPROBE"), PreferGpu = false
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var speech = new WhisperSpeech(settings);
        var media = new LocalMedia(settings, speech, new Processes());
        var root = Path.Combine(Path.GetTempPath(), "NarravoWhisper-" + Guid.NewGuid().ToString("N"));
        try
        {
            var wav = await File.ReadAllBytesAsync(Read("NARRAVO_TEST_SPEECH"), ct);
            const string text = "The red square appears. Then the blue square takes its place.";
            var asset = await media.PrepareVoiceAsync(wav, text, "local-speech", root, false, ct);
            Assert.True(asset.Samples > 48000);
            Assert.True(asset.Match >= .88, $"Speech match: {asset.Match:P0}");
            Assert.NotEmpty(asset.Alignment);
            Assert.All(asset.Alignment, cue => Assert.InRange(cue.EndMs, cue.StartMs + 1, asset.Samples / 48));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [NativeFixture("NARRAVO_TEST_FFMPEG", "NARRAVO_TEST_FFPROBE")]
    public async Task SmallMeasuredDurationMissUsesPitchPreservingTempoAdjustment()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoTempo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settings = new StudioSettings { Ffmpeg = Read("NARRAVO_TEST_FFMPEG"), Ffprobe = Read("NARRAVO_TEST_FFPROBE"), PreferGpu = false };
            var media = new LocalMedia(settings, new EmptySpeech(), new Processes());
            var path = Path.Combine(root, "voice.wav");
            const long initialSamples = 1_373_760; // 28.62 seconds at 48 kHz
            await File.WriteAllBytesAsync(path, MakeWave((int)initialSamples));
            var staleCachedVoice = new VoiceAsset("tempo", initialSamples * 2, [new Speech("cue", 1000, 2000, "test")], .99);

            var voice = await media.MeasureVoiceAsync(path, staleCachedVoice, default);
            Assert.InRange(voice.Samples, initialSamples - 100, initialSamples + 100);
            var adjusted = await media.AdjustVoiceTempoAsync(path, voice, initialSamples / 1_440_000d, default);

            Assert.InRange(adjusted.Samples, 1_438_000, 1_442_000);
            Assert.True(adjusted.Alignment[0].EndMs > adjusted.Alignment[0].StartMs);
            Assert.True(new FileInfo(path).Length > 44);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [NativeFixture("NARRAVO_TEST_WHISPER", "NARRAVO_TEST_SPEECH", "NARRAVO_TEST_FFMPEG", "NARRAVO_TEST_FFPROBE")]
    public async Task WhisperSpeechBoundsRemoveQuietTtsPaddingAndShiftCaptions()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoSpeechBounds-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settings = new StudioSettings
            {
                WhisperModel = Read("NARRAVO_TEST_WHISPER"), Ffmpeg = Read("NARRAVO_TEST_FFMPEG"),
                Ffprobe = Read("NARRAVO_TEST_FFPROBE"), PreferGpu = false
            };
            var padded = Path.Combine(root, "padded.wav");
            var result = await new Processes().RunAsync(settings.Ffmpeg!, ["-hide_banner", "-nostdin", "-y",
                "-f", "lavfi", "-i", "anoisesrc=color=white:amplitude=0.011:sample_rate=48000:duration=8",
                "-i", Path.GetFullPath(Read("NARRAVO_TEST_SPEECH")),
                "-f", "lavfi", "-i", "anoisesrc=color=white:amplitude=0.011:sample_rate=48000:duration=8",
                "-filter_complex", "[0:a]anull[lead];[1:a]aresample=48000[middle];[2:a]anull[tail];[lead][middle][tail]concat=n=3:v=0:a=1[out]",
                "-map", "[out]", "-ac", "1", "-ar", "48000", "-c:a", "pcm_s16le", padded], root,
                TimeSpan.FromMinutes(1), default);
            Assert.Equal(0, result.Exit);

            var originalProbe = await new Processes().RunAsync(settings.Ffprobe!, ["-v", "error", "-show_entries", "format=duration",
                "-of", "csv=p=0", padded], root, TimeSpan.FromSeconds(20), default);
            Assert.Equal(0, originalProbe.Exit);
            var paddedDurationMs = double.Parse(originalProbe.Output.Trim(), CultureInfo.InvariantCulture) * 1000;

            var media = new LocalMedia(settings, new WhisperSpeech(settings), new Processes());
            const string approved = "The red square appears. Then the blue square takes its place.";
            var voice = await media.PrepareVoiceAsync(await File.ReadAllBytesAsync(padded), approved, "padded", root, false, default);

            output.WriteLine($"Input {paddedDurationMs:F0} ms, output {voice.Samples / 48} ms, match {voice.Match:P0}; cues: {string.Join(" | ", voice.Alignment.Select(c => $"{c.StartMs}-{c.EndMs}:{c.Text}"))}");
            Assert.True(voice.Match >= .88, $"Speech match: {voice.Match:P0}");
            Assert.True(voice.Samples / 48 < paddedDurationMs - 8_000);
            Assert.NotEmpty(voice.Alignment);
            Assert.InRange(voice.Alignment[0].StartMs, 0, 500);
            Assert.All(voice.Alignment, cue => Assert.InRange(cue.EndMs, cue.StartMs + 1, voice.Samples / 48));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [NativeFixture("NARRAVO_TEST_FFMPEG")]
    public async Task CancellingFfmpegStopsTheActiveProcess()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Processes().RunAsync(Read("NARRAVO_TEST_FFMPEG"),
            ["-nostdin", "-re", "-f", "lavfi", "-i", "testsrc2=s=128x72:r=30", "-t", "60", "-f", "null", "-"],
            AppContext.BaseDirectory, TimeSpan.FromMinutes(2), stop.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15));
    }

    [NativeFixture("NARRAVO_TEST_FFMPEG", "NARRAVO_TEST_FFPROBE", "NARRAVO_TEST_CAPCUT_NODE")]
    public async Task CapCutDraftIncludesEditableTracksAndRelinksAfterMoving()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoDraft-" + Guid.NewGuid().ToString("N"));
        var tool = Path.GetDirectoryName(Path.GetDirectoryName(Read("NARRAVO_TEST_CAPCUT_NODE")))!;
        var revision = Artifacts.Under(root, "revision");
        Directory.CreateDirectory(revision);
        try
        {
            var settings = new StudioSettings
            {
                CapCutCli = tool, CapCutDrafts = Artifacts.Under(root, "capcut-store"),
                Ffprobe = Read("NARRAVO_TEST_FFPROBE")
            };
            var processes = new Processes();
            var source = Artifacts.Under(root, "source.mp4");
            var voice = Artifacts.Under(root, "voice.wav");
            var music = Artifacts.Under(root, "music.wav");
            var created = await processes.RunAsync(Read("NARRAVO_TEST_FFMPEG"), ["-v", "error", "-f", "lavfi", "-i",
                "testsrc2=size=640x360:rate=30", "-t", "3", "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", source],
                root, TimeSpan.FromMinutes(1), default);
            Assert.Equal(0, created.Exit);
            await File.WriteAllBytesAsync(voice, MakeWave(96_000));
            await File.WriteAllBytesAsync(music, MakeWave(48_000));
            const string text = "A longer editable phrase needs space for words such as WIDE and still needs to fit in a portrait video.";
            await File.WriteAllTextAsync(Artifacts.Under(revision, "captions.srt"), $"1\n00:00:00,000 --> 00:00:02,000\n{text}\n");
            var info = await new LocalMedia(settings, new WhisperSpeech(settings), processes).ProbeAsync(source, default);
            var project = new Project(Guid.NewGuid(), "CapCut fixture", "source.mp4", source, "", info, DateTimeOffset.UtcNow);
            var timeline = new Timeline("1.0", "", "revision", info.DurationMs, 2000, 1080, 1920, 30, 48000, 60,
                [new TimelineBeat("beat", "voice", 0, 96_000, 0, 60,
                    [new Cut("first", 0, 1000, 0, 30, "fit"), new Cut("second", 1500, 2500, 30, 30, "fit")])]);
            var exporter = new CapCutDrafts(settings, processes);
            var quality = await exporter.BuildAsync(project, source, revision, timeline, new GenerationOptions(Music: music),
                new Dictionary<string, string> { ["voice"] = voice }, 1, default);
            Assert.True(quality.Passed);
            Assert.False(File.Exists(Artifacts.Under(revision, "result.mp4")));
            var exported = Artifacts.Under(root, "exported");
            var moved = Artifacts.Under(root, "moved");
            await exporter.CopyAsync(Artifacts.Under(revision, ICapCutOutput.Folder), exported, [], default);
            Directory.Move(exported, moved);
            await exporter.RelinkAsync(moved, default);
            await exporter.RelinkAsync(moved, default);
            using var metadata = JsonDocument.Parse(await File.ReadAllTextAsync(Artifacts.Under(moved, "draft_meta_info.json")));
            Assert.Equal(root, metadata.RootElement.GetProperty("draft_root_path").GetString());
            using var draft = JsonDocument.Parse(await File.ReadAllTextAsync(Artifacts.Under(moved, "draft_content.json")));
            var tracks = draft.RootElement.GetProperty("tracks").EnumerateArray().ToArray();
            Assert.Equal(new[] { "Source cuts", "Narration", "Music", "Captions" },
                tracks.Select(t => t.GetProperty("name").GetString()));
            Assert.Equal(2, tracks[0].GetProperty("segments").GetArrayLength());
            Assert.Equal(2, tracks[2].GetProperty("segments").GetArrayLength());
            var materials = draft.RootElement.GetProperty("materials");
            var media = materials.GetProperty("videos").EnumerateArray().Concat(materials.GetProperty("audios").EnumerateArray());
            Assert.All(media, asset =>
            {
                var path = asset.GetProperty("path").GetString()!;
                Assert.StartsWith(moved + Path.DirectorySeparatorChar, path);
                Assert.True(File.Exists(path));
            });
            var caption = materials.GetProperty("texts")[0];
            using var captionContent = JsonDocument.Parse(caption.GetProperty("content").GetString()!);
            var lines = captionContent.RootElement.GetProperty("text").GetString()!.Split('\n');
            Assert.InRange(lines.Length, 2, 3);
            Assert.Equal(text, string.Join(' ', lines));
            Assert.InRange(caption.GetProperty("font_size").GetDouble(), 6, 12);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [NativeFixture("NARRAVO_TEST_FFMPEG", "NARRAVO_TEST_FFPROBE")]
    public async Task SmartCropFilterProducesDecodedPortraitRender()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoSmartCrop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "landscape.mp4");
        var output = Path.Combine(root, "revision");
        var audio = Path.Combine(root, "narration", "voice.wav");
        var settings = new StudioSettings { Ffmpeg = Read("NARRAVO_TEST_FFMPEG"), Ffprobe = Read("NARRAVO_TEST_FFPROBE"), PreferGpu = false };
        var processes = new Processes();
        try
        {
            var created = await processes.RunAsync(settings.Ffmpeg!, ["-v", "error", "-f", "lavfi", "-i",
                "testsrc2=size=640x360:rate=30", "-t", "3", "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source],
                root, TimeSpan.FromMinutes(1), default);
            Assert.Equal(0, created.Exit);
            Directory.CreateDirectory(Path.GetDirectoryName(audio)!);
            await File.WriteAllBytesAsync(audio, MakeWave(96_000));
            var info = await new LocalMedia(settings, new WhisperSpeech(settings), processes).ProbeAsync(source, default);
            var project = new Project(Guid.NewGuid(), "Smart crop fixture", "landscape.mp4", source, new string('a', 64), info, DateTimeOffset.UtcNow);
            var cut = new Cut("scene-1", 0, 2000, 0, 60, "smart", .75, .5, .82, false,
                [new CropKeyframe(0, .2, .5, .82), new CropKeyframe(1000, .8, .5, .8)]);
            var timeline = new Timeline("1.0", project.SourceHash, "revision", info.DurationMs, 2000, 1080, 1920, 30, 48000, 60,
                [new TimelineBeat("beat-1", "voice-1", 0, 96_000, 0, 60, [cut])]);
            var media = new LocalMedia(settings, new WhisperSpeech(settings), processes);
            var qc = await media.RenderAsync(source, output, timeline, new GenerationOptions(30, true, Captions: "Off"),
                new Dictionary<string, string> { ["voice-1"] = audio }, 0, null, default);
            Assert.True(qc.Passed, string.Join(" ", qc.Warnings));
            Assert.Equal((1080, 1920), (qc.Media.Width, qc.Media.Height));
            Assert.Equal(60, qc.Media.VideoFrames);
            Assert.True(File.Exists(Path.Combine(output, "result.mp4")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [NativeFixture("NARRAVO_TEST_FFMPEG", "NARRAVO_TEST_FFPROBE")]
    public async Task VisualRevisionServiceRendersEditedMp4AndPreservesOriginalWithFfmpeg()
    {
        var root = Path.Combine(Path.GetTempPath(), "NarravoRealRevision-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var data = Path.Combine(root, "data");
        var workspaceRoot = Path.Combine(root, "workspace");
        var source = Path.Combine(root, "owned-fixture.mp4");
        var settings = new StudioSettings { Ffmpeg = Read("NARRAVO_TEST_FFMPEG"), Ffprobe = Read("NARRAVO_TEST_FFPROBE"), PreferGpu = false };
        var processes = new Processes();
        try
        {
            var generated = await processes.RunAsync(settings.Ffmpeg!, ["-v", "error", "-f", "lavfi", "-i",
                "testsrc2=size=640x360:rate=30", "-t", "4", "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source],
                root, TimeSpan.FromMinutes(1), default);
            Assert.Equal(0, generated.Exit);
            var media = new LocalMedia(settings, new WhisperSpeech(settings), processes);
            var info = await media.ProbeAsync(source, default);
            var store = new NarravoStudio.Infrastructure.Workspace(data, workspaceRoot);
            await store.InitializeAsync(default);
            var sourceRelative = "source/original.mp4";
            var project = new Project(Guid.NewGuid(), "Generated revision fixture", "original.mp4", sourceRelative,
                await Artifacts.HashAsync(source, default), info, DateTimeOffset.UtcNow);
            var projectPath = store.ProjectPath(project.Id);
            Directory.CreateDirectory(Artifacts.Under(projectPath, "source"));
            File.Copy(source, Artifacts.Under(projectPath, sourceRelative));
            await store.SaveAsync(project, default);

            var options = new GenerationOptions(6, true, Captions: "Off");
            var original = new Job(Guid.NewGuid(), project.Id, options, false, JobStatus.Completed, Stage.Quality, DateTimeOffset.UtcNow);
            await store.SaveAsync(original, default);
            var story = new Story("1.0", "ready", 2000, "en", "Fixture", "Synthetic revision fixture",
                [new Beat("beat-1", "Synthetic speech fixture.", ["event-1"], [new CandidateClip("scene-a", 0, 2000)], .8)], []);
            var voiceAssetId = "voice-fixture";
            var timeline = new Timeline("1.0", project.SourceHash, original.Id.ToString("N"), info.DurationMs, 2000,
                1080, 1920, 30, 48000, 60,
                [new TimelineBeat("beat-1", voiceAssetId, 0, 96_000, 0, 60,
                    [new Cut("scene-a", 0, 2000, 0, 60, "fit")])]);
            var prior = Artifacts.Under(projectPath, Studio.Revision(original.Id));
            Directory.CreateDirectory(prior);
            var originalOutput = Artifacts.Under(prior, "result.mp4");
            var wav = Path.Combine(root, "voice.wav");
            await File.WriteAllBytesAsync(wav, MakeWave(96_000));
            await File.WriteAllBytesAsync(originalOutput, [1, 2, 3]);
            var originalHash = await Artifacts.HashAsync(originalOutput, default);
            await Artifacts.WriteAsync(Artifacts.Under(prior, "qc.json"),
                new Quality("1.0", true, info, 1, 0, originalHash, "fixture", [], -16, -2), default);
            await Artifacts.WriteAsync(Artifacts.Under(prior, "script.json"), story, default);
            await Artifacts.WriteAsync(Artifacts.Under(prior, "timeline.json"), timeline, default);
            await File.WriteAllTextAsync(Artifacts.Under(prior, "captions.srt"), string.Empty);
            await File.WriteAllTextAsync(Artifacts.Under(prior, "captions.ass"), string.Empty);
            var narration = Artifacts.Under(projectPath, "narration");
            var voice = Artifacts.Under(narration, voiceAssetId);
            await Artifacts.CachedAsync<VoiceAsset>(narration, voiceAssetId, async () =>
            {
                Directory.CreateDirectory(voice);
                File.Copy(wav, Artifacts.Under(voice, "voice.wav"));
                return (new VoiceAsset(voiceAssetId, 96_000, [new Speech("speech-1", 0, 2000, "Synthetic speech fixture.")], 1), ["voice.wav"]);
            }, default);
            var originalTimeline = timeline with { RevisionId = original.Id.ToString("N") };
            var originalQuality = await media.RenderAsync(Artifacts.Under(projectPath, sourceRelative), prior, originalTimeline,
                options, new Dictionary<string, string> { [voiceAssetId] = Artifacts.Under(voice, "voice.wav") }, 0, null, default);
            originalHash = await Artifacts.HashAsync(originalOutput, default);
            await Artifacts.WriteAsync(Artifacts.Under(prior, "qc.json"), originalQuality, default);

            var studio = new Studio(store, media, null!, settings);
            var changed = Editing.Trim(timeline, "beat-1", 0, 500, 2500);
            changed = Editing.Replace(changed, "beat-1", 0, new CandidateClip("scene-b", 2000, 4000));
            var revised = await studio.RenderVisualEditAsync(original, story, changed, null, default);

            Assert.Equal(JobStatus.Completed, revised.Status);
            Assert.NotEqual(original.Id, revised.Id);
            Assert.Equal(originalHash, await Artifacts.HashAsync(originalOutput, default));
            var childRoot = Artifacts.Under(projectPath, Studio.Revision(revised.Id));
            var childQuality = await Artifacts.ReadAsync<Quality>(Artifacts.Under(childRoot, "qc.json"), default);
            Assert.True(childQuality.Passed);
            Assert.Equal(60, childQuality.Media.VideoFrames);
            Assert.Equal((1080, 1920), (childQuality.Media.Width, childQuality.Media.Height));
            Assert.Equal("scene-b", (await Artifacts.ReadAsync<Timeline>(Artifacts.Under(childRoot, "timeline.json"), default)).Segments[0].Clips[0].SceneId);
            Assert.Empty(await store.UsageAsync(default));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [NativeFixture("NARRAVO_TEST_FFMPEG", "NARRAVO_TEST_SMART_CROP_VIDEO")]
    public async Task SmartCropSamplesLocalSourceOfflineAndReportsConfidentShots()
    {
        var video = Path.GetFullPath(Read("NARRAVO_TEST_SMART_CROP_VIDEO"));
        var ffmpeg = Read("NARRAVO_TEST_FFMPEG");
        var root = Path.Combine(Path.GetTempPath(), "NarravoCropSamples-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "frames"));
        var process = new Processes();
        var timestamps = new long[] { 15_000, 120_000, 300_000, 600_000, 900_000, 1_200_000, 1_500_000 };
        try
        {
            var scenes = new List<Scene>();
            foreach (var (timestamp, index) in timestamps.Select((time, index) => (time, index)))
            {
                var image = Path.Combine(root, "frames", $"sample-{index}.jpg");
                var result = await process.RunAsync(ffmpeg, ["-v", "error", "-ss", (timestamp / 1000d).ToString("0.###",
                    System.Globalization.CultureInfo.InvariantCulture), "-i", video, "-frames:v", "1", "-vf",
                    "scale=640:480:force_original_aspect_ratio=decrease:force_divisible_by=2", "-q:v", "6", "-y", image],
                    root, TimeSpan.FromMinutes(1), default);
                Assert.Equal(0, result.Exit);
                scenes.Add(new Scene($"sample-shot-{index}", timestamp, timestamp + 1000,
                    [new Frame($"sample-frame-{index}", timestamp, $"frames/sample-{index}.jpg", "test")], []));
            }
            var tracker = new FaceCropTracker(Path.Combine(AppContext.BaseDirectory, "Models", "haarcascade_frontalface_alt2.xml"));
            var anchors = await tracker.AnalyzeAsync(root, scenes.ToArray(), 9d / 16, default);
            Assert.Equal(timestamps.Length, anchors.Length);
            Assert.All(anchors, anchor => Assert.InRange(anchor.X, 0, 1));
            Assert.All(anchors, anchor => Assert.InRange(anchor.Y, 0, 1));
            Assert.Contains(anchors, anchor => anchor.Confidence >= .6);
            output.WriteLine($"Local-only crop smoke: {anchors.Count(anchor => anchor.Confidence >= .6)} of {anchors.Length} sampled shots reached confidence threshold; no media was uploaded.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [NativeFixture("NARRAVO_TEST_FFMPEG", "NARRAVO_TEST_FFPROBE", "NARRAVO_TEST_SMART_CROP_VIDEO")]
    public async Task TargetedReviewClipIsBoundedAndKeepsOnlyLocalVideoEvidence()
    {
        var ffmpeg = Read("NARRAVO_TEST_FFMPEG");
        var ffprobe = Read("NARRAVO_TEST_FFPROBE");
        var source = Path.GetFullPath(Read("NARRAVO_TEST_SMART_CROP_VIDEO"));
        var root = Path.Combine(Path.GetTempPath(), "NarravoTargetedClip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settings = new StudioSettings { Ffmpeg = ffmpeg, Ffprobe = ffprobe, PreferGpu = false };
            var media = new LocalMedia(settings, new WhisperSpeech(settings), new Processes());
            var outputPath = Path.Combine(root, "review.mp4");

            await media.ExtractReviewClipAsync(source, 1_000, 7_000, outputPath, default);

            var info = new FileInfo(outputPath);
            Assert.InRange(info.Length, 128, 8L << 20);
            var probe = await media.ProbeAsync(outputPath, default);
            Assert.InRange(probe.DurationMs, 5_500, 6_500);
            Assert.False(probe.HasAudio);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    static byte[] MakeWave(int samples)
    {
        var bytes = new byte[checked(44 + samples * 2)];
        "RIFF"u8.CopyTo(bytes);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), 48_000);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), 96_000);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 16);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), samples * 2);
        for (var i = 0; i < samples; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(44 + i * 2), (short)(Math.Sin(i * 2 * Math.PI * 440 / 48_000) * 8000));
        return bytes;
    }

    static string Read(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException(name);

    sealed class EmptySpeech : ISpeech
    {
        public Task<Speech[]> TranscribeAsync(string wav, string language, CancellationToken ct) => Task.FromResult(Array.Empty<Speech>());
    }

    sealed class NativeFixtureAttribute : FactAttribute
    {
        public NativeFixtureAttribute(params string[] settings)
        {
            if (settings.Any(name => !File.Exists(Environment.GetEnvironmentVariable(name))))
                Skip = "Provide the native fixture paths described in the Phase 1 verification instructions.";
        }
    }
}
