using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NarravoStudio.Domain;

namespace NarravoStudio.Application;

public static partial class Editing
{
    public const int SamplesPerFrame = 1600;

    /// <summary>Changes a single source interval without changing output frame or audio scheduling.</summary>
    public static Timeline Trim(Timeline timeline, string segmentId, int cutIndex, long sourceStartMs, long sourceEndMs)
    {
        var segmentIndex = Array.FindIndex(timeline.Segments, s => s.SegmentId == segmentId);
        if (segmentIndex < 0) throw new StudioException(Failure.InvalidInput, "Select a valid storyboard segment.");
        var segment = timeline.Segments[segmentIndex];
        if (cutIndex < 0 || cutIndex >= segment.Clips.Length)
            throw new StudioException(Failure.InvalidInput, "Select a valid source clip.");
        var cut = segment.Clips[cutIndex];
        if (sourceStartMs < 0 || sourceEndMs > timeline.SourceDurationMs || sourceEndMs <= sourceStartMs ||
            Math.Abs((sourceEndMs - sourceStartMs) * 30 - cut.OutputFrameCount * 1000L) > 1_000)
            throw new StudioException(Failure.InvalidInput, "The source range must be valid and close to the clip's scheduled duration.");
        var clips = (Cut[])segment.Clips.Clone();
        clips[cutIndex] = cut with { SourceStartMs = sourceStartMs, SourceEndMs = sourceEndMs };
        var segments = (TimelineBeat[])timeline.Segments.Clone();
        segments[segmentIndex] = segment with { Clips = clips };
        return timeline with { Segments = segments };
    }

    /// <summary>Shortens one source shot and fills the same beat duration with a distinct unused candidate shot.</summary>
    public static Timeline SplitCut(Timeline timeline, string segmentId, int cutIndex, string firstSceneId,
        long firstStartMs, long firstEndMs, CandidateClip continuation)
    {
        var segmentIndex = Array.FindIndex(timeline.Segments, s => s.SegmentId == segmentId);
        if (segmentIndex < 0) throw new StudioException(Failure.InvalidInput, "Select a valid storyboard segment.");
        var segment = timeline.Segments[segmentIndex];
        if (cutIndex < 0 || cutIndex >= segment.Clips.Length)
            throw new StudioException(Failure.InvalidInput, "Select a valid source clip.");
        var prior = segment.Clips[cutIndex];
        if (string.IsNullOrWhiteSpace(firstSceneId) || firstStartMs < 0 || firstEndMs > timeline.SourceDurationMs ||
            firstEndMs <= firstStartMs || string.IsNullOrWhiteSpace(continuation.SceneId) || continuation.SceneId == firstSceneId ||
            continuation.StartMs < 0 || continuation.EndMs > timeline.SourceDurationMs || continuation.EndMs <= continuation.StartMs)
            throw new StudioException(Failure.InvalidInput, "The shortened and continuation source ranges must be valid and use different scenes.");
        var firstFrames = checked((int)Math.Round((firstEndMs - firstStartMs) * 30d / 1000, MidpointRounding.AwayFromZero));
        var remainingFrames = checked((int)prior.OutputFrameCount - firstFrames);
        if (firstFrames < 15 || remainingFrames < 15 ||
            Math.Abs((firstEndMs - firstStartMs) * 30 - firstFrames * 1000L) > 1_000)
            throw new StudioException(Failure.InvalidInput, "Keep at least half a second in both the shortened shot and its replacement shot.");
        var remainingMs = (remainingFrames * 1000L + 29) / 30;
        if (continuation.EndMs - continuation.StartMs < remainingMs - 34)
            throw new StudioException(Failure.InvalidInput, "The replacement shot is shorter than the freed output duration.");
        var continuationEnd = continuation.StartMs + remainingMs;
        foreach (var item in timeline.Segments.SelectMany((beat, beatIndex) => beat.Clips
            .Select((cut, clipIndex) => (Cut: cut, BeatIndex: beatIndex, ClipIndex: clipIndex))))
            if ((item.BeatIndex != segmentIndex || item.ClipIndex != cutIndex) &&
                continuation.StartMs < item.Cut.SourceEndMs && continuationEnd > item.Cut.SourceStartMs)
                throw new StudioException(Failure.InvalidInput, "The continuation overlaps source footage already used in this edit.");
        var first = prior with { SceneId = firstSceneId, SourceStartMs = firstStartMs, SourceEndMs = firstEndMs,
            OutputFrameCount = firstFrames, CropMode = "fit", CropX = .5, CropY = .5, CropConfidence = 0, CropManual = false, CropPath = [] };
        var second = new Cut(continuation.SceneId, continuation.StartMs, continuationEnd, prior.OutputStartFrame + firstFrames,
            remainingFrames, "fit");
        var clips = segment.Clips.ToList();
        clips[cutIndex] = first;
        clips.Insert(cutIndex + 1, second);
        var segments = (TimelineBeat[])timeline.Segments.Clone();
        segments[segmentIndex] = segment with { Clips = clips.ToArray() };
        return timeline with { Segments = segments };
    }

