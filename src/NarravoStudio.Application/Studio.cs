using System.Text;
using System.Text.Json;
using NarravoStudio.Domain;

namespace NarravoStudio.Application;

public sealed class Studio(IStore store, IMedia media, IProvider provider, StudioSettings settings, ICapCutOutput? capCut = null)
{
    static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mov", ".mkv", ".webm" };

    public Task<DoctorResult> DoctorAsync(CancellationToken ct) => media.DoctorAsync(ct);

    public async Task InitializeAsync(CancellationToken ct)
    {
        await store.InitializeAsync(ct);
        using var lease = store.Lock();
        foreach (var job in await store.JobsAsync(ct))
            if (job.Status is JobStatus.Running or JobStatus.Queued)
                await store.SaveAsync(job with { Status = JobStatus.Paused, Message = "Interrupted. Resume to reuse verified checkpoints." }, ct);
        foreach (var usage in await store.UsageAsync(ct))
            if (usage.Outcome == "reserved")
                await store.SaveAsync(usage with { Outcome = "unknown" }, ct);
    }

    public async Task<Project> ImportAsync(string input, CancellationToken ct)
    {
        using var lease = store.Lock();
        input = Path.GetFullPath(input);
        Artifacts.SafePath(input);
        var file = new FileInfo(input);
        if (!file.Exists || !Extensions.Contains(file.Extension) || file.Length == 0 || file.Length > settings.MaxInputBytes)
            throw new StudioException(Failure.InvalidInput, "Select an existing MP4, MOV, MKV, or WebM within the configured size limit.");
        var info = await media.ProbeAsync(input, ct);
        if (info.DurationMs > settings.MaxInputMinutes * 60_000L)
            throw new StudioException(Failure.InvalidInput, "The source exceeds the configured duration limit.");
        await media.VerifyInputAsync(input, ct);
        var root = store.ProjectPath(Guid.Empty);
        CheckSpace(root, checked(file.Length * 2 + (1L << 30)));
        var id = Guid.NewGuid();
        var relative = "source/original" + file.Extension.ToLowerInvariant();
        var output = Artifacts.Under(store.ProjectPath(id), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temporary = output + ".partial";
        try
        {
            await using (var original = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
            await using (var copy = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                await original.CopyToAsync(copy, ct);
            var hash = await Artifacts.HashAsync(temporary, ct);
            File.Move(temporary, output);
            var project = new Project(id, Path.GetFileNameWithoutExtension(file.Name), file.Name, relative, hash, info, DateTimeOffset.UtcNow);
            await store.SaveAsync(project, ct);
            return project;
        }
        finally { File.Delete(temporary); }
    }

    public async Task<Job> EnqueueAsync(Project project, GenerationOptions options, bool fixture, CancellationToken ct)
    {
        options.Validate(fixture);
        using var lease = store.Lock();
        if ((await store.JobsAsync(ct)).Count(j => j.Status == JobStatus.Queued) >= 12)
            throw new StudioException(Failure.Busy, "The local queue is full.");
        var id = Guid.NewGuid();
        if (options.Music is { } selected)
        {
            selected = Path.GetFullPath(selected);
            Artifacts.SafePath(selected);
            var source = new FileInfo(selected);
            var extension = source.Extension.ToLowerInvariant();
            if (!source.Exists || source.Length is <= 0 or > (256L << 20) ||
                extension is not (".wav" or ".mp3" or ".m4a" or ".flac" or ".ogg"))
                throw new StudioException(Failure.InvalidInput, "Select a supported local music file of at most 256 MiB.");
            var directory = Artifacts.Under(store.ProjectPath(project.Id), Revision(id));
            var musicPath = Artifacts.Under(directory, "music" + extension);
            CheckSpace(directory, source.Length + (128L << 20));
            Directory.CreateDirectory(directory);
            var temporary = musicPath + ".partial";
            try
            {
                await using (var input = File.OpenRead(selected))
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    await input.CopyToAsync(output, ct);
                File.Move(temporary, musicPath);
                options = options with { Music = "music" + extension };
            }
            finally { File.Delete(temporary); }
        }
        var job = new Job(id, project.Id, options, fixture, JobStatus.Queued, Stage.Inspect, DateTimeOffset.UtcNow);
        await store.SaveAsync(job, ct);
        return job;
    }

    /// <summary>Translates speech from the complete source video without creating a recap or analyzing its visuals.</summary>
    public async Task<Job> TranslateVideoAsync(Project project, string targetLanguage, string voiceVibe, string voiceOverride,
        bool openAi, CaptionDesign captionDesign, IProgress<StageProgress>? progress, CancellationToken ct)
    {
        using var lease = store.Lock();
        if (!(await store.ProjectsAsync(ct)).Any(item => item.Id == project.Id))
            throw new StudioException(Failure.InvalidInput, "Select a video from the local Projects list.");
        if (!project.Media.HasAudio)
            throw new StudioException(Failure.InvalidInput, "This video has no audio track to translate.");
        var language = NarrationLanguageCatalog.ByName(targetLanguage);
        if (voiceVibe is not ("Natural" or "Calm" or "Lively" or "Energetic" or "Documentary"))
            throw new StudioException(Failure.InvalidInput, "Choose a voice delivery style.");
        if (!captionDesign.IsValid) throw new StudioException(Failure.InvalidInput, "Caption appearance settings are invalid.");
        var seconds = Math.Max(30, checked((int)Math.Ceiling(project.Media.DurationMs / 1000d)));
        var options = new GenerationOptions(seconds, project.Media.Height > project.Media.Width, "Recap", language.Code,
            voiceOverride.Trim(), "Phrase", OpenAi: openAi, CaptionStyle: captionDesign, AutomaticDuration: true, VoiceVibe: voiceVibe);
        var root = store.ProjectPath(project.Id);
        var source = Artifacts.Under(root, project.SourceFile);
        var sourceFile = new FileInfo(source);
        if (!sourceFile.Exists || await Artifacts.HashAsync(source, ct) != project.SourceHash)
            throw new StudioException(Failure.InvalidInput, "The imported source is missing or changed. Import it again.");
        CheckSpace(root, checked(sourceFile.Length + Math.Max(512L << 20, seconds * 128_000L)));
        if (capCut is not null) await capCut.CheckAsync(ct);
        await provider.CheckAsync(options, ct);
        var doctor = await media.DoctorAsync(ct);
        if (!doctor.Cpu || !doctor.WhisperReady)
            throw new StudioException(Failure.DependencyMissing, "Run Doctor and configure FFmpeg, FFprobe, and a Whisper model before translating video.");
        var speechModelHash = await Artifacts.HashAsync(settings.WhisperModel ??
            throw new StudioException(Failure.DependencyMissing, "Configure the local Whisper model before translating video."), ct);

        var id = Guid.NewGuid();
        var output = Artifacts.Under(root, Revision(id));
        Directory.CreateDirectory(output);
        var job = new Job(id, project.Id, options, false, JobStatus.Running, Stage.Evidence, DateTimeOffset.UtcNow,
            "Transcribing the source video locally before translation.");
        await store.SaveAsync(job, ct);
        try
        {
            progress?.Report(new StageProgress(Stage.Evidence, "Transcribing original speech on this computer"));
            var transcriptKey = Artifacts.Key(new { project.SourceHash, speechModelHash, Prompt = "source-transcription-1" });
            var transcript = await Artifacts.CachedAsync<Speech[]>(Artifacts.Under(root, "source-transcripts"), transcriptKey, async () =>
            {
                var value = await media.TranscribeSourceAsync(source, project, Artifacts.Under(root, $"source-transcripts/{transcriptKey}"), ct);
                if (value.Length == 0) throw new StudioException(Failure.InvalidInput, "No spoken words were detected in this video.");
                return (value, []);
            }, ct);

            var identity = provider.Provenance;
            var writingProvider = identity.Split('|').ElementAtOrDefault(openAi ? 2 : 1) ?? identity;
            var translationCache = Artifacts.Under(root, "source-translations");
            var translatedLines = new List<NarrationTranslationLine>();
            foreach (var batch in transcript.Chunk(12))
            {
                ct.ThrowIfCancellationRequested();
                var input = batch.Select(item => new NarrationTranslationLine(item.Id, item.Text)).ToArray();
                var key = Artifacts.Key(new { input, project.SourceHash, Target = language.Name, writingProvider,
                    Prompt = "source-translation-1", Schema = "1.0" });
                var response = await Artifacts.CachedAsync<NarrationTranslationResponse>(translationCache, key, async () =>
                {
                    progress?.Report(new StageProgress(Stage.Script, $"Translating speech into {language.Name}"));
                    var result = await provider.TranslateNarrationAsync(new AiContext(id, key, ""), options,
                        "Auto-detected source speech", language.Name, input, ct);
                    if (result.Translations is null || result.Translations.Length != input.Length ||
                        result.Translations.Where((line, index) => line is null || line.SegmentId != input[index].SegmentId ||
                            string.IsNullOrWhiteSpace(line.Narration) || line.Narration.Length > 3000).Any())
                        throw new StudioException(Failure.InvalidProviderResponse, "The translation response did not match the source speech segments. Retry this video.");
                    return (result, ["translation.json"]);
                }, ct);
                translatedLines.AddRange(response.Translations);
            }

            var voiceCache = Artifacts.Under(root, "narration");
            var voices = new List<VoiceAsset>();
            for (var i = 0; i < translatedLines.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var line = translatedLines[i];
                var key = Artifacts.Key(new { line.Narration, options.Voice, options.Language, options.VoiceVibe,
                    speechModelHash, TtsProvider = identity.Split('|').ElementAtOrDefault(3) ?? identity,
                    Prompt = "source-dub-tts-1" });
                var directory = Artifacts.Under(voiceCache, key);
                var voice = await Artifacts.CachedAsync<VoiceAsset>(voiceCache, key, async () =>
                {
                    progress?.Report(new StageProgress(Stage.Voice, $"Synthesizing translated voice {i + 1} of {translatedLines.Count}",
                        (double)i / translatedLines.Count));
                    var wav = await provider.SynthesizeAsync(new AiContext(id, key, ""), options, line.Narration, ct);
                    var prepared = await media.PrepareVoiceAsync(wav, line.Narration, key, directory, false, ct);
                    return (prepared, ["voice.wav"]);
                }, ct);
                voices.Add(await media.MeasureVoiceAsync(Artifacts.Under(root, $"narration/{voice.AudioAssetId}/voice.wav"), voice, ct));
            }

            var story = BuildTranslatedSourceStory(project, language.Code, transcript, translatedLines);
            var timeline = BuildTranslatedSourceTimeline(project, id, transcript, voices, story, options);
            var actualMs = (timeline.TotalFrames * 1000L + timeline.Fps - 1) / timeline.Fps;
            story = story with { TargetDurationMs = actualMs };
            timeline = timeline with { TargetDurationMs = actualMs };
            await Artifacts.WriteAsync(Artifacts.Under(output, "script.json"), story, ct);
            await Artifacts.WriteBytesAsync(Artifacts.Under(output, "script.txt"),
                Encoding.UTF8.GetBytes(string.Join(Environment.NewLine + Environment.NewLine, story.Segments.Select(beat => beat.Narration))), ct);
            await Artifacts.WriteAsync(Artifacts.Under(output, "timeline.json"), timeline, ct);
            progress?.Report(new StageProgress(Stage.Captions, "Aligning translated captions locally"));
            var cues = await Editing.CaptionsAsync(output, timeline, voices.ToArray(), options.Captions, ct, options.CaptionStyle);
            var audio = voices.DistinctBy(voice => voice.AudioAssetId).ToDictionary(voice => voice.AudioAssetId,
                voice => Artifacts.Under(root, $"narration/{voice.AudioAssetId}/voice.wav"));
            progress?.Report(new StageProgress(Stage.Render, "Building the editable CapCut translation project"));
            var quality = await BuildResultAsync(project, source, output, timeline, options, audio, cues, progress, ct);
            var warnings = quality.Warnings.ToList();
            if (cues == 0) warnings.Add("No translated captions could be aligned. Review the generated voiceover in CapCut.");
            if (voices.Any(voice => voice.Match < .88)) warnings.Add("Some translated captions may need review because speech alignment was imperfect.");
            var speechEndMs = timeline.Segments[^1].AudioStartSample / 48 + timeline.Segments[^1].AudioSampleCount / 48;
            var videoDurationMs = project.Media.VideoMs > 0 ? project.Media.VideoMs : project.Media.DurationMs;
            var originalDurationMs = (videoDurationMs * 30 + 999) / 1000 * 1000 / 30;
            if (speechEndMs < originalDurationMs - 1500)
                warnings.Add("The original video continues after its last translated spoken line.");
            if (actualMs > originalDurationMs + 1500)
                warnings.Add("The translated speech outlasted the source video; the final source shot continues in the CapCut timeline.");
            quality = quality with { Passed = quality.Passed && cues > 0, Warnings = warnings.Distinct().ToArray() };
            await Artifacts.WriteAsync(Artifacts.Under(output, "qc.json"), quality, ct);
            await Artifacts.WriteAsync(Artifacts.Under(output, "generation-report.json"), new
            {
                SchemaVersion = "1.0", project.SourceHash, Provider = identity, TranslationLanguage = language.Name,
                VoiceVibe = voiceVibe, SourceSpeechSegments = transcript.Length, ReusedVideo = true,
                PromptVersions = new[] { "source-transcription-1", "source-translation-1", "source-dub-tts-1" },
                Quality = quality, Usage = (await store.UsageAsync(ct)).Where(entry => entry.Call.JobId == id).ToArray()
            }, ct);
            job = job with { Status = quality.Passed ? JobStatus.Completed : JobStatus.NeedsReview,
                Stage = Stage.Quality, UpdatedUtc = DateTimeOffset.UtcNow,
                Message = quality.Passed ? $"Video translated to {language.Name}. The original footage is kept in the CapCut project." : string.Join(" ", quality.Warnings),
                Error = quality.Passed ? null : Failure.NeedsReview };
        }
        catch (OperationCanceledException)
        {
            job = job with { Status = JobStatus.Cancelled, Message = "Translation stopped. The source video remains unchanged." };
        }
        catch (StudioException ex)
        {
            var status = ex.Code switch
            {
                Failure.NeedsReview or Failure.InsufficientEvidence => JobStatus.NeedsReview,
                Failure.CloudConsentRequired or Failure.CredentialsMissing or Failure.ModelUnavailable or Failure.RateLimited or
                    Failure.QuotaExceeded or Failure.BudgetExceeded or Failure.UnknownCharge or Failure.DependencyMissing => JobStatus.Blocked,
                _ => JobStatus.Failed
            };
            job = job with { Status = status, Message = ex.Message, Error = ex.Code };
            throw;
        }
        catch (Exception ex)
        {
            job = job with { Status = JobStatus.Failed, Message = "Video translation failed. The original project remains available." };
            System.Diagnostics.Trace.TraceWarning("Narravo source translation failed: {0}", ex.GetType().Name);
            throw;
        }
        finally
        {
            job = job with { UpdatedUtc = DateTimeOffset.UtcNow };
            await store.SaveAsync(job, CancellationToken.None);
        }
        return job;
    }

    static Story BuildTranslatedSourceStory(Project project, string language, Speech[] source, List<NarrationTranslationLine> translated)
    {
        var byId = translated.ToDictionary(line => line.SegmentId, line => line.Narration.Trim(), StringComparer.Ordinal);
        var sourceDuration = project.Media.VideoMs > 0 ? project.Media.VideoMs : project.Media.DurationMs;
        return new Story("1.0", "ok", sourceDuration, language, project.Name,
            "Translated voiceover of the source video.", source.Select(speech =>
            {
                var start = Math.Min(sourceDuration - 1, Math.Max(0, speech.StartMs));
                var end = Math.Min(sourceDuration, Math.Max(start + 1, speech.EndMs));
                return new Beat(speech.Id, byId[speech.Id], [], [new CandidateClip("source", start, end)], 1);
            }).ToArray(), []);
    }

    static Timeline BuildTranslatedSourceTimeline(Project project, Guid jobId, Speech[] speech, List<VoiceAsset> voices,
        Story story, GenerationOptions options)
    {
        if (speech.Length == 0 || speech.Length != voices.Count || speech.Length != story.Segments.Length)
            throw new StudioException(Failure.InvalidProviderResponse, "Translated voice segments do not match the source speech.");
        const int fps = 30;
        const int sampleRate = 48_000;
        var videoDurationMs = project.Media.VideoMs > 0 ? project.Media.VideoMs : project.Media.DurationMs;
        var sourceFrames = Math.Max(1, (videoDurationMs * fps + 999) / 1000);
        if (speech.Length >= sourceFrames)
            throw new StudioException(Failure.InvalidInput, "The source contains too many speech segments for its video duration. Reimport it to rebuild its audio transcript.");
        var boundaries = new long[speech.Length + 1];
        boundaries[0] = 0;
        for (var i = 1; i < speech.Length; i++)
        {
            var requested = speech[i].StartMs * fps / 1000;
            var minimum = boundaries[i - 1] + 1;
            var maximum = sourceFrames - (speech.Length - i);
            boundaries[i] = Math.Clamp(requested, minimum, maximum);
        }
        boundaries[^1] = sourceFrames;

        var segments = new List<TimelineBeat>(speech.Length);
        long nextAudioSample = 0;
        for (var i = 0; i < speech.Length; i++)
        {
            var startFrame = boundaries[i];
            var endFrame = boundaries[i + 1];
            var sourceStart = startFrame * 1000L / fps;
            var sourceEnd = Math.Min(videoDurationMs, (endFrame * 1000L + fps - 1) / fps);
            var cut = new Cut("source", sourceStart, sourceEnd, startFrame, endFrame - startFrame, "fit");
            var requestedSample = speech[i].StartMs * sampleRate / 1000;
            var audioStart = Math.Max(requestedSample, nextAudioSample);
            segments.Add(new TimelineBeat(speech[i].Id, voices[i].AudioAssetId, audioStart, voices[i].Samples,
                startFrame, endFrame - startFrame, [cut]));
            nextAudioSample = audioStart + voices[i].Samples + (i + 1 == speech.Length ? 0 : 5760);
        }

        var audioEndSample = segments[^1].AudioStartSample + segments[^1].AudioSampleCount;
        var totalFrames = Math.Max(sourceFrames, (audioEndSample + Editing.SamplesPerFrame - 1) / Editing.SamplesPerFrame);
        var extraFrames = totalFrames - sourceFrames;
        if (extraFrames > 0)
        {
            var last = segments[^1];
            var original = last.Clips[^1];
            var clips = last.Clips.ToList();
            var remaining = extraFrames;
            var frame = sourceFrames;
            while (remaining > 0)
            {
                var count = Math.Min(remaining, original.OutputFrameCount);
                var clipDurationMs = (count * 1000L + fps - 1) / fps;
                var from = count == original.OutputFrameCount ? original.SourceStartMs : Math.Max(original.SourceStartMs, original.SourceEndMs - clipDurationMs);
                clips.Add(original with { SourceStartMs = from, OutputStartFrame = frame, OutputFrameCount = count,
                    SourceEndMs = Math.Min(original.SourceEndMs, from + clipDurationMs) });
                frame += count;
                remaining -= count;
            }
            segments[^1] = last with { OutputFrameCount = last.OutputFrameCount + extraFrames, Clips = clips.ToArray() };
        }
        var durationMs = (totalFrames * 1000L + fps - 1) / fps;
        return new Timeline("1.0", project.SourceHash, jobId.ToString("N"), project.Media.DurationMs, durationMs,
            project.Media.Width, project.Media.Height, fps, sampleRate, totalFrames, segments.ToArray());
    }

    public static string Revision(Guid id) => "revisions/" + id.ToString("N");

    /// <summary>Renders a visual edit as a new immutable job revision. It makes no provider calls.</summary>
    public async Task<Job> RenderVisualEditAsync(Job original, Story story, Timeline timeline,
        IProgress<StageProgress>? progress, CancellationToken ct, CaptionTextOverride[]? editCaptionOverrides = null)
    {
        using var lease = store.Lock();
        var project = (await store.ProjectsAsync(ct)).SingleOrDefault(p => p.Id == original.ProjectId)
            ?? throw new StudioException(Failure.InvalidInput, "The project for this edit no longer exists.");
        var jobs = await store.JobsAsync(ct);
        if (!jobs.Any(j => j.Id == original.Id && j.ProjectId == original.ProjectId) || original.Status != JobStatus.Completed)
            throw new StudioException(Failure.InvalidInput, "Only a completed result can be edited.");
        ValidateVisualEdit(project, story, timeline);
        var root = store.ProjectPath(project.Id);
        var prior = Artifacts.Under(root, Revision(original.Id));
        var priorQc = await Artifacts.ReadAsync<Quality>(Artifacts.Under(prior, "qc.json"), ct);
        var priorResult = Artifacts.Under(prior, ICapCutOutput.Folder + "/draft_content.json");
        // Older saved revisions were MP4-only. Keep their edit history readable during the transition.
        if (!File.Exists(priorResult)) priorResult = Artifacts.Under(prior, "result.mp4");
        if (await Artifacts.HashAsync(priorResult, ct) != priorQc.Sha256)
            throw new StudioException(Failure.InvalidInput, "The original result changed after QC.");
        var id = Guid.NewGuid();
        var output = Artifacts.Under(root, Revision(id));
        Directory.CreateDirectory(output);
        var child = new Job(id, project.Id, original.Options, original.Fixture, JobStatus.Running, Stage.Timeline,
            DateTimeOffset.UtcNow, "Rendering visual edit locally; source analysis and narration are reused.");
        await store.SaveAsync(child, ct);
        try
        {
            var revisedTimeline = timeline with { RevisionId = id.ToString("N") };
            await Artifacts.WriteAsync(Artifacts.Under(output, "script.json"), story, ct);
            await Artifacts.WriteBytesAsync(Artifacts.Under(output, "script.txt"),
                Encoding.UTF8.GetBytes(string.Join(Environment.NewLine + Environment.NewLine, story.Segments.Select(b => b.Narration))), ct);
            await Artifacts.WriteAsync(Artifacts.Under(output, "timeline.json"), revisedTimeline, ct);
            var cache = Artifacts.Under(root, original.Fixture ? "fixture/narration" : "narration");
            var voices = new List<VoiceAsset>();
            foreach (var segment in revisedTimeline.Segments)
                voices.Add(await Artifacts.TryReadCachedAsync<VoiceAsset>(cache, segment.AudioAssetId, ct)
                    ?? throw new StudioException(Failure.InvalidInput, "A cached narration checkpoint is missing. Regenerate that voice segment before rendering."));
            var cues = await Editing.CaptionsAsync(output, revisedTimeline, voices.ToArray(), original.Options.Captions, ct,
                original.Options.CaptionStyle, editCaptionOverrides);
            var audio = revisedTimeline.Segments.Select(s => s.AudioAssetId).Distinct()
                .ToDictionary(asset => asset, asset => Artifacts.Under(root,
                    $"{(original.Fixture ? "fixture/" : "")}narration/{asset}/voice.wav"));
            var options = original.Options;
            options = options with { Music = MusicPath(prior, options.Music) };
            progress?.Report(new StageProgress(Stage.Render, "Building the visual revision with cached narration"));
            var qc = await BuildResultAsync(project, Artifacts.Under(root, project.SourceFile), output, revisedTimeline,
                options, audio, cues, progress, ct);
            qc = qc with { Warnings = qc.Warnings.Concat(["Visual edit: provider analysis and Gemini TTS assets were reused."]).ToArray() };
            await Artifacts.WriteAsync(Artifacts.Under(output, "qc.json"), qc, ct);
            await Artifacts.WriteAsync(Artifacts.Under(output, "generation-report.json"), new
            {
                SchemaVersion = "1.0", ParentJobId = original.Id, ReusedAnalysis = true, ReusedNarration = true,
                ProviderCalls = 0, Quality = qc
            }, ct);
            child = child with { Status = qc.Passed ? JobStatus.Completed : JobStatus.NeedsReview,
                Stage = Stage.Quality, UpdatedUtc = DateTimeOffset.UtcNow,
                Message = qc.Passed ? "Visual revision passed QC. Cached narration reused." : string.Join(" ", qc.Warnings),
                Error = qc.Passed ? null : Failure.NeedsReview };
        }
        catch (OperationCanceledException)
        {
            child = child with { Status = JobStatus.Cancelled, Message = "Visual edit cancelled; original render and narration remain available." };
        }
        catch (StudioException ex)
        {
            child = child with { Status = JobStatus.Failed, Message = ex.Message, Error = ex.Code };
            throw;
        }
        catch (Exception ex)
        {
            child = child with { Status = JobStatus.Failed, Message = "The local visual revision failed; the original render remains available." };
            System.Diagnostics.Trace.TraceWarning("Narravo visual revision failed: {0}", ex.GetType().Name);
            throw;
        }
        finally
        {
            child = child with { UpdatedUtc = DateTimeOffset.UtcNow };
            await store.SaveAsync(child, CancellationToken.None);
        }
        return child;
    }

    /// <summary>Creates a new CapCut revision with translated speech while retaining the current source scenes.</summary>
    public async Task<Job> TranslateNarrationEditAsync(Job original, Story story, Timeline timeline,
        string targetLanguage, string voiceVibe, string voiceOverride, IProgress<StageProgress>? progress, CancellationToken ct)
    {
        using var lease = store.Lock();
        var project = (await store.ProjectsAsync(ct)).SingleOrDefault(p => p.Id == original.ProjectId)
            ?? throw new StudioException(Failure.InvalidInput, "The project for this translation no longer exists.");
        if (!(await store.JobsAsync(ct)).Any(j => j.Id == original.Id && j.ProjectId == original.ProjectId))
            throw new StudioException(Failure.InvalidInput, "The original result is no longer in this workspace.");
        if (original.Status is not (JobStatus.Completed or JobStatus.NeedsReview) || original.Fixture)
            throw new StudioException(Failure.InvalidInput, "Open a saved production result before translating its narration.");
        ValidateVisualEdit(project, story, timeline);
        var language = NarrationLanguageCatalog.ByName(targetLanguage);
        var voiceVibes = new HashSet<string>(["Natural", "Calm", "Lively", "Energetic", "Documentary"], StringComparer.Ordinal);
        if (!voiceVibes.Contains(voiceVibe))
            throw new StudioException(Failure.InvalidInput, "Choose a supported voice vibe.");
        var options = original.Options with
        {
            Language = language.Code,
            VoiceVibe = voiceVibe,
            Voice = string.IsNullOrWhiteSpace(voiceOverride) ? original.Options.Voice : voiceOverride.Trim()
        };
        options.Validate(false);

        var root = store.ProjectPath(project.Id);
        var source = Artifacts.Under(root, project.SourceFile);
        var prior = Artifacts.Under(root, Revision(original.Id));
        var priorQc = await Artifacts.ReadAsync<Quality>(Artifacts.Under(prior, "qc.json"), ct);
        var priorDraft = Artifacts.Under(prior, ICapCutOutput.Folder + "/draft_content.json");
        if (!File.Exists(priorDraft) || await Artifacts.HashAsync(priorDraft, ct) != priorQc.Sha256)
            throw new StudioException(Failure.InvalidInput, "The original CapCut project changed after QC. Restore it before translating.");
        var id = Guid.NewGuid();
        var output = Artifacts.Under(root, Revision(id));
        Directory.CreateDirectory(output);
        var child = new Job(id, project.Id, options with { Music = original.Options.Music }, false, JobStatus.Running,
            Stage.Script, DateTimeOffset.UtcNow, "Translating narration and retaining this result's source footage.");
        await store.SaveAsync(child, ct);
        try
        {
            var sourceFile = new FileInfo(source);
            if (!sourceFile.Exists) throw new StudioException(Failure.InvalidInput, "The imported source media is missing.");
            CheckSpace(root, checked(sourceFile.Length + Math.Max(1L << 30, options.Seconds * (8L << 20))));
            if (capCut is not null) await capCut.CheckAsync(ct);
            await provider.CheckAsync(options, ct);
            var doctor = await media.DoctorAsync(ct);
            if (!doctor.Cpu || !doctor.WhisperReady)
                throw new StudioException(Failure.DependencyMissing, "Run Doctor and configure FFmpeg, FFprobe, and a Whisper model before translating speech.");
            var speechModelHash = await Artifacts.HashAsync(settings.WhisperModel ??
                throw new StudioException(Failure.DependencyMissing, "Configure the local Whisper model before translating speech."), ct);
            if (await Artifacts.HashAsync(source, ct) != project.SourceHash)
                throw new StudioException(Failure.InvalidInput, "The imported source changed. Restore it before translating.");

            var sourceLanguage = NarrationLanguageCatalog.ByCode(original.Options.Language).Name;
            var input = story.Segments.Select(beat => new NarrationTranslationLine(beat.SegmentId, beat.Narration)).ToArray();
            var identity = provider.Provenance;
            var translationKey = Artifacts.Key(new
            {
                input, sourceLanguage, Target = language.Name, options.OpenAi,
                TranslationProvider = identity.Split('|').ElementAtOrDefault(options.OpenAi ? 2 : 1) ?? identity,
                Prompt = "translation-1", Schema = "1.0"
            });
            progress?.Report(new StageProgress(Stage.Script, $"Translating narration into {language.Name}"));
            var translationCache = Artifacts.Under(root, "translations");
            var translated = await Artifacts.CachedAsync<NarrationTranslationResponse>(translationCache, translationKey, async () =>
            {
                var context = new AiContext(id, translationKey, "");
                var response = await provider.TranslateNarrationAsync(context, options, sourceLanguage, language.Name, input, ct);
                if (response.Translations is null || response.Translations.Length != input.Length ||
                    response.Translations.Where((item, index) => item is null || item.SegmentId != input[index].SegmentId ||
                        string.IsNullOrWhiteSpace(item.Narration) || item.Narration.Length > 700 || Editing.Words(item.Narration).Length > 90).Any())
                    throw new StudioException(Failure.InvalidProviderResponse,
                        "The translation did not preserve every narration segment or exceeded the narration length limit. Retry with a shorter source script.");
                return (response, ["translation.json"]);
            }, ct);

            var translatedById = translated.Translations.ToDictionary(line => line.SegmentId, line => line.Narration.Trim());
            var sceneIds = timeline.Segments.SelectMany(segment => segment.Clips).Select(cut => cut.SceneId)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var translatedBeats = story.Segments.Select(beat => beat with { Narration = translatedById[beat.SegmentId] }).ToArray();
            var translatedStory = story with
            {
                Language = language.Code,
                Segments = translatedBeats,
                Warnings = story.Warnings.Concat([$"Narration translated from {sourceLanguage} to {language.Name}."]).ToArray()
            };

            var voices = new List<VoiceAsset>();
            var narrationCache = Artifacts.Under(root, "narration");
            foreach (var beat in translatedStory.Segments)
            {
                ct.ThrowIfCancellationRequested();
                var key = Artifacts.Key(new
                {
                    beat.Narration, options.Voice, options.Language, options.Style, options.VoiceVibe,
                    speechModelHash, TtsProvider = identity.Split('|').ElementAtOrDefault(3) ?? identity,
                    Prompt = "tts-3-speech-bounds-1"
                });
                var directory = Artifacts.Under(narrationCache, key);
                var voice = await Artifacts.CachedAsync<VoiceAsset>(narrationCache, key, async () =>
                {
                    var wav = await provider.SynthesizeAsync(new AiContext(id, key, ""), options, beat.Narration, ct);
                    var prepared = await media.PrepareVoiceAsync(wav, beat.Narration, key, directory, false, ct);
                    return (prepared, ["voice.wav"]);
                }, ct);
                var voicePath = Artifacts.Under(root, $"narration/{voice.AudioAssetId}/voice.wav");
                voices.Add(await media.MeasureVoiceAsync(voicePath, voice, ct));
                progress?.Report(new StageProgress(Stage.Voice, $"Preparing translated speech {voices.Count} of {translatedStory.Segments.Length}",
                    (double)voices.Count / translatedStory.Segments.Length));
            }

            // Keep every existing video cut, source range, crop and output time intact. Only narration timing changes.
            var translatedTimeline = PreserveVideoTimeline(timeline, voices.ToArray());
            var actualMs = (translatedTimeline.TotalFrames * 1000L + translatedTimeline.Fps - 1) / translatedTimeline.Fps;
            translatedTimeline = translatedTimeline with { TargetDurationMs = actualMs };
            translatedStory = translatedStory with { TargetDurationMs = actualMs };
            await Artifacts.WriteAsync(Artifacts.Under(output, "script.json"), translatedStory, ct);
            await Artifacts.WriteAsync(Artifacts.Under(output, "script.txt"),
                Encoding.UTF8.GetBytes(string.Join(Environment.NewLine + Environment.NewLine, translatedStory.Segments.Select(b => b.Narration))), ct);
            await Artifacts.WriteAsync(Artifacts.Under(output, "timeline.json"), translatedTimeline, ct);
            progress?.Report(new StageProgress(Stage.Captions, "Generating editable captions from translated speech"));
            var cues = await Editing.CaptionsAsync(output, translatedTimeline, voices.ToArray(), options.Captions, ct, options.CaptionStyle);
            var audio = voices.DistinctBy(v => v.AudioAssetId).ToDictionary(v => v.AudioAssetId,
                v => Artifacts.Under(root, $"narration/{v.AudioAssetId}/voice.wav"));
            var buildOptions = options with { Music = MusicPath(prior, options.Music) };
            progress?.Report(new StageProgress(Stage.Render, "Building editable CapCut revision with translated narration"));
            var quality = await BuildResultAsync(project, source, output, translatedTimeline, buildOptions, audio, cues, progress, ct);
            var warnings = quality.Warnings.ToList();
            if (options.Captions != "Off" && cues == 0)
                warnings.Add("No editable caption phrases were aligned. Review the translated speech or turn captions off.");
            if (options.Captions != "Off" && voices.Any(voiceAsset => voiceAsset.Match < .88))
                warnings.Add("Local speech alignment was imperfect; review translated captions in the editable project.");
            if (original.Status == JobStatus.NeedsReview || !priorQc.Passed)
            {
                var inheritedNotes = string.Join(" | ", priorQc.Warnings.Take(3).Select(note => note.Length <= 240 ? note : note[..237] + "…"));
                warnings.Add(string.IsNullOrWhiteSpace(inheritedNotes)
                    ? "Parent result was marked NeedsReview; review its original source and timeline before export."
                    : $"Parent result was marked NeedsReview; original notes: {inheritedNotes}");
            }
            var videoMs = originalTimelineDuration(timeline);
            var spokenUntilMs = translatedTimeline.Segments[^1].AudioStartSample / 48 +
                translatedTimeline.Segments[^1].AudioSampleCount / 48;
            if (actualMs > videoMs + 1500)
                warnings.Add($"Translated speech extends the project to {actualMs / 1000d:F1} seconds. Original video cuts were retained and the final shot was extended to cover the added audio.");
            else if (spokenUntilMs < videoMs - 1500)
                warnings.Add($"The existing video edit was retained; its final {((videoMs - spokenUntilMs) / 1000d):F1} seconds play after translated narration ends.");
            var captionAlignmentPassed = options.Captions == "Off" || cues > 0;
            var parentReviewPassed = original.Status == JobStatus.Completed && priorQc.Passed;
            quality = quality with { Passed = quality.Passed && captionAlignmentPassed && parentReviewPassed, Warnings = warnings.Distinct().ToArray() };
            await Artifacts.WriteAsync(Artifacts.Under(output, "qc.json"), quality, ct);
            await Artifacts.WriteAsync(Artifacts.Under(output, "generation-report.json"), new
            {
                SchemaVersion = "1.0", ParentJobId = original.Id, ReusedAnalysis = true,
                PreservedSceneIds = sceneIds, ReusedNarration = false,
                TranslationLanguage = language.Name, VoiceVibe = voiceVibe, Provider = identity,
                PromptVersions = new[] { "translation-1", "tts-3" }, Quality = quality,
                Usage = (await store.UsageAsync(ct)).Where(entry => entry.Call.JobId == id).ToArray()
            }, ct);
            child = child with { Status = quality.Passed ? JobStatus.Completed : JobStatus.NeedsReview,
                Stage = Stage.Quality, UpdatedUtc = DateTimeOffset.UtcNow,
                Message = quality.Passed ? $"Narration translated to {language.Name}; the CapCut project retains the source footage." : string.Join(" ", quality.Warnings),
                Error = quality.Passed ? null : Failure.NeedsReview };
        }
        catch (OperationCanceledException)
        {
            child = child with { Status = JobStatus.Cancelled, Message = "Translation cancelled; the original project and narration remain available." };
        }
        catch (StudioException ex)
        {
            var status = ex.Code switch
            {
                Failure.NeedsReview or Failure.InsufficientEvidence => JobStatus.NeedsReview,
                Failure.CloudConsentRequired or Failure.CredentialsMissing or Failure.ModelUnavailable or Failure.RateLimited or
                    Failure.QuotaExceeded or Failure.BudgetExceeded or Failure.UnknownCharge or Failure.DependencyMissing => JobStatus.Blocked,
                _ => JobStatus.Failed
            };
            child = child with { Status = status,
                Message = ex.Message, Error = ex.Code };
            throw;
        }
        catch (Exception ex)
        {
            child = child with { Status = JobStatus.Failed, Message = "The translated narration revision failed; the original result remains available." };
            System.Diagnostics.Trace.TraceWarning("Narravo translation revision failed: {0}", ex.GetType().Name);
            throw;
        }
        finally
        {
            child = child with { UpdatedUtc = DateTimeOffset.UtcNow };
            await store.SaveAsync(child, CancellationToken.None);
        }
        return child;
    }

    static long originalTimelineDuration(Timeline timeline) => (timeline.TotalFrames * 1000L + timeline.Fps - 1) / timeline.Fps;

    static Timeline PreserveVideoTimeline(Timeline video, VoiceAsset[] voices)
    {
        if (video.Segments.Length != voices.Length || video.Segments.Length == 0 || voices.Any(voice => voice.Samples <= 0))
            throw new StudioException(Failure.NeedsReview, "Translated narration audio is incomplete.");
        var segments = new TimelineBeat[video.Segments.Length];
        long nextAudioSample = 0;
        for (var i = 0; i < video.Segments.Length; i++)
        {
            var prior = video.Segments[i];
            var visualStartSample = checked(prior.OutputStartFrame * Editing.SamplesPerFrame);
            var audioStart = Math.Max(visualStartSample, nextAudioSample);
            segments[i] = prior with { AudioAssetId = voices[i].AudioAssetId, AudioStartSample = audioStart,
                AudioSampleCount = voices[i].Samples };
            nextAudioSample = checked(audioStart + voices[i].Samples + (i + 1 == voices.Length ? 0 : 5760));
        }
        var spokenEndSample = checked(segments[^1].AudioStartSample + segments[^1].AudioSampleCount);
        var requiredFrames = (spokenEndSample + Editing.SamplesPerFrame - 1) / Editing.SamplesPerFrame;
        var totalFrames = Math.Max(video.TotalFrames, requiredFrames);
        var extraFrames = totalFrames - video.TotalFrames;
        if (extraFrames > 0)
        {
            var lastSegment = segments[^1];
            if (lastSegment.Clips.Length == 0)
                throw new StudioException(Failure.NeedsReview, "The original video timeline has no final shot to extend.");
            var last = lastSegment.Clips[^1];
            var clips = lastSegment.Clips.ToList();
            var remaining = extraFrames;
            var outputFrame = video.TotalFrames;
            while (remaining > 0)
            {
                var frames = Math.Min(remaining, last.OutputFrameCount);
                var durationMs = (frames * 1000L + video.Fps - 1) / video.Fps;
                var sourceStart = frames == last.OutputFrameCount ? last.SourceStartMs : Math.Max(last.SourceStartMs, last.SourceEndMs - durationMs);
                var sourceEnd = Math.Min(last.SourceEndMs, sourceStart + durationMs);
                clips.Add(last with { SourceStartMs = sourceStart, SourceEndMs = sourceEnd, OutputStartFrame = outputFrame,
                    OutputFrameCount = frames, CropPath = (last.CropPath ?? []).Where(point => point.SourceMs >= sourceStart && point.SourceMs < sourceEnd).ToArray() });
                outputFrame += frames;
                remaining -= frames;
            }
            segments[^1] = lastSegment with { OutputFrameCount = lastSegment.OutputFrameCount + extraFrames, Clips = clips.ToArray() };
        }
        var targetMs = totalFrames == video.TotalFrames ? video.TargetDurationMs : (totalFrames * 1000L + video.Fps - 1) / video.Fps;
        return video with { Segments = segments, TotalFrames = totalFrames, TargetDurationMs = targetMs };
    }

    /// <summary>Regenerates only the selected speech cache entry.</summary>
    public async Task<(Story Story, Timeline Timeline)> RegenerateNarrationEditAsync(Job original, Story story,
        Timeline currentTimeline, string segmentId, string narration, CancellationToken ct)
    {
        using var lease = store.Lock();
        var project = (await store.ProjectsAsync(ct)).SingleOrDefault(p => p.Id == original.ProjectId)
            ?? throw new StudioException(Failure.InvalidInput, "The project for this edit no longer exists.");
        if (original.Status != JobStatus.Completed || string.IsNullOrWhiteSpace(segmentId))
            throw new StudioException(Failure.InvalidInput, "Open a completed render and select a valid narration segment.");
        narration = narration.Trim();
        if (narration.Length is < 2 or > 700 || Editing.Words(narration).Length > 90)
            throw new StudioException(Failure.InvalidInput, "A narration segment must contain 1–90 words and at most 700 characters.");
        var index = Array.FindIndex(story.Segments, beat => beat.SegmentId == segmentId);
        if (index < 0) throw new StudioException(Failure.InvalidInput, "Select a valid narration segment.");
        var beats = (Beat[])story.Segments.Clone();
        var currentById = currentTimeline.Segments.ToDictionary(s => s.SegmentId);
        foreach (var i in Enumerable.Range(0, beats.Length))
        {
            if (!currentById.TryGetValue(beats[i].SegmentId, out var savedBeat))
                throw new StudioException(Failure.InvalidInput, "The selected revision has an incomplete timeline.");
            var visualChoices = savedBeat.Clips.Select(c => new CandidateClip(c.SceneId, c.SourceStartMs, c.SourceEndMs));
            beats[i] = beats[i] with { CandidateClips = visualChoices.Concat(beats[i].CandidateClips)
                .DistinctBy(c => (c.SceneId, c.StartMs, c.EndMs)).ToArray() };
        }
        beats[index] = beats[index] with { Narration = narration };
        var editedStory = story with { Segments = beats };
        var options = original.Options;
        var identity = provider.Provenance;
        var speechModelHash = original.Fixture ? "fixture" : await Artifacts.HashAsync(settings.WhisperModel ??
            throw new StudioException(Failure.DependencyMissing, "Configure the local Whisper model before regenerating speech."), ct);
        var prefix = original.Fixture ? "fixture/" : "";
        var root = store.ProjectPath(project.Id);
        var context = new AiContext(original.Id, "", "");
        var cache = Artifacts.Under(root, prefix + "narration");
        var voices = new List<VoiceAsset>();
        foreach (var beat in editedStory.Segments)
        {
            ct.ThrowIfCancellationRequested();
            var key = Artifacts.Key(new { beat.Narration, options.Voice, options.Language, options.Style, options.VoiceVibe,
                    speechModelHash, Provider = identity.Split('|').ElementAtOrDefault(3) ?? identity, Prompt = "tts-3-speech-bounds-1" });
            var directory = Artifacts.Under(cache, key);
            voices.Add(await Artifacts.CachedAsync<VoiceAsset>(cache, key, async () =>
            {
                var wav = await provider.SynthesizeAsync(context with { Key = key }, options, beat.Narration, ct);
                var value = await media.PrepareVoiceAsync(wav, beat.Narration, key, directory, original.Fixture, ct);
                return (value, ["voice.wav"]);
            }, ct));
        }
        var timeline = PreserveVideoTimeline(currentTimeline, voices.ToArray());
        editedStory = editedStory with { TargetDurationMs = timeline.TargetDurationMs };
        return (editedStory, timeline);
    }

    static void ValidateVisualEdit(Project project, Story story, Timeline timeline)
    {
        if (timeline.SourceId != project.SourceHash || timeline.SourceDurationMs != project.Media.DurationMs ||
            timeline.Segments.Length != story.Segments.Length || timeline.Segments.Length == 0 || timeline.Fps != 30 ||
            timeline.SampleRate != 48000 || timeline.TotalFrames <= 0 || timeline.TotalFrames * Editing.SamplesPerFrame < 0)
            throw new StudioException(Failure.InvalidInput, "The edit timeline does not match this project's source and story.");
        long expectedFrame = 0;
        for (var i = 0; i < timeline.Segments.Length; i++)
        {
            var beat = timeline.Segments[i];
            if (beat.SegmentId != story.Segments[i].SegmentId || beat.OutputStartFrame != expectedFrame || beat.Clips.Length == 0)
                throw new StudioException(Failure.InvalidInput, "The edit has invalid storyboard ordering or missing source clips.");
            foreach (var cut in beat.Clips)
            {
                if (cut.OutputStartFrame != expectedFrame || cut.OutputFrameCount <= 0 ||
                    cut.SourceStartMs < 0 || cut.SourceEndMs > project.Media.DurationMs || cut.SourceEndMs <= cut.SourceStartMs ||
                    cut.CropMode is not ("fit" or "smart") || !double.IsFinite(cut.CropX) || !double.IsFinite(cut.CropY) ||
                    cut.CropX is < 0 or > 1 || cut.CropY is < 0 or > 1 ||
                    (cut.CropMode == "smart" && cut.CropConfidence < .6 && !cut.CropManual) ||
                    (cut.CropPath?.Length ?? 0) > 16 || (cut.CropPath ?? []).Any(p => p.SourceMs < cut.SourceStartMs ||
                        p.SourceMs >= cut.SourceEndMs || !double.IsFinite(p.X) || !double.IsFinite(p.Y) ||
                        p.X is < 0 or > 1 || p.Y is < 0 or > 1 || !double.IsFinite(p.Confidence) || p.Confidence < .6) ||
                    !(cut.CropPath ?? []).Select(p => p.SourceMs).SequenceEqual((cut.CropPath ?? []).Select(p => p.SourceMs).Order()) ||
                    Math.Abs((cut.SourceEndMs - cut.SourceStartMs) * 30 - cut.OutputFrameCount * 1000L) > 1_000)
                    throw new StudioException(Failure.InvalidInput, "A visual edit contains an invalid cut range or schedule.");
                expectedFrame = checked(expectedFrame + cut.OutputFrameCount);
            }
            if (expectedFrame != beat.OutputStartFrame + beat.OutputFrameCount)
                throw new StudioException(Failure.InvalidInput, "A visual edit changed the beat's output duration.");
        }
        if (expectedFrame != timeline.TotalFrames)
            throw new StudioException(Failure.InvalidInput, "A visual edit changed the total output duration.");
    }

    public async Task<Job> RunAsync(Guid id, bool fixture, IProgress<StageProgress>? progress,
        CancellationToken ct, Func<bool>? isPause = null)
    {
        using var lease = store.Lock();
        var job = (await store.JobsAsync(ct)).SingleOrDefault(j => j.Id == id);
        if (job is null || job.Fixture != fixture || job.Status is JobStatus.Completed or JobStatus.Running)
            throw new StudioException(Failure.InvalidInput, "Select a resumable job in its original provider mode.");
        var project = (await store.ProjectsAsync(ct)).Single(p => p.Id == job.ProjectId);
        var options = job.Options;
        var root = store.ProjectPath(project.Id);
        var output = Artifacts.Under(root, Revision(id));
        var source = Artifacts.Under(root, project.SourceFile);
        if (options.Music is { } music)
            options = options with { Music = Artifacts.Under(output, music) };
        var evidenceCache = Artifacts.Under(root, fixture ? "fixture/evidence" : "evidence");
        var speechModelHash = "fixture";
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Dictionary<string, double> timings = [];
        Dictionary<string, int> cacheHits = [];
        void Hit(string stage) => cacheHits[stage] = cacheHits.GetValueOrDefault(stage) + 1;
        void CheckBoundary()
        {
            ct.ThrowIfCancellationRequested();
            if (isPause?.Invoke() == true) throw new PauseAtCheckpoint();
        }

        async Task Enter(Stage stage, string message)
        {
            if (stage != Stage.Quality) CheckBoundary();
            if (job.Status == JobStatus.Running) timings[job.Stage.ToString()] = timer.Elapsed.TotalSeconds;
            timer.Restart();
            job = job with { Status = JobStatus.Running, Stage = stage, UpdatedUtc = DateTimeOffset.UtcNow, Message = message, Error = null };
            await store.SaveAsync(job, ct);
            progress?.Report(new StageProgress(stage, message));
        }

        try
        {
            await Enter(Stage.Inspect, "Checking source and local dependencies");
            options.Validate(fixture);
            var minimumSeconds = 30;
            if (options.AutomaticDuration && project.Media.DurationMs < minimumSeconds * 1000L)
                throw new StudioException(Failure.InsufficientEvidence,
                    $"This source is shorter than the {minimumSeconds}-second minimum for the selected format.");
            if (!options.AutomaticDuration && project.Media.DurationMs < options.TargetMs - Math.Max(1000, options.TargetMs / 50))
                throw new StudioException(Failure.InsufficientEvidence, "The source is shorter than the target. Choose a shorter duration.");
            var spaceSeconds = options.AutomaticDuration
                ? Math.Min(project.Media.DurationMs / 1000, options.Portrait ? 180 : 600) : options.Seconds;
            CheckSpace(root, Math.Max(1L << 30, spaceSeconds * (8L << 20)));
            if (await Artifacts.HashAsync(source, ct) != project.SourceHash)
                throw new StudioException(Failure.InvalidInput, "The imported source changed. Import it again.");
            if (capCut is not null) await capCut.CheckAsync(ct);
            await provider.CheckAsync(options, ct);
            var doctor = await media.DoctorAsync(ct);
            if (!doctor.Cpu || (!fixture && !doctor.WhisperReady))
                throw new StudioException(Failure.DependencyMissing, "Run Doctor and configure FFmpeg, FFprobe, and a Whisper model.");
            if (!fixture) speechModelHash = await Artifacts.HashAsync(settings.WhisperModel!, ct);

            await Enter(Stage.Evidence, "Extracting shots, representative frames, and local transcript");
            var evidenceKey = Artifacts.Key(new { project.SourceHash, speechModelHash, doctor.Ffmpeg, Detector = "1.2" });
            var evidenceDir = Artifacts.Under(evidenceCache, evidenceKey);
            var evidence = await Artifacts.CachedAsync(evidenceCache, evidenceKey, async () =>
            {
                var value = await media.EvidenceAsync(source, project, evidenceDir, fixture, ct);
                Validation.Manifest(value.Manifest, value.Transcript);
                await Artifacts.WriteAsync(Artifacts.Under(evidenceDir, "scenes.json"), value.Manifest, ct);
                await Artifacts.WriteAsync(Artifacts.Under(evidenceDir, "transcript.json"), value.Transcript, ct);
                var assets = value.Manifest.Scenes.SelectMany(s => s.Frames).Select(f => f.RelativePath)
                    .Concat(["scenes.json", "transcript.json", "proxy.mp4"]).ToArray();
                return (value, assets);
            }, ct, () => Hit("evidence"));

            await Enter(Stage.Analyze, "Analyzing bounded scene batches with Gemini");
            var prefix = fixture ? "fixture/" : "";
            var identity = provider.Provenance;
            var context = new AiContext(id, "", evidenceDir);
            var results = new List<Analysis>();
            var scenes = evidence.Manifest.Scenes;
            var groups = scenes.Chunk(10).ToArray();
            async Task<Analysis> AnalyzeBatchAsync(Scene[] batch, string name, string key)
            {
                var speechIds = batch.SelectMany(s => s.TranscriptIds).ToHashSet();
                var speech = evidence.Transcript.Where(t => speechIds.Contains(t.Id)).ToArray();
                return await Artifacts.CachedAsync<Analysis>(Artifacts.Under(root, prefix + "analysis"), key, async () =>
                {
                    CheckBoundary();
                    try
                    {
                        var value = await provider.AnalyzeAsync(context with { Key = key }, batch, speech, name, null, ct);
                        try { ValidateProvider(() => Validation.Analysis(value, name, batch, speech)); }
                        catch (StudioException ex) when (ex.Code == Failure.InvalidProviderResponse)
                        {
                            CheckBoundary();
                            value = await provider.AnalyzeAsync(context with { Key = key + "-repair" }, batch, speech, name,
                                ex.Message + " Correct every listed event issue in one response. For a repaired event, use exactly one supplied SceneId that contains its cited evidence, remove IDs belonging to other scenes, and set StartMs/EndMs to that scene's exact bounds. If the event cannot be represented that way without changing its meaning, omit it. Use no new evidence or timestamps.", ct);
                            try { ValidateProvider(() => Validation.Analysis(value, name, batch, speech)); }
                            catch (StudioException repairError) when (repairError.Code == Failure.InvalidProviderResponse &&
                                repairError.Message.StartsWith("Analysis evidence validation failed:", StringComparison.Ordinal))
                            {
                                value = Validation.ExcludeInvalidAnalysisEvents(value, batch, speech);
                                ValidateProvider(() => Validation.Analysis(value, name, batch, speech));
                            }
                        }
                        return (value, []);
                    }
                    catch (StudioException ex) when (ex.Code == Failure.UnknownCharge && batch.Length > 1)
                    {
                        var middle = batch.Length / 2;
                        var left = await AnalyzeBatchAsync(batch[..middle], name + "a", key + "-split-a");
                        var right = await AnalyzeBatchAsync(batch[middle..], name + "b", key + "-split-b");
                        var mergedEvents = left.Events.Concat(right.Events).OrderBy(e => e.StartMs).ThenBy(e => e.EventId)
                            .Take(80).Select((item, index) => item with { EventId = $"{name}e{index + 1:D3}" }).ToArray();
                        var summary = string.Join(" ", new[] { left.Summary, right.Summary }.Where(s => !string.IsNullOrWhiteSpace(s)));
                        if (summary.Length > 4000) summary = summary[..4000];
                        var merged = new Analysis("1.0", name, summary, mergedEvents,
                            left.Warnings.Concat(right.Warnings).Take(29).Append("A provider request with a larger scene batch had an uncertain outcome; its cached analysis was recovered using smaller batches.").ToArray());
                        Validation.Analysis(merged, name, batch, speech);
                        return (merged, []);
                    }
                }, ct, () => Hit("analysis"));
            }
            for (var i = 0; i < groups.Length; i++)
            {
                CheckBoundary();
                var batch = groups[i];
                var name = $"b{i + 1:D4}";
                var key = Artifacts.Key(new { evidenceKey, name, Provider = identity.Split('|')[0], Prompt = "analysis-4", Schema = "1.0" });
                results.Add(await AnalyzeBatchAsync(batch, name, key));
                progress?.Report(new StageProgress(Stage.Analyze, $"Validated scene batch {i + 1} of {groups.Length}", (double)(i + 1) / groups.Length));
            }

            var targetedImproved = 0;
            var reviewTempCleanupFailed = false;
            var targetedCandidates = results.SelectMany(r => r.Events)
                .Where(e => e.Confidence < .55 || e.Certainty != "observed")
                .OrderBy(e => e.Confidence).ThenByDescending(e => e.Importance).Take(fixture ? 0 : 2).ToArray();
            for (var i = 0; i < targetedCandidates.Length; i++)
            {
                CheckBoundary();
                var uncertain = targetedCandidates[i];
                var scene = scenes.FirstOrDefault(s => uncertain.SceneIds.Contains(s.SceneId) &&
                    s.Frames.Any(f => uncertain.FrameIds.Contains(f.FrameId)));
                if (scene is null) continue;
                var sceneFrames = scene.Frames.Where(f => uncertain.FrameIds.Contains(f.FrameId)).ToArray();
                if (sceneFrames.Length == 0) continue;
                var center = sceneFrames.OrderBy(f => Math.Abs(f.SourceMs - (uncertain.StartMs + uncertain.EndMs) / 2)).First().SourceMs;
                var reviewStart = Math.Max(scene.StartMs, Math.Min(center - 3_500, scene.EndMs - 8_000));
                if (reviewStart < scene.StartMs) reviewStart = scene.StartMs;
                var reviewEnd = Math.Min(scene.EndMs, reviewStart + 8_000);
                if (reviewEnd - reviewStart < 1_000) continue;
                var reviewFrames = scene.Frames.Where(f => f.SourceMs >= reviewStart && f.SourceMs < reviewEnd).ToArray();
                if (reviewFrames.Length == 0) continue;
                var reviewSpeech = evidence.Transcript.Where(t => scene.TranscriptIds.Contains(t.Id) && t.StartMs < reviewEnd && t.EndMs > reviewStart).ToArray();
                var reviewScene = scene with { StartMs = reviewStart, EndMs = reviewEnd, Frames = reviewFrames,
                    TranscriptIds = reviewSpeech.Select(t => t.Id).ToArray() };
                var reviewBatch = $"r{i + 1:D3}";
                var reviewKey = Artifacts.Key(new { evidenceKey, uncertain.EventId, reviewScene.SceneId, reviewStart,
                    reviewEnd, Provider = identity.Split('|')[0], Prompt = "targeted-video-review-2", Schema = "1.0" });
                var reviewDirectory = Artifacts.Under(root, prefix + "video-review");
                var reviewed = await Artifacts.CachedAsync<Analysis>(reviewDirectory, reviewKey, async () =>
                {
                    var clipPath = Artifacts.Under(root, prefix + "review-temp/" + Guid.NewGuid().ToString("N") + ".mp4");
                    Directory.CreateDirectory(Path.GetDirectoryName(clipPath)!);
                    try
                    {
                        await media.ExtractReviewClipAsync(source, reviewStart, reviewEnd, clipPath, ct);
                        var value = await provider.AnalyzeVideoChunkAsync(context with { Key = reviewKey }, clipPath,
                            [reviewScene], reviewSpeech, reviewBatch, reviewStart, null, ct);
                        try { ValidateProvider(() => Validation.Analysis(value, reviewBatch, [reviewScene], reviewSpeech)); }
                        catch (StudioException ex) when (ex.Code == Failure.InvalidProviderResponse)
                        {
                            CheckBoundary();
                            value = await provider.AnalyzeVideoChunkAsync(context with { Key = reviewKey + "-repair" }, clipPath,
                                [reviewScene], reviewSpeech, reviewBatch, reviewStart, ex.Message + " Correct every evidence or interval issue, or omit the event.", ct);
                            try { ValidateProvider(() => Validation.Analysis(value, reviewBatch, [reviewScene], reviewSpeech)); }
                            catch (StudioException repairError) when (repairError.Code == Failure.InvalidProviderResponse &&
                                repairError.Message.StartsWith("Analysis evidence validation failed:", StringComparison.Ordinal))
                            {
                                value = Validation.ExcludeInvalidAnalysisEvents(value, [reviewScene], reviewSpeech);
                                ValidateProvider(() => Validation.Analysis(value, reviewBatch, [reviewScene], reviewSpeech));
                            }
                        }
                        return (value, []);
                    }
                    finally
                    {
                        try { if (File.Exists(clipPath)) File.Delete(clipPath); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { reviewTempCleanupFailed = true; }
                    }
                }, ct, () => Hit("video-review"));
                var improved = reviewed.Events.Where(e => e.Confidence > uncertain.Confidence &&
                    e.Certainty == "observed" && e.FrameIds.Length > 0 &&
                    e.SceneIds.Intersect(uncertain.SceneIds, StringComparer.Ordinal).Any())
                    .OrderByDescending(e => e.Confidence).ThenByDescending(e => e.Importance).FirstOrDefault();
                if (improved is null) continue;
                for (var r = 0; r < results.Count; r++)
                    results[r] = results[r] with { Events = results[r].Events.Select(e => e.EventId == uncertain.EventId
                        ? improved with { EventId = e.EventId } : e).ToArray() };
                targetedImproved++;
            }

            var allEvents = results.SelectMany(b => b.Events.Select((e, index) => e with { EventId = $"{b.BatchId}e{index + 1:D3}" }))
                .OrderBy(e => e.StartMs).ThenBy(e => e.EventId).ToArray();
            var selected = allEvents.Length <= 360 ? allEvents : allEvents.GroupBy(e => e.StartMs * 90 / project.Media.DurationMs)
                .SelectMany(g => g.OrderByDescending(e => e.Importance).ThenByDescending(e => e.Confidence).Take(4))
                .OrderBy(e => e.StartMs).ToArray();
            if (selected.Length == 0)
                throw new StudioException(Failure.InsufficientEvidence, "Gemini returned no source-backed events.");

            if (options.AutomaticDuration)
            {
                var chosenSeconds = Editing.ChooseAutomaticDurationSeconds(options.Portrait, scenes, selected);
                options = options with { Seconds = chosenSeconds };
                job = job with { Options = options };
                await store.SaveAsync(job, ct);
            }

            await Enter(Stage.Script, options.AutomaticDuration
                ? $"Analysis selected an automatic length of {options.Seconds} seconds. Writing the evidence-linked script."
                : "Writing an evidence-linked narration and clip plan");
            var wordsPerMinute = options.Style == "Documentary" ? 125 : options.Language == "tl" ? 125 : 135;
            var words = Math.Max(8, options.Seconds * wordsPerMinute / 60);
            var automaticDurationFitted = false;
            var story = await GetStoryAsync(words, null, null);
            if (options.AutomaticDuration)
            {
                var storyWords = story.Segments.Sum(beat => beat.Narration.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
                var availableSeconds = options.Seconds;
                var fittedSeconds = Editing.FitAutomaticDurationSeconds(storyWords, wordsPerMinute, availableSeconds);
                options = options with { Seconds = fittedSeconds };
                story = story with { TargetDurationMs = options.TargetMs };
                job = job with { Options = options };
                await store.SaveAsync(job, ct);
                ValidateProvider(() => Validation.Story(story, options, selected, scenes, fixture));
                automaticDurationFitted = true;
                await Enter(Stage.Script,
                    $"Automatic duration fitted the evidence-linked narration to {options.Seconds} seconds. Checking voice pace and footage.");
                words = storyWords;
            }
            if (options.Music is not null)
            {
                Artifacts.SafePath(options.Music);
                if (!File.Exists(options.Music))
                    throw new StudioException(Failure.InvalidInput, "The selected music file is missing.");
            }
            var voices = await GetVoicesAsync(story);
            for (var durationFit = 0; !fixture && durationFit <= 5; durationFit++)
            {
                var estimate = (voices.Sum(v => v.Samples) + (voices.Length - 1) * 5760) / 48;
                if (Editing.WithinTarget(estimate, options.TargetMs)) break;
                var tempo = estimate / (double)options.TargetMs;
                if (tempo is >= .95 and <= 1.05)
                {
                    for (var i = 0; i < voices.Length; i++)
                    {
                        var path = Artifacts.Under(root, $"{prefix}narration/{voices[i].AudioAssetId}/voice.wav");
                        voices[i] = await media.AdjustVoiceTempoAsync(path, voices[i], tempo, ct);
                    }
                    break;
                }
                if (durationFit == 5) break;
                var actualWords = story.Segments.Sum(beat => beat.Narration.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
                words = Editing.FitWordBudget(actualWords, options.TargetMs, estimate,
                    Math.Max(8, (int)Math.Ceiling(options.Seconds * 1.55)), options.Seconds * 3);
                await Enter(Stage.Script, $"Adjusting the script to measured narration pace (pass {durationFit + 1} of 5)");
                story = await GetStoryAsync(words,
                    $"MEASURED DURATION REPAIR: The previous script had {actualWords} words and synthesized to {estimate / 1000d:F1} seconds; the requested target is {options.Seconds} seconds. Rewrite toward {words} total words so the synthesized narration fills the target. Preserve the evidenced facts and chronology, remove or add only source-supported narration, and do not use filler.", story);
                voices = await GetVoicesAsync(story);
            }
            var finalVoiceMs = (voices.Sum(v => v.Samples) + (voices.Length - 1) * 5760) / 48;
            if (!fixture && options.AutomaticDuration && !Editing.WithinTarget(finalVoiceMs, options.TargetMs))
            {
                var supportedMaximum = Math.Min(options.Seconds, options.Portrait ? 180 : 600);
                var measuredSeconds = Math.Clamp((int)Math.Round(finalVoiceMs / 1000d), 30, supportedMaximum);
                if (measuredSeconds != options.Seconds)
                {
                    options = options with { Seconds = measuredSeconds };
                    story = story with { TargetDurationMs = options.TargetMs };
                    job = job with { Options = options };
                    await store.SaveAsync(job, ct);
                    await Enter(Stage.Timeline,
                        $"Automatic length matched the measured narration at {options.Seconds} seconds.");
                }
            }

            await Enter(Stage.Timeline, "Scheduling source cuts and narration on a 30 fps timeline");
            Directory.CreateDirectory(output);
            var cropAnchors = options.Portrait && project.Media.Width > project.Media.Height
                ? await Artifacts.CachedAsync<CropAnchor[]>(Artifacts.Under(root, prefix + "face-crops"),
                    Artifacts.Key(new { evidenceKey, Detector = "opencv-haar-alt2-1", Smoothing = "scene-ema-0.65", MinimumConfidence = .6 }),
                    async () => (await media.SubjectAnchorsAsync(evidenceDir, evidence.Manifest.Scenes,
                        options.Width / (double)options.Height, ct), []), ct, () => Hit("face-crops"))
                : [];
            Timeline timeline;
            for (var footageRepair = 0; ; footageRepair++)
            {
                try
                {
                    timeline = Editing.Build(project, job, story, voices, cropAnchors);
                    break;
                }
                catch (StudioException ex) when (!fixture && ex.Code == Failure.InsufficientEvidence && footageRepair < 3)
                {
                    await Enter(Stage.Script, $"Refitting narration to measured speech and relevant footage (attempt {footageRepair + 1})");
                    story = await GetStoryAsync(words,
                        $"Measured narration exceeded available distinct footage: {ex.Message} Shorten the affected beat or add relevant unused scenes tied to its cited events. Keep narration plain and evidence-grounded. Fit the requested total duration across all beats.", story);
                    voices = await GetVoicesAsync(story);
                }
            }
            await Artifacts.WriteAsync(Path.Combine(output, "script.json"), story, ct);
            await Artifacts.WriteAsync(Path.Combine(output, "timeline.json"), timeline, ct);
            var script = string.Join(Environment.NewLine + Environment.NewLine, story.Segments.Select(b => b.Narration));
            await Artifacts.WriteBytesAsync(Path.Combine(output, "script.txt"), Encoding.UTF8.GetBytes(script), ct);
            await Enter(Stage.Captions, "Writing SRT and ASS from locally aligned speech");
            var cues = await Editing.CaptionsAsync(output, timeline, voices, options.Captions, ct, options.CaptionStyle);
            var audio = voices.DistinctBy(v => v.AudioAssetId).ToDictionary(v => v.AudioAssetId,
                v => Artifacts.Under(root, $"{prefix}narration/{v.AudioAssetId}/voice.wav"));
            await Enter(Stage.Render, capCut is null ? "Rendering legacy test fixture" :
                "Building the editable CapCut project and packaging its media");
            var report = await BuildResultAsync(project, source, output, timeline, options, audio, cues, progress, ct);
            await Enter(Stage.Quality, "Publishing the quality report");
            var warnings = report.Warnings.Concat(doctor.Warnings).ToList();
            if (HasSourceReuse(timeline)) warnings.Add("A short source excerpt was repeated to cover a small narration timing gap.");
            var sourceNotes = results.SelectMany(b => b.Warnings).Concat(story.Warnings)
                .Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
            if (sourceNotes.Length > 0)
                warnings.Add($"Source analysis noted: {string.Join(" | ", sourceNotes.Select(w => w.Length <= 180 ? w : w[..177] + "…"))}");
            if (targetedCandidates.Length > 0)
                warnings.Add($"Targeted video evidence reviewed {Math.Min(targetedCandidates.Length, 2)} ambiguous/low-confidence event(s); {targetedImproved} event(s) improved by confidence and visual evidence checks.");
            if (reviewTempCleanupFailed) warnings.Add("A temporary targeted-review clip could not be removed. Delete it from the local workspace after closing the job.");
            if (fixture) warnings.Add("TEST FIXTURE: synthetic audio and scripted test providers.");
            if (project.Media.Hdr) warnings.Add("HDR source detected. Review SDR color before export.");
            var hasRequiredCaptions = options.Captions == "Off" || cues > 0;
            if (options.Captions != "Off" && voices.Any(v => v.Match < .88))
                warnings.Add("Local speech alignment was imperfect; review the editable captions.");
            if (!hasRequiredCaptions) warnings.Add("No usable caption phrases were aligned. Turn captions off or retry with a configured Whisper model.");
            // ASR mismatch can flag the captions for editing but must not block a draft
            // when it still contains captions and the structural CapCut checks pass.
            var aligned = fixture || hasRequiredCaptions;
            report = report with { Warnings = warnings.Distinct().ToArray(), Passed = report.Passed && aligned };
            await Artifacts.WriteAsync(Path.Combine(output, "qc.json"), report, ct);
            await Artifacts.WriteAsync(Path.Combine(output, "generation-report.json"), new
            {
                SchemaVersion = "1.0", project.SourceHash, Provider = identity, PromptVersions = new[] { "analysis-4", "story-10", "tts-3" },
                timings, cacheHits, doctor.Ffmpeg, doctor.Ffprobe, TestFixture = fixture, report, Usage = (await store.UsageAsync(ct)).Where(u => u.Call.JobId == id).ToArray()
            }, ct);
            job = job with { Status = report.Passed ? JobStatus.Completed : JobStatus.NeedsReview,
                Message = report.Passed ? fixture ? "Synthetic fixture passed QC." : "Result passed automated QC." : string.Join(" ", report.Warnings),
                Error = report.Passed ? null : Failure.NeedsReview };

            async Task<Story> GetStoryAsync(int budget, string? revision, Story? previous)
            {
                var storyProvider = identity.Split('|').ElementAtOrDefault(options.OpenAi ? 2 : 1) ?? identity;
                var key = Artifacts.Key(new { selected, options.Seconds, options.Portrait, options.Language, options.Style,
                    storyProvider, options.OpenAi, budget, revision, previous, Prompt = "story-10", Schema = "1.0" });
                return await Artifacts.CachedAsync<Story>(Artifacts.Under(root, prefix + "scripts"), key, async () =>
                {
                    var availableScenes = scenes.Where(s => selected.Any(e => e.SceneIds.Contains(s.SceneId))).ToArray();
                    var feedback = revision;
                    var prior = previous;
                    for (var attempt = 0; ; attempt++)
                    {
                        var requestKey = attempt == 0 ? key : key + $"-repair-{attempt}";
                        var value = await provider.StoryAsync(context with { Key = requestKey }, options, selected,
                            availableScenes, budget, feedback, prior, ct);
                        var footageRefit = revision?.StartsWith(
                            "Measured narration exceeded available distinct footage:", StringComparison.Ordinal) == true;
                        value = Validation.BoundStoryClipsToScenes(value, selected, scenes,
                            expandToSceneBounds: attempt > 0 || footageRefit);
                        try
                        {
                            ValidateProvider(() => Validation.Story(value, options, selected, scenes, fixture,
                                enforceMinimumWordCount: !options.AutomaticDuration || automaticDurationFitted));
                            return (value, []);
                        }
                        catch (StudioException ex) when (ex.Code == Failure.InvalidProviderResponse &&
                            attempt < (options.AutomaticDuration ? 5 : 3))
                        {
                            CheckBoundary();
                            prior = value;
                            var actualWords = value.Segments.Sum(beat => beat.Narration.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
                            var minimumWords = (int)Math.Ceiling(options.Seconds * 1.55);
                            var maximumWords = (int)Math.Floor(options.Seconds * 3.1);
                            var footageShortage = ex.Message.StartsWith("Beat ", StringComparison.Ordinal) &&
                                ex.Message.Contains("distinct candidate footage", StringComparison.OrdinalIgnoreCase);
                            if (options.AutomaticDuration && footageShortage)
                                budget = Math.Max(8, (int)Math.Floor(budget * .85));
                            feedback = ex.Message.StartsWith("The script has ", StringComparison.Ordinal)
                                ? $"SCRIPT LENGTH REPAIR: the previous script contains {actualWords} words. Rewrite it to {minimumWords}–{maximumWords} total words, aiming near {budget}. Keep its strongest source-supported story beats; remove repetition if too long and add concise, evidenced context if too short. Do not pad or invent."
                                : footageShortage
                                    ? $"FOOTAGE-FIT SCRIPT REPAIR: {ex.Message} The stated word ceiling is calculated from distinct relevant footage already available to this beat. Shorten the named beat substantially to that ceiling, or add enough relevant, non-overlapping scene time from its cited events to cover the narration. Do not make a token edit, repeat source ranges, or add unsupported detail. The revised total word goal is {budget}; preserve the main source-supported story points and remove lower-priority detail."
                                    : $"TARGETED SCRIPT REPAIR: {ex.Message} Fix only the affected beat(s). Use relevant analyzed scenes cited by that beat when available. Keep narration concise, retain the story's key source-supported facts, and do not invent details.";
                        }
                    }
                }, ct, () => Hit("story"));
            }

            async Task<VoiceAsset[]> GetVoicesAsync(Story approved)
            {
                await Enter(Stage.Voice, "Synthesizing narration with Gemini TTS and checking it locally");
                var items = new List<VoiceAsset>();
                foreach (var beat in approved.Segments)
                {
                    CheckBoundary();
                    var key = Artifacts.Key(new { beat.Narration, options.Voice, options.Language, options.Style, options.VoiceVibe,
                speechModelHash, Provider = identity.Split('|').ElementAtOrDefault(3) ?? identity, Prompt = "tts-3-speech-bounds-1" });
                    var cache = Artifacts.Under(root, prefix + "narration");
                    var dir = Artifacts.Under(cache, key);
                    var voice = await Artifacts.CachedAsync<VoiceAsset>(cache, key, async () =>
                    {
                        var wav = await provider.SynthesizeAsync(context with { Key = key }, options, beat.Narration, ct);
                        var value = await media.PrepareVoiceAsync(wav, beat.Narration, key, dir, fixture, ct);
                        return (value, ["voice.wav"]);
                    }, ct, () => Hit("voice"));
                    var voicePath = Artifacts.Under(root, $"{prefix}narration/{voice.AudioAssetId}/voice.wav");
                    items.Add(await media.MeasureVoiceAsync(voicePath, voice, ct));
                    progress?.Report(new StageProgress(Stage.Voice, $"Prepared narration beat {items.Count} of {approved.Segments.Length}",
                        (double)items.Count / approved.Segments.Length));
                }
                return items.ToArray();
            }
        }
        catch (PauseAtCheckpoint)
        {
            job = job with { Status = JobStatus.Paused, Message = "Paused at a safe boundary. Resume to reuse verified checkpoints." };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            job = job with { Status = isPause?.Invoke() == true ? JobStatus.Paused : JobStatus.Cancelled,
                Message = "Stopped. Verified checkpoints are available on resume." };
        }
        catch (StudioException ex)
        {
            var status = ex.Code switch
            {
                Failure.NeedsReview or Failure.InsufficientEvidence => JobStatus.NeedsReview,
                Failure.CloudConsentRequired or Failure.CredentialsMissing or Failure.ModelUnavailable or Failure.RateLimited or
                    Failure.QuotaExceeded or Failure.BudgetExceeded or Failure.UnknownCharge or Failure.DependencyMissing => JobStatus.Blocked,
                _ => JobStatus.Failed
            };
            job = job with { Status = status, Message = ex.Message, Error = ex.Code };
        }
        catch (IOException ex)
        {
            job = job with { Status = JobStatus.Failed,
                Message = $"A file operation failed: {ex.Message} Check disk space, permissions, and the workspace path." };
        }
        catch (UnauthorizedAccessException ex)
        {
            job = job with { Status = JobStatus.Failed,
                Message = $"Narravo could not access a workspace file: {ex.Message} Check folder permissions." };
        }
        catch (JsonException ex)
        {
            job = job with { Status = JobStatus.Failed,
                Message = $"A local artifact contains invalid JSON: {ex.Message} Resume to regenerate the damaged checkpoint." };
        }
        job = job with { UpdatedUtc = DateTimeOffset.UtcNow };
        await store.SaveAsync(job, CancellationToken.None);
        return job;
    }

    static string? MusicPath(string revision, string? name)
    {
        if (name is null) return null;
        var original = Artifacts.Under(revision, name);
        return File.Exists(original) ? original : Artifacts.Under(revision, $"{ICapCutOutput.Folder}/assets/audio/{name}");
    }

    Task<Quality> BuildResultAsync(Project project, string source, string output, Timeline timeline, GenerationOptions options,
        IReadOnlyDictionary<string, string> audio, int cues, IProgress<StageProgress>? progress, CancellationToken ct) =>
        capCut is null ? media.RenderAsync(source, output, timeline, options, audio, cues, progress, ct)
            : capCut.BuildAsync(project, source, output, timeline, options, audio, cues, ct);

    public Task RelinkCapCutAsync(string package, CancellationToken ct) => CapCut().RelinkAsync(package, ct);

    public Task<string> InstallCapCutAsync(string package, CancellationToken ct) => CapCut().InstallAsync(package, ct);

    ICapCutOutput CapCut() => capCut ??
        throw new StudioException(Failure.DependencyMissing, "CapCut export is unavailable in this host.");

    public async Task ExportAsync(Job job, string destination, bool allowReview, CancellationToken ct)
    {
        if (job.Status != JobStatus.Completed && !(allowReview && job.Status == JobStatus.NeedsReview))
            throw new StudioException(Failure.InvalidInput, "Select a finished result and acknowledge any review warnings.");
        using var lease = store.Lock();
        destination = Path.GetFullPath(destination);
        Artifacts.SafePath(destination);
        var source = Artifacts.Under(store.ProjectPath(job.ProjectId), Revision(job.Id));
        var sidecars = new[] { "captions.srt", "captions.ass", "script.txt", "script.json", "timeline.json", "qc.json", "generation-report.json" };
        var manifest = await Artifacts.ReadAsync<Quality>(Artifacts.Under(source, "qc.json"), ct);
        var capCutOutput = CapCut();
        var package = Artifacts.Under(source, ICapCutOutput.Folder);
        var draft = Artifacts.Under(package, "draft_content.json");
        if (!File.Exists(draft))
        {
            var project = (await store.ProjectsAsync(ct)).SingleOrDefault(p => p.Id == job.ProjectId)
                ?? throw new StudioException(Failure.InvalidInput, "The source project was removed.");
            var timeline = await Artifacts.ReadAsync<Timeline>(Artifacts.Under(source, "timeline.json"), ct);
            var projectRoot = store.ProjectPath(project.Id);
            var cache = job.Fixture ? "fixture/narration" : "narration";
            var audio = timeline.Segments.Select(s => s.AudioAssetId).Distinct().ToDictionary(id => id,
                id => Artifacts.Under(projectRoot, $"{cache}/{id}/voice.wav"));
            var options = job.Options with { Music = MusicPath(source, job.Options.Music) };
            manifest = await capCutOutput.BuildAsync(project, Artifacts.Under(projectRoot, project.SourceFile), source,
                timeline, options, audio, manifest.Cues, ct);
            await Artifacts.WriteAsync(Artifacts.Under(source, "qc.json"), manifest, ct);
        }
        else if (await Artifacts.HashAsync(draft, ct) != manifest.Sha256)
            throw new StudioException(Failure.InvalidInput, "The workspace draft changed after QC. Generate a new revision.");
        await capCutOutput.CopyAsync(package, destination, sidecars.Select(file => Artifacts.Under(source, file)).ToArray(), ct);
    }

    static void ValidateProvider(Action validate)
    {
        try { validate(); }
        catch (Exception ex) when (ex is NullReferenceException or ArgumentNullException or InvalidOperationException)
        {
            throw new StudioException(Failure.InvalidProviderResponse, "Provider returned null or malformed contract members.");
        }
    }

    sealed class PauseAtCheckpoint : Exception;

    static void CheckSpace(string path, long needed)
    {
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (drive.AvailableFreeSpace < needed)
            throw new StudioException(Failure.DiskFull, "Free more workspace disk space before continuing.");
    }

    static bool HasSourceReuse(Timeline timeline)
    {
        foreach (var group in timeline.Segments.SelectMany(segment => segment.Clips).GroupBy(clip => clip.SceneId, StringComparer.Ordinal))
        {
            long furthestEnd = -1;
            foreach (var clip in group.OrderBy(clip => clip.SourceStartMs).ThenBy(clip => clip.SourceEndMs))
            {
                if (clip.SourceStartMs < furthestEnd) return true;
                furthestEnd = Math.Max(furthestEnd, clip.SourceEndMs);
            }
        }
        return false;
    }
}








