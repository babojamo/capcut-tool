namespace NarravoStudio.Domain;

public static class Validation
{
    static bool Text(string? value, int limit = 1200) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= limit && !value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));
    static bool Score(double value) => value is >= 0 and <= 1;
    static bool Unique(IEnumerable<string> ids) => ids.All(id => Text(id, 100)) && ids.Distinct(StringComparer.Ordinal).Count() == ids.Count();
    static void Require(bool ok, string message)
    {
        if (!ok) throw new StudioException(Failure.InvalidProviderResponse, message);
    }

    public static void Manifest(SceneManifest manifest, Speech[] transcript)
    {
        Require(manifest.SchemaVersion == "1.0" && manifest.SourceDurationMs > 0 && Text(manifest.SourceId) &&
            manifest.Scenes.Length > 0 && Unique(manifest.Scenes.Select(s => s.SceneId)) &&
            Unique(manifest.Scenes.SelectMany(s => s.Frames).Select(f => f.FrameId)) &&
            Unique(transcript.Select(s => s.Id)), "Invalid scene manifest.");
        long position = 0;
        foreach (var scene in manifest.Scenes)
        {
            Require(scene.StartMs == position && scene.EndMs > position && scene.Frames.Length > 0 &&
                scene.Frames.All(f => f.SourceMs >= scene.StartMs && f.SourceMs < scene.EndMs &&
                    f.Sha256.Length == 64 && f.Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) &&
                scene.TranscriptIds.All(id => transcript.Any(t => t.Id == id && t.StartMs < scene.EndMs && t.EndMs > scene.StartMs)),
                "Scene coverage or evidence is invalid.");
            position = scene.EndMs;
        }
        Require(position == manifest.SourceDurationMs && transcript.All(t => t.StartMs >= 0 && t.EndMs > t.StartMs &&
            t.EndMs <= position && Text(t.Text, 8000)), "Evidence exceeds the source bounds.");
    }

    public static void Analysis(Analysis value, string batchId, Scene[] scenes, Speech[]? speech = null)
    {
        Require(value.SchemaVersion == "1.0" && value.BatchId == batchId && Text(value.Summary, 4000) &&
            value.Events is { Length: <= 80 } && Unique(value.Events.Select(e => e.EventId)) &&
            value.Warnings is { Length: <= 30 } && value.Warnings.All(w => Text(w)), "Invalid batch metadata.");
        var issues = new List<string>();
        foreach (var item in value.Events)
        {
            Require(item is not null && Text(item.Description) && item.Certainty is "observed" or "inferred" or "unknown" &&
                Score(item.Confidence) && Score(item.Importance) && item.SceneIds is { Length: > 0 } &&
                Unique(item.SceneIds) && item.SceneIds.All(id => scenes.Any(s => s.SceneId == id)) &&
                item.FrameIds is not null && Unique(item.FrameIds) && item.TranscriptIds is not null &&
                Unique(item.TranscriptIds), "Analysis contains invalid evidence IDs.");
            var linked = scenes.Where(s => item!.SceneIds.Contains(s.SceneId)).OrderBy(s => s.StartMs).ToArray();
            var intervalValid = item!.StartMs >= linked[0].StartMs && item.EndMs <= linked[^1].EndMs && item.EndMs > item.StartMs &&
                linked.All(s => s.StartMs < item.EndMs && s.EndMs > item.StartMs);
            if (!intervalValid) issues.Add($"{item.EventId}: interval outside/disjoint from referenced scenes");
            if (item.FrameIds!.Any(id => !linked.Any(s => s.Frames.Any(f => f.FrameId == id && f.SourceMs >= item.StartMs && f.SourceMs < item.EndMs))))
                issues.Add($"{item.EventId}: frame timestamp outside event interval");
            if (item.TranscriptIds!.Any(id => !linked.Any(s => s.TranscriptIds.Contains(id)) ||
                speech is not null && !speech.Any(t => t.Id == id && t.StartMs < item.EndMs && t.EndMs > item.StartMs)))
                issues.Add($"{item.EventId}: transcript outside event interval or scenes");
            if (item.Certainty == "observed" && item.FrameIds!.Length + item.TranscriptIds!.Length == 0)
                issues.Add($"{item.EventId}: observed event has no source evidence");
        }
        Require(issues.Count == 0, "Analysis evidence validation failed: " + string.Join("; ", issues.Take(24)));
    }

    public static Analysis ExcludeInvalidAnalysisEvents(Analysis value, Scene[] scenes, Speech[] speech)
    {
        var valid = value.Events.Where(item =>
        {
            try { Analysis(value with { Events = [item] }, value.BatchId, scenes, speech); return true; }
            catch (StudioException ex) when (ex.Code == Failure.InvalidProviderResponse) { return false; }
        }).ToArray();
        var removed = value.Events.Length - valid.Length;
        if (removed == 0) return value;
        var warning = $"Excluded {removed} analysis event(s) whose evidence references remained invalid after one repair.";
        return value with { Events = valid, Warnings = value.Warnings.Take(29).Append(warning).ToArray() };
    }

    public static Story BoundStoryClipsToScenes(Story value, AnalysisEvent[] events, Scene[] scenes,
        bool expandToSceneBounds = false)
    {
        if (value.Segments is null) return value;
        var changed = 0;
        var added = 0;
        var segments = value.Segments.Select(beat =>
        {
            if (beat is null) return new Beat("", "", [], [], 0);
            if (beat.CandidateClips is null || beat.EventIds is null) return beat;
            var linkedEvents = events.Where(e => e is not null && beat.EventIds.Contains(e.EventId)).ToArray();
            var linkedScenes = linkedEvents.SelectMany(e => e.SceneIds ?? []).ToHashSet(StringComparer.Ordinal);
            var bounded = new List<CandidateClip>();
            foreach (var clip in beat.CandidateClips)
            {
                if (clip is null || !linkedScenes.Contains(clip.SceneId) || clip.EndMs <= clip.StartMs) continue;
                var scene = scenes.FirstOrDefault(s => s.SceneId == clip.SceneId);
                if (scene is null) continue;
                var start = Math.Max(clip.StartMs, scene.StartMs);
                var end = Math.Min(clip.EndMs, scene.EndMs);
                if (end <= start) continue;
                if (expandToSceneBounds)
                {
                    start = scene.StartMs;
                    end = scene.EndMs;
                }
                if (start != clip.StartMs || end != clip.EndMs) changed++;
                if (bounded.All(existing => existing.SceneId != clip.SceneId))
                    bounded.Add(clip with { StartMs = start, EndMs = end });
            }
            if (expandToSceneBounds)
            {
                // The provider chooses the evidence events. If its retry still omits a
                // clip option, use other analyzed scenes already linked to those same
                // events, never arbitrary scenes from elsewhere in the source.
                foreach (var sceneId in linkedEvents.SelectMany(e => e.SceneIds ?? []).Distinct(StringComparer.Ordinal)
                             .OrderBy(id => scenes.FirstOrDefault(scene => scene.SceneId == id)?.StartMs ?? long.MaxValue))
                {
                    if (bounded.Count >= 25 || bounded.Any(clip => clip.SceneId == sceneId)) continue;
                    var scene = scenes.FirstOrDefault(s => s.SceneId == sceneId);
                    if (scene is null || scene.EndMs <= scene.StartMs) continue;
                    bounded.Add(new CandidateClip(scene.SceneId, scene.StartMs, scene.EndMs));
                    added++;
                }
            }
            return beat with { CandidateClips = bounded.ToArray() };
        }).ToArray();
        var warnings = changed == 0 ? value.Warnings : (value.Warnings ?? [])
            .Append($"Expanded {changed} repaired clip window(s) to {(expandToSceneBounds ? "full " : "")}verified scene limits.").ToArray();
        if (added > 0)
            warnings = (warnings ?? []).Append($"Added {added} additional analyzed scene(s) linked to cited events to the repaired candidate list.").ToArray();
        return value with { Segments = segments, Warnings = warnings };
    }

    public static void Story(Story value, GenerationOptions options, AnalysisEvent[] events, Scene[] scenes, bool fixture,
        bool enforceMinimumWordCount = true)
    {
        Require(value.SchemaVersion == "1.0" && value.Language == options.Language && value.TargetDurationMs == options.TargetMs &&
            Text(value.Title, 240) && Text(value.Summary, 4000) && value.Warnings is { Length: <= 30 } &&
            value.Warnings.All(w => Text(w)) && value.Segments is { Length: <= 90 }, "Invalid story metadata.");
        if (value.Status == "insufficient_evidence")
        {
            Require(value.Segments.Length == 0 && value.Warnings.Length > 0, "An insufficient story must explain why.");
            throw new StudioException(Failure.InsufficientEvidence, "There is insufficient source material. Choose a shorter output.");
        }
        Require(value.Status == "ready" && value.Segments.Length > 0 && Unique(value.Segments.Select(x => x.SegmentId)),
            "Story has no valid beats.");
        var words = 0;
        long previous = -1;
        var reservedFootage = new List<(long Start, long End)>();
        for (var i = 0; i < value.Segments.Length; i++)
        {
            var beat = value.Segments[i];
            Require(Text(beat.Narration) && !beat.Narration.Contains("://", StringComparison.Ordinal) &&
                beat.Narration.IndexOfAny(['<', '>', '[', ']', '{', '}']) == -1 && Score(beat.Importance) &&
                beat.EventIds is { Length: > 0 } && Unique(beat.EventIds) &&
                beat.EventIds.All(id => events.Any(e => e.EventId == id && e.Certainty != "unknown")) &&
                beat.CandidateClips is { Length: > 0 and <= 25 }, "Beat contains invalid narration or evidence.");
            var linked = events.Where(e => beat.EventIds.Contains(e.EventId)).ToArray();
            var start = linked.Min(e => e.StartMs);
            Require(i < 2 || start >= previous, "Story beats after the hook must follow source chronology.");
            if (i > 0) previous = start;
            foreach (var clip in beat.CandidateClips)
                Require(clip is not null && scenes.Any(s => s.SceneId == clip.SceneId && clip.StartMs >= s.StartMs &&
                    clip.EndMs <= s.EndMs && clip.EndMs > clip.StartMs) &&
                    linked.Any(e => e.SceneIds.Contains(clip.SceneId)),
                    "Story clip is outside the evidence bounds.");
            words += beat.Narration.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (!fixture)
            {
                var requiredMs = (long)Math.Ceiling(beat.Narration.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length * 60_000d / 125);
                var availableMs = 0L;
                foreach (var clip in beat.CandidateClips.OrderBy(c => c.StartMs))
                {
                    var startMs = clip.StartMs;
                    foreach (var (left, right) in reservedFootage.Where(r => r.Start < clip.EndMs && r.End > clip.StartMs)
                                 .OrderBy(r => r.Start).Append((clip.EndMs, clip.EndMs)))
                    {
                        var stopMs = Math.Min(left, clip.EndMs);
                        var available = Math.Max(0, stopMs - startMs);
                        var take = Math.Min(available, requiredMs - availableMs);
                        if (take > 0)
                        {
                            reservedFootage.Add((startMs, startMs + take));
                            availableMs += take;
                        }
                        startMs = Math.Max(startMs, right);
                        if (availableMs >= requiredMs) break;
                    }
                    if (availableMs >= requiredMs) break;
                }
                // Word-derived duration is approximate; the measured TTS pass below is authoritative.
                // Keep a small edit-boundary allowance here so a few frames do not reject an otherwise
                // valid script before its actual voice duration is known.
                var planningSlackMs = Math.Max(1_500, requiredMs / 5);
                Require(availableMs + planningSlackMs >= requiredMs,
                    $"Beat {beat.SegmentId} has {availableMs / 1000d:F1} seconds of distinct candidate footage for an estimated {requiredMs / 1000d:F1} seconds of narration ({beat.Narration.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length} words). Shorten it to about {Math.Max(1, (int)Math.Floor(availableMs * 1.25 * 125 / 60_000))} words, or cite about {Math.Max(0, requiredMs / 1.25 - availableMs) / 1000d:F1} more seconds of relevant, non-overlapping footage.");
            }
        }
        if (!fixture)
        {
            var minimum = (int)Math.Ceiling(options.Seconds * 1.55);
            // This is only a word-rate planning estimate. Allow a small under-target
            // margin so measured TTS duration, rather than this estimate, drives refitting.
            var toleratedMinimum = (int)Math.Ceiling(minimum * .9);
            var maximum = (int)Math.Floor(options.Seconds * 3.1);
            Require((!enforceMinimumWordCount || words >= toleratedMinimum) && words <= maximum,
                $"The script has {words} words for a {options.Seconds}-second target. Local planning expects {minimum}–{maximum} words, with a preferred goal near {options.Seconds * 2.25} words.");
        }
    }
}