    /// <summary>Replaces the selected source clip while retaining its exact output schedule.</summary>
    public static Timeline Replace(Timeline timeline, string segmentId, int cutIndex, CandidateClip replacement)
    {
        var segmentIndex = Array.FindIndex(timeline.Segments, s => s.SegmentId == segmentId);
        if (segmentIndex < 0) throw new StudioException(Failure.InvalidInput, "Select a valid storyboard segment.");
        var segment = timeline.Segments[segmentIndex];
        if (cutIndex < 0 || cutIndex >= segment.Clips.Length || string.IsNullOrWhiteSpace(replacement.SceneId) ||
            replacement.StartMs < 0 || replacement.EndMs > timeline.SourceDurationMs || replacement.EndMs <= replacement.StartMs)
            throw new StudioException(Failure.InvalidInput, "The replacement source range is invalid.");
        var prior = segment.Clips[cutIndex];
        var duration = prior.OutputFrameCount * 1000L / 30;
        var end = Math.Min(replacement.EndMs, replacement.StartMs + duration);
        if (end <= replacement.StartMs || end - replacement.StartMs < duration - 34)
            throw new StudioException(Failure.InvalidInput, "The replacement shot is shorter than the scheduled clip.");
        var clips = (Cut[])segment.Clips.Clone();
        clips[cutIndex] = prior with { SceneId = replacement.SceneId, SourceStartMs = replacement.StartMs, SourceEndMs = end };
        var segments = (TimelineBeat[])timeline.Segments.Clone();
        segments[segmentIndex] = segment with { Clips = clips };
        return timeline with { Segments = segments };
    }

    public static Timeline Build(Project project, Job job, Story story, VoiceAsset[] voices, CropAnchor[]? cropAnchors = null)
    {
        if (voices.Length != story.Segments.Length || voices.Any(v => v.Samples <= 0))
            throw new StudioException(Failure.NeedsReview, "Narration audio is incomplete.");

        long cumulative = 0;
        long previousFrame = 0;
        var scheduled = new List<TimelineBeat>();
        var used = new List<(long Start, long End)>();
        var anchors = (cropAnchors ?? []).Where(a => double.IsFinite(a.X) && double.IsFinite(a.Y) &&
            a.X is >= 0 and <= 1 && a.Y is >= 0 and <= 1).GroupBy(a => a.SceneId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.Confidence).First());
        for (var i = 0; i < voices.Length; i++)
        {
            var startSample = cumulative;
            cumulative = checked(cumulative + voices[i].Samples + (i + 1 == voices.Length ? 0 : 5760));
            var endFrame = (cumulative + SamplesPerFrame - 1) / SamplesPerFrame;
            var frame = previousFrame;
            long availableFootageFrames = 0;
            var cuts = new List<Cut>();
            var ranges = story.Segments[i].CandidateClips.OrderBy(c => c.StartMs).ToArray();
            foreach (var clip in ranges)
            {
                var start = clip.StartMs;
                var stop = clip.EndMs;
                var unavailable = used.Where(r => r.Start < stop && r.End > start).OrderBy(r => r.Start).ToArray();
                foreach (var (left, right) in unavailable.Append((Start: stop, End: stop)))
                {
                    var limit = Math.Min(left, stop);
                    var availableFrames = Math.Max(0, (limit - start) * 30 / 1000);
                    var frames = Math.Min(availableFrames, endFrame - frame);
                    if (frames > 0)
                    {
                        availableFootageFrames += frames;
                        var end = start + (frames * 1000 + 29) / 30;
                        anchors.TryGetValue(clip.SceneId, out var anchor);
                        var smart = job.Options.Portrait && project.Media.Width > project.Media.Height && anchor is { Confidence: >= .6 };
                        var cropPath = smart && anchor!.Track is not null
                            ? anchor.Track.Where(p => p.SourceMs >= start && p.SourceMs < end).Take(16).ToArray()
                            : [];
                        cuts.Add(new Cut(clip.SceneId, start, end, frame, frames, smart ? "smart" : "fit",
                            smart ? anchor!.X : .5, smart ? anchor!.Y : .5, smart ? anchor!.Confidence : 0, false, cropPath));
                        used.Add((start, end));
                        frame += frames;
                    }
                    start = Math.Max(start, right);
                    if (frame == endFrame) break;
                }
                if (frame == endFrame) break;
            }
            // A small source-window deficit can be caused by 30 fps rounding or the
            // estimated-to-measured voice difference. Repeat only a short tail excerpt;
            // larger shortages still go through the evidence-linked script repair loop.
            var missingFrames = endFrame - frame;
            if (missingFrames is > 0 and <= 45 && cuts.Count > 0)
            {
                var prior = cuts[^1];
                var repeatMs = (missingFrames * 1000L + 29) / 30;
                if (prior.SourceEndMs - prior.SourceStartMs >= repeatMs)
                {
                    cuts.Add(prior with
                    {
                        SourceStartMs = prior.SourceEndMs - repeatMs,
                        OutputStartFrame = frame,
                        OutputFrameCount = missingFrames,
                        CropPath = []
                    });
                    availableFootageFrames += missingFrames;
                    frame = endFrame;
                }
            }
            if (frame != endFrame)
                throw new StudioException(Failure.InsufficientEvidence,
                    $"Beat {story.Segments[i].SegmentId} needs {(endFrame - previousFrame) / 30d:F1} seconds of measured narration but has only {availableFootageFrames / 30d:F1} seconds of distinct, unused candidate footage. Shorten this beat or add relevant unused scenes tied to its cited events.");
            scheduled.Add(new TimelineBeat(story.Segments[i].SegmentId, voices[i].AudioAssetId, startSample,
                voices[i].Samples, previousFrame, endFrame - previousFrame, cuts.ToArray()));
            previousFrame = endFrame;
        }

        return new Timeline("1.0", project.SourceHash, job.Id.ToString("N"), project.Media.DurationMs, job.Options.TargetMs,
            job.Options.Width, job.Options.Height, 30, 48000, previousFrame, scheduled.ToArray());
    }

    public static Timeline SetManualCropAnchor(Timeline timeline, string segmentId, int cutIndex, double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || x is < 0 or > 1 || y is < 0 or > 1)
            throw new StudioException(Failure.InvalidInput, "Crop anchors must be between 0 and 1.");
        var segmentIndex = Array.FindIndex(timeline.Segments, s => s.SegmentId == segmentId);
        if (segmentIndex < 0 || cutIndex < 0 || cutIndex >= timeline.Segments[segmentIndex].Clips.Length)
            throw new StudioException(Failure.InvalidInput, "Select a valid storyboard clip.");
        var segment = timeline.Segments[segmentIndex];
        var clips = (Cut[])segment.Clips.Clone();
        clips[cutIndex] = clips[cutIndex] with { CropMode = "smart", CropX = x, CropY = y, CropConfidence = 1, CropManual = true, CropPath = [] };
        var segments = (TimelineBeat[])timeline.Segments.Clone();
        segments[segmentIndex] = segment with { Clips = clips };
        return timeline with { Segments = segments };
    }

    public static Timeline SetCropFit(Timeline timeline, string segmentId, int cutIndex)
    {
        var segmentIndex = Array.FindIndex(timeline.Segments, s => s.SegmentId == segmentId);
        if (segmentIndex < 0 || cutIndex < 0 || cutIndex >= timeline.Segments[segmentIndex].Clips.Length)
            throw new StudioException(Failure.InvalidInput, "Select a valid storyboard clip.");
        var segment = timeline.Segments[segmentIndex];
        var clips = (Cut[])segment.Clips.Clone();
        clips[cutIndex] = clips[cutIndex] with { CropMode = "fit", CropX = .5, CropY = .5, CropConfidence = 0, CropManual = false, CropPath = [] };
        var segments = (TimelineBeat[])timeline.Segments.Clone();
        segments[segmentIndex] = segment with { Clips = clips };
        return timeline with { Segments = segments };
    }

    public static bool WithinTarget(long actualMs, long targetMs) =>
        Math.Abs(actualMs - targetMs) <= Math.Max(1000, targetMs / 50);

    public static int ChooseAutomaticDurationSeconds(bool portrait, Scene[] scenes, AnalysisEvent[] events)
    {
        var minimum = 30;
        var maximum = portrait ? 180 : 600;
        var relevantSceneIds = events.Where(e => e.Certainty != "unknown" && e.Confidence >= .55)
            .SelectMany(e => e.SceneIds).ToHashSet(StringComparer.Ordinal);
        var intervals = scenes.Where(s => relevantSceneIds.Contains(s.SceneId)).OrderBy(s => s.StartMs).ToArray();
        long coveredMs = 0;
        long start = -1, end = -1;
        foreach (var scene in intervals)
        {
            if (start < 0) { start = scene.StartMs; end = scene.EndMs; continue; }
            if (scene.StartMs <= end) end = Math.Max(end, scene.EndMs);
            else { coveredMs = checked(coveredMs + end - start); start = scene.StartMs; end = scene.EndMs; }
        }
        if (start >= 0) coveredMs = checked(coveredMs + end - start);

        var availableSeconds = (int)Math.Floor(coveredMs / 15_000d) * 15;
        if (availableSeconds < minimum)
            throw new StudioException(Failure.InsufficientEvidence,
                $"Automatic length found about {Math.Max(0, availableSeconds)} seconds of usable, analyzed footage. This format needs at least {minimum} seconds; choose a shorter format or a manual target.");
        // Prefer a target below available evidence; fall back to the format minimum when that is all the source supports.
        var evidenceSeconds = Math.Max(minimum, (int)Math.Floor(availableSeconds * .8 / 15d) * 15);
        return Math.Min(maximum, evidenceSeconds);
    }

    public static int FitAutomaticDurationSeconds(int words, int wordsPerMinute, int availableSeconds)
    {
        if (words < 1 || wordsPerMinute < 1 || availableSeconds < 30)
            throw new StudioException(Failure.InsufficientEvidence,
                "Automatic duration cannot fit this narration into the analyzed footage.");
        var spokenSeconds = (int)Math.Ceiling(words * 60d / wordsPerMinute);
        var roundedSeconds = checked((int)Math.Ceiling(spokenSeconds / 15d) * 15);
        return Math.Clamp(roundedSeconds, 30, Math.Min(600, availableSeconds));
    }

    public static int FitWordBudget(int words, long targetMs, long measuredMs, int minimumWords, int maximumWords)
    {
        if (words < 1 || targetMs < 1 || measuredMs < 1 || minimumWords < 1 || maximumWords < minimumWords)
            throw new ArgumentOutOfRangeException(nameof(words), "Narration duration and word-budget inputs must be positive and ordered.");
        return Math.Clamp((int)Math.Round(words * (double)targetMs / measuredMs), minimumWords, maximumWords);
    }

    public static (int[] Map, double Match) Align(string[] actual, string[] expected)
    {
        static string Normalize(string s) => Token().Replace(s.ToLowerInvariant(), "");
        var a = actual.Select(Normalize).ToArray();
        var b = expected.Select(Normalize).ToArray();
        var score = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        for (var j = b.Length - 1; j >= 0; j--)
            score[i, j] = a[i] == b[j] && a[i].Length > 0 ? 1 + score[i + 1, j + 1] :
                Math.Max(score[i + 1, j], score[i, j + 1]);
        var map = Enumerable.Repeat(-1, a.Length).ToArray();
        for (int i = 0, j = 0; i < a.Length && j < b.Length;)
        {
            if (a[i] == b[j] && a[i].Length > 0) map[i++] = j++;
            else if (score[i + 1, j] >= score[i, j + 1]) i++;
            else j++;
        }
        return (map, (double)score[0, 0] / Math.Max(1, Math.Max(a.Length, b.Length)));
    }

    public static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public static async Task<int> CaptionsAsync(string directory, Timeline timeline, VoiceAsset[] voices, string preset,
        CancellationToken ct, CaptionDesign? design = null, CaptionTextOverride[]? overrides = null)
    {
        design ??= new CaptionDesign();
        if (!design.IsValid) throw new StudioException(Failure.InvalidInput, "Caption font, color, or safe-area setting is invalid.");
        var rgb = Convert.ToUInt32(design.TextColor.AsSpan(1).ToString(), 16);
        var assColor = $"&H00{rgb & 0xFF:X2}{(rgb >> 8) & 0xFF:X2}{(rgb >> 16) & 0xFF:X2}";
        var margin = timeline.Width * design.SafeAreaPercent / 100;
        var verticalMargin = timeline.Height * design.SafeAreaPercent / 100;
        var overrideMap = (overrides ?? []).ToDictionary(o => (o.SegmentId, o.SpeechId), o => o.Text);
        var srt = new StringBuilder();
        var ass = new StringBuilder($"""
            [Script Info]
            ScriptType: v4.00+
            PlayResX: {timeline.Width}
            PlayResY: {timeline.Height}
            WrapStyle: 0
            [V4+ Styles]
            Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
            Style: Narration,{design.FontName},{timeline.Width / (preset == "Minimal" ? 29 : 23)},{assColor},&H00FFFFFF,&H00000000,&H80000000,-1,0,0,0,100,100,0,0,1,3,1,2,{margin},{margin},{verticalMargin},1
            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            """).AppendLine();
        long last = 0;
        var count = 0;
        void AddCaption(long start, long end, string text, string? karaoke = null)
        {
            if (end - start < 30) return;
            last = end;
            var wrapped = Wrap(text.Replace('\r', ' ').Replace('\n', ' ').Trim(), timeline.Width < timeline.Height ? 30 : 48);
            srt.AppendLine((++count).ToString(CultureInfo.InvariantCulture))
                .AppendLine($"{Srt(start)} --> {Srt(end)}").AppendLine(wrapped).AppendLine();
            ass.AppendLine($"Dialogue: 0,{Ass(start)},{Ass(end)},Narration,,0,0,0,,{karaoke ?? AssText(wrapped)}");
        }
        for (var i = 0; i < voices.Length; i++)
        {
            var offset = timeline.Segments[i].AudioStartSample / 48;
            var limit = offset + voices[i].Samples / 48;
            var alignment = voices[i].Alignment;
            var karaokeReady = design.HighlightWords && voices[i].Match >= .92 && alignment.Length > 1 &&
                alignment.All(cue => Words(cue.Text).Length == 1 && cue.EndMs > cue.StartMs);
            if (karaokeReady)
            {
                for (var begin = 0; begin < alignment.Length;)
                {
                    var finish = begin + 1;
                    while (finish < alignment.Length && finish - begin < 6 &&
                        alignment[finish].StartMs - alignment[finish - 1].EndMs <= 350) finish++;
                    var group = alignment[begin..finish];
                    var start = Math.Max(last, offset + group[0].StartMs);
                    var end = Math.Min(limit, offset + group[^1].EndMs);
                    var items = group.Select(cue => (Cue: cue,
                        Text: overrideMap.GetValueOrDefault((timeline.Segments[i].SegmentId, cue.Id), cue.Text))).ToArray();
                    var phrase = string.Join(' ', items.Select(item => item.Text.Trim()));
                    var karaoke = string.Join(' ', items.Select(item =>
                    {
                        var words = Words(item.Text);
                        var duration = Math.Max(1, (item.Cue.EndMs - item.Cue.StartMs) / Math.Max(1, words.Length) / 10);
                        return string.Join(' ', words.Select(word => $"{{\\k{duration}}}{AssText(word)}"));
                    }));
                    AddCaption(start, end, phrase, karaoke);
                    begin = finish;
                }
            }
            else
            {
                foreach (var cue in alignment)
                {
                    var start = Math.Max(last, offset + cue.StartMs);
                    var end = Math.Min(limit, offset + cue.EndMs);
                    var text = overrideMap.GetValueOrDefault((timeline.Segments[i].SegmentId, cue.Id), cue.Text);
                    AddCaption(start, end, text);
                }
            }
        }
        await Artifacts.WriteBytesAsync(Path.Combine(directory, "captions.srt"), Encoding.UTF8.GetBytes(srt.ToString()), ct);
        await Artifacts.WriteBytesAsync(Path.Combine(directory, "captions.ass"), Encoding.UTF8.GetBytes(ass.ToString()), ct);
        return count;
    }

    static string Wrap(string value, int columns)
    {
        var words = Words(value);
        if (value.Length <= columns || words.Length < 2) return value;
        var best = Enumerable.Range(1, words.Length - 1)
            .MinBy(i => Math.Abs(string.Join(' ', words.Take(i)).Length - string.Join(' ', words.Skip(i)).Length));
        return string.Join(' ', words.Take(best)) + "\n" + string.Join(' ', words.Skip(best));
    }

    static string Srt(long ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);
    static string Ass(long ms) => TimeSpan.FromMilliseconds(ms).ToString(@"h\:mm\:ss\.ff", CultureInfo.InvariantCulture);
    public static string AssText(string text) => text.Replace("\\", "⧵").Replace("{", "｛").Replace("}", "｝").Replace("\n", "\\N");

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex Token();
}

