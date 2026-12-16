using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using NarravoStudio.Application;
using NarravoStudio.Domain;

namespace NarravoStudio.MediaEngine;

public sealed partial class LocalMedia(StudioSettings settings, ISpeech speech, Processes processes) : IMedia
{
    readonly FaceCropTracker subjectTracker = new(Path.Combine(AppContext.BaseDirectory, "Models", "haarcascade_frontalface_alt2.xml"));
    string Ffmpeg => Processes.Resolve(settings.Ffmpeg, "ffmpeg");
    string Ffprobe => Processes.Resolve(settings.Ffprobe, "ffprobe");
    static readonly TimeSpan Long = TimeSpan.FromHours(3);
    static readonly TimeSpan Short = TimeSpan.FromMinutes(2);

    public async Task<DoctorResult> DoctorAsync(CancellationToken ct)
    {
        var root = AppContext.BaseDirectory;
        var version = await processes.RunAsync(Ffmpeg, ["-version"], root, Short, ct);
        var probe = await processes.RunAsync(Ffprobe, ["-version"], root, Short, ct);
        var filters = await processes.RunAsync(Ffmpeg, ["-hide_banner", "-filters"], root, Short, ct);
        var required = new[] { "ass", "loudnorm", "select", "fps", "scale", "pad", "aresample", "blackdetect", "freezedetect", "silencedetect" };
        if (version.Exit != 0 || probe.Exit != 0 || filters.Exit != 0 ||
            required.Any(filter => !Regex.IsMatch(filters.Output, $@"\s{filter}\s")))
            throw new StudioException(Failure.DependencyMissing, "FFmpeg and FFprobe must provide the required filters, including libass.");
        var cpu = await EncodeProbeAsync("libx264", ct);
        var gpu = settings.PreferGpu && await EncodeProbeAsync("h264_nvenc", ct);
        var whisper = !string.IsNullOrWhiteSpace(settings.WhisperModel) && Path.IsPathFullyQualified(settings.WhisperModel) &&
            new FileInfo(settings.WhisperModel) is { Exists: true, Length: > 1_000_000 };
        if (whisper) Artifacts.SafePath(settings.WhisperModel!);
        var warnings = new List<string>();
        if (!cpu) warnings.Add("CPU H.264/AAC encode probe failed.");
        if (settings.PreferGpu && !gpu) warnings.Add("NVENC encode probe failed. Using CPU libx264.");
        if (!whisper) warnings.Add("Configure a verified local Whisper model for production.");
        if (!subjectTracker.IsAvailable)
            warnings.Add("OpenCV face model is missing. Portrait outputs will use fit/pad framing.");
        return new DoctorResult(First(version.Output), First(probe.Output), cpu, gpu, whisper, warnings.ToArray());
    }

    async Task<bool> EncodeProbeAsync(string encoder, CancellationToken ct)
    {
        var result = await FfAsync(["-f", "lavfi", "-i", "color=black:size=320x240:rate=30",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=mono", "-t", "1", "-c:v", encoder, "-c:a", "aac",
            "-f", "null", "-"], AppContext.BaseDirectory, Short, ct);
        return result.Exit == 0;
    }

    public async Task<MediaInfo> ProbeAsync(string path, CancellationToken ct)
    {
        path = Path.GetFullPath(path);
        Artifacts.SafePath(path);
        var result = await processes.RunAsync(Ffprobe, ["-v", "error", "-protocol_whitelist", "file,pipe",
            "-format_whitelist", "mov,matroska,webm", "-show_streams", "-show_format", "-of", "json", path], AppContext.BaseDirectory, Short, ct);
        Ensure(result, Failure.InvalidInput, "FFprobe could not read the selected media.");
        using var doc = JsonDocument.Parse(result.Output);
        var streams = doc.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.FirstOrDefault(s => Get(s, "codec_type") == "video" &&
            (!s.TryGetProperty("disposition", out var disp) || Get(disp, "attached_pic") != "1"));
        if (video.ValueKind == JsonValueKind.Undefined || !int.TryParse(Get(video, "width"), out var width) || width < 2 ||
            !int.TryParse(Get(video, "height"), out var height) || height < 2)
            throw new StudioException(Failure.InvalidInput, "The file does not contain usable video.");
        var audio = streams.FirstOrDefault(s => Get(s, "codec_type") == "audio");
        var format = doc.RootElement.GetProperty("format");
        var videoMs = Millis(Get(video, "duration"));
        if (videoMs <= 0) videoMs = Millis(Get(format, "duration")) - Math.Max(0, Millis(Get(video, "start_time")));
        if (videoMs <= 0 || videoMs > 24L * 60 * 60 * 1000)
            throw new StudioException(Failure.InvalidInput, "The source video duration is unknown or unsupported.");
        var rotation = 0;
        if (video.TryGetProperty("side_data_list", out var side))
            foreach (var data in side.EnumerateArray())
                if (int.TryParse(Get(data, "rotation"), out var value)) rotation = value;
        if (Math.Abs(rotation) % 180 == 90) (width, height) = (height, width);
        return new MediaInfo(videoMs, width, height, audio.ValueKind != JsonValueKind.Undefined, rotation,
            Get(video, "avg_frame_rate") ?? "", Get(video, "codec_name") ?? "", Get(audio, "codec_name"),
            videoMs, Millis(Get(audio, "duration")), Get(video, "color_transfer") is "smpte2084" or "arib-std-b67",
            int.TryParse(Get(audio, "sample_rate"), out var sampleRate) ? sampleRate : 0,
            long.TryParse(Get(video, "nb_frames"), out var frames) ? frames : null);
    }

    public async Task VerifyInputAsync(string path, CancellationToken ct)
    {
        Ensure(await FfAsync(["-v", "error", "-xerror", .. VideoInput(Path.GetFullPath(path)), "-map", "0:V:0",
            "-frames:v", "2", "-an", "-f", "null", "-"], AppContext.BaseDirectory, Short, ct),
            Failure.InvalidInput, "The source video cannot be decoded.");
    }

    public async Task<Evidence> EvidenceAsync(string source, Project project, string directory, bool fixture, CancellationToken ct)
    {
        var duration = project.Media.DurationMs;
        var proxy = Artifacts.Under(directory, "proxy.mp4");
        Directory.CreateDirectory(directory);
        await EncodeOutputAsync(proxy, ["-v", "error", .. VideoInput(source), "-map", "0:V:0", "-an", "-vf",
            "fps=12,scale=640:480:force_original_aspect_ratio=decrease:force_divisible_by=2,setsar=1",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "28", "-pix_fmt", "yuv420p"], ct);

        var boundaries = new SortedSet<long> { 0, duration };
        var detection = await FfAsync(["-v", "info", .. Input(proxy), "-vf", "select='gt(scene,0.30)',showinfo",
            "-an", "-f", "null", "-"], directory, Long, ct, (line, error) =>
        {
            if (!error || !line.Contains("showinfo", StringComparison.Ordinal)) return;
            var match = Pts().Match(line);
            if (match.Success && boundaries.Count < 3000)
            {
                var ms = Millis(match.Groups[1].Value);
                if (ms >= 500 && ms < duration - 500) boundaries.Add(ms);
            }
        });
        Ensure(detection, Failure.RenderFailed, "Scene detection failed.");
        var detected = boundaries.ToArray();
        var sceneBounds = new List<long> { 0 };
        foreach (var cut in detected.Skip(1))
        {
            if (cut != duration && cut - sceneBounds[^1] < 500) continue;
            var span = cut - sceneBounds[^1];
            var start = sceneBounds[^1];
            var parts = (span + 14999) / 15000;
            for (var i = 1; i <= parts; i++) sceneBounds.Add(start + span * i / parts);
        }

        Speech[] transcript = [];
        if (project.Media.HasAudio && !fixture)
        {
            var recorded = new List<Speech>();
            const int step = 298_000;
            for (long start = 0; start < duration; start += step)
            {
                var wav = Artifacts.Under(directory, "source-speech.wav");
                try
                {
                    await EncodeOutputAsync(wav, ["-v", "error", "-ss", Sec(start), .. VideoInput(source), "-t", "300",
                        "-map", "0:a:0", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le"], ct);
                    if (new FileInfo(wav).Length < 3200) continue;
                    foreach (var segment in await speech.TranscribeAsync(wav, "auto", ct))
                    {
                        var a = Math.Max(start + segment.StartMs, recorded.Count > 0 ? recorded[^1].EndMs : 0);
                        var b = Math.Min(duration, start + segment.EndMs);
                        if (b > a && (start == 0 || start + segment.EndMs > start + 1000 || recorded.Count == 0))
                            recorded.Add(new Speech($"t{recorded.Count + 1:D6}", a, b, segment.Text));
                    }
                }
                finally { File.Delete(wav); }
            }
            transcript = recorded.ToArray();
        }

        var framesDir = Artifacts.Under(directory, "frames");
        Directory.CreateDirectory(framesDir);
        var scenes = new List<Scene>();
        for (var i = 1; i < sceneBounds.Count; i++)
        {
            var a = sceneBounds[i - 1];
            var b = sceneBounds[i];
            // Short shots need one representative still; longer shots receive denser, evenly
            // distributed coverage up to four frames. The cap keeps long-source uploads bounded.
            var count = fixture || b - a < 1500 ? 1 : Math.Clamp((int)Math.Ceiling((b - a) / 4_000d), 2, 4);
            var frames = new List<Frame>();
            for (var j = 1; j <= count; j++)
            {
                var at = a + (b - a) * j / (count + 1);
                var id = $"f{i:D5}-{j}";
                var relative = $"frames/{id}.jpg";
                var file = Artifacts.Under(directory, relative);
                await EncodeOutputAsync(file, ["-v", "error", "-ss", Sec(at), .. VideoInput(source), "-map", "0:V:0",
                    "-frames:v", "1", "-vf", "scale=640:480:force_original_aspect_ratio=decrease:force_divisible_by=2",
                    "-q:v", "6", "-update", "1", "-an"], ct);
                var hash = await Artifacts.HashAsync(file, ct);
                if (frames.Any(f => f.Sha256 == hash)) continue;
                frames.Add(new Frame(id, at, relative, hash));
            }
            scenes.Add(new Scene($"s{i:D5}", a, b, frames.ToArray(),
                transcript.Where(t => t.StartMs < b && t.EndMs > a).Select(t => t.Id).ToArray()));
        }
        return new Evidence(new SceneManifest("1.0", project.SourceHash, duration, scenes.ToArray()), transcript);
    }

    public async Task<Speech[]> TranscribeSourceAsync(string source, Project project, string directory, CancellationToken ct)
    {
        if (!project.Media.HasAudio) throw new StudioException(Failure.InvalidInput, "This video has no audio to translate.");
        Directory.CreateDirectory(directory);
        var wav = Artifacts.Under(directory, "source-speech.wav");
        var recorded = new List<Speech>();
        const int step = 298_000;
        try
        {
            for (long start = 0; start < project.Media.DurationMs; start += step)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await EncodeOutputAsync(wav, ["-v", "error", "-ss", Sec(start), .. VideoInput(source), "-t", "300",
                        "-map", "0:a:0", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le"], ct);
                    if (new FileInfo(wav).Length < 3200) continue;
                    foreach (var segment in await speech.TranscribeAsync(wav, "auto", ct))
                    {
                        var speechStart = Math.Max(start + segment.StartMs, recorded.Count > 0 ? recorded[^1].EndMs : 0);
                        var speechEnd = Math.Min(project.Media.DurationMs, start + segment.EndMs);
                        if (speechEnd > speechStart && !string.IsNullOrWhiteSpace(segment.Text))
                            recorded.Add(new Speech($"t{recorded.Count + 1:D6}", speechStart, speechEnd, segment.Text.Trim()));
                    }
                }
                finally { File.Delete(wav); }
            }
            return recorded.ToArray();
        }
        finally { File.Delete(wav); }
    }

    public async Task ExtractReviewClipAsync(string source, long startMs, long endMs, string destination, CancellationToken ct)
    {
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        Artifacts.SafePath(source);
        Artifacts.SafePath(Path.GetDirectoryName(destination)!);
        if (!File.Exists(source) || startMs < 0 || endMs <= startMs || endMs - startMs > 8_000)
            throw new StudioException(Failure.InvalidInput, "A targeted evidence clip must be between 1 and 8 seconds within the local source.");
        var duration = endMs - startMs;
        await EncodeOutputAsync(destination, ["-v", "error", "-ss", Sec(startMs), .. VideoInput(source), "-t", Sec(duration),
            "-map", "0:V:0", "-an", "-vf", "fps=2,scale=640:360:force_original_aspect_ratio=decrease:force_divisible_by=2",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "34", "-movflags", "+faststart"], ct);
        var info = new FileInfo(destination);
        if (info.Length is < 128 or > (8L << 20))
        {
            File.Delete(destination);
            throw new StudioException(Failure.InvalidInput, "The targeted video clip exceeds its 8 MiB transfer bound.");
        }
    }

    public Task<CropAnchor[]> SubjectAnchorsAsync(string evidenceDirectory, Scene[] scenes, double targetAspect, CancellationToken ct) =>
        subjectTracker.AnalyzeAsync(evidenceDirectory, scenes, targetAspect, ct);

    public async Task<VoiceAsset> PrepareVoiceAsync(byte[] wav, string approved, string id, string directory, bool fixture, CancellationToken ct)
    {
        var input = Artifacts.Under(directory, "input.wav");
        var raw = Artifacts.Under(directory, "voice.raw");
        var aligned = Artifacts.Under(directory, "align.wav");
        var voice = Artifacts.Under(directory, "voice.wav");
        try
        {
            await Artifacts.WriteBytesAsync(input, wav, ct);
            await EncodeOutputAsync(raw, ["-v", "error", "-xerror", .. Input(input), "-map", "0:a:0", "-ac", "1", "-ar", "48000",
                "-c:a", "pcm_s16le", "-f", "s16le"], ct);
            var bytes = await File.ReadAllBytesAsync(raw, ct);
            if (bytes.Length < 48000 || bytes.Length > 8_640_000 || bytes.Length % 2 != 0)
                throw new StudioException(Failure.InvalidProviderResponse, "The decoded narration duration is invalid.");
            var (trimStart, trimEnd) = VoiceBounds(bytes);
            var trimmed = bytes.AsMemory(trimStart * 2, (trimEnd - trimStart) * 2);
            await Artifacts.WriteBytesAsync(voice, Wave(trimmed.Span), ct);
            var duration = (trimEnd - trimStart) / 48;
            if (fixture) return new VoiceAsset(id, trimEnd - trimStart, [new Speech("fixture", 0, duration, approved)], 1);

            await EncodeOutputAsync(aligned, ["-v", "error", .. Input(voice), "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le"], ct);
            var heard = await speech.TranscribeAsync(aligned, "auto", ct);
            var expected = Editing.Words(approved);
            var phrases = heard.Select(p => Editing.Words(p.Text)).ToArray();
            var (map, score) = Editing.Align(phrases.SelectMany(p => p).ToArray(), expected);
            var cues = new List<Speech>();
            var offset = 0;
            for (var i = 0; i < heard.Length; i++)
            {
                var matches = map.AsSpan(offset, phrases[i].Length).ToArray().Where(index => index >= 0).ToArray();
                offset += phrases[i].Length;
                if (matches.Length == 0 || matches.Length < phrases[i].Length * .65) continue;
                var text = string.Join(' ', matches.Select(index => expected[index]));
                cues.Add(heard[i] with { Text = text, EndMs = Math.Min(duration, heard[i].EndMs) });
            }
            // Gemini TTS may return a WAV with long quiet lead/tail padding that stays
            // above the amplitude silence threshold. Whisper gives local speech bounds;
            // use those bounds to remove only the outer silence and shift caption times.
            if (heard.Length > 0)
            {
                var speechStartMs = Math.Max(0, heard.Min(p => p.StartMs) - 150);
                var speechEndMs = Math.Min(duration, heard.Max(p => p.EndMs) + 250);
                if (speechEndMs > speechStartMs)
                {
                    var startSample = Math.Clamp((int)Math.Round(speechStartMs * 48d), 0, trimmed.Length / 2);
                    var endSample = Math.Clamp((int)Math.Round(speechEndMs * 48d), startSample, trimmed.Length / 2);
                    if (endSample - startSample >= 4800)
                    {
                        trimmed = trimmed.Slice(startSample * 2, (endSample - startSample) * 2);
                        duration = (endSample - startSample) / 48;
                        await Artifacts.WriteBytesAsync(voice, Wave(trimmed.Span), ct);
                        for (var i = 0; i < cues.Count; i++)
                            cues[i] = cues[i] with
                            {
                                StartMs = Math.Max(0, cues[i].StartMs - speechStartMs),
                                EndMs = Math.Clamp(cues[i].EndMs - speechStartMs, 0, duration)
                            };
                    }
                }
            }
            return new VoiceAsset(id, trimmed.Length / 2, cues.ToArray(), score);
        }
        finally
        {
            File.Delete(input);
            File.Delete(raw);
            File.Delete(aligned);
        }
    }

    public async Task<VoiceAsset> AdjustVoiceTempoAsync(string path, VoiceAsset voice, double speed, CancellationToken ct)
    {
        if (!double.IsFinite(speed) || speed is < .95 or > 1.05)
            throw new StudioException(Failure.InvalidInput, "Narration tempo adjustments must stay between 0.95× and 1.05×.");
        if (Math.Abs(speed - 1) < .001) return voice;
        var adjusted = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".tempo.wav");
        try
        {
            await EncodeOutputAsync(adjusted, ["-v", "error", .. Input(path), "-af",
                "atempo=" + speed.ToString("0.###", CultureInfo.InvariantCulture), "-ac", "1", "-ar", "48000", "-c:a", "pcm_s16le"], ct);
            File.Move(adjusted, path, true);
            var samples = Math.Max(1, (long)Math.Round(voice.Samples / speed));
            return voice with { Samples = samples, Alignment = voice.Alignment.Select(c => c with
            {
                StartMs = Math.Max(0, (long)Math.Round(c.StartMs / speed)),
                EndMs = Math.Max(1, (long)Math.Round(c.EndMs / speed))
            }).ToArray() };
        }
        finally { if (File.Exists(adjusted)) File.Delete(adjusted); }
    }

    public async Task<VoiceAsset> MeasureVoiceAsync(string path, VoiceAsset voice, CancellationToken ct)
    {
        var result = await processes.RunAsync(Ffprobe, ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", path],
            Path.GetDirectoryName(path)!, Long, ct);
        if (result.Exit != 0 || !double.TryParse(result.Output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds <= 0 || seconds > 180)
            throw new StudioException(Failure.InvalidProviderResponse, "Cached narration duration could not be measured locally.");
        var samples = (long)Math.Round(seconds * 48_000);
        var durationMs = samples / 48;
        var alignment = voice.Alignment.Where(c => c.StartMs < durationMs && c.EndMs > c.StartMs)
            .Select(c => c with { EndMs = Math.Min(c.EndMs, durationMs) }).ToArray();
        return voice with { Samples = samples, Alignment = alignment };
    }

    static (int Start, int End) VoiceBounds(byte[] bytes)
    {
        var samples = bytes.Length / 2;
        const int threshold = 320;
        var start = 0;
        var end = samples - 1;
        while (start < samples && Math.Abs((int)System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(start * 2))) < threshold) start++;
        while (end > start && Math.Abs((int)System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(end * 2))) < threshold) end--;
        if (end - start < 4800) throw new StudioException(Failure.InvalidProviderResponse, "Gemini narration is silent or truncated.");
        return (Math.Max(0, start - 3840), Math.Min(samples, end + 5760));
    }

    static string First(string value) => value.Split('\n')[0].Trim();
    static string? Get(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) ? value.ToString() : null;
    static long Millis(string? seconds) => double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
        double.IsFinite(value) && Math.Abs(value) < 1e9 ? (long)Math.Round(value * 1000) : 0;
    static string Sec(long ms) => (ms / 1000m).ToString("0.###", CultureInfo.InvariantCulture);
    static string[] VideoInput(string path) => ["-format_whitelist", "mov,matroska,webm", .. Input(path)];
    static string[] Input(string path) => ["-protocol_whitelist", "file,pipe", "-i", path];
    static void Ensure(Processes.Result result, Failure code, string message)
    {
        if (result.Exit != 0) throw new StudioException(code, $"{message} FFmpeg exit code {result.Exit}.");
    }

    Task<Processes.Result> FfAsync(string[] arguments, string directory, TimeSpan timeout, CancellationToken ct,
        Action<string, bool>? receive = null) =>
        processes.RunAsync(Ffmpeg, ["-hide_banner", "-nostdin", "-filter_threads", "2", "-filter_complex_threads", "2", .. arguments],
            directory, timeout, ct, receive);

    async Task EncodeOutputAsync(string path, string[] arguments, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(path)!;
        var temp = Artifacts.Under(parent, Path.GetFileNameWithoutExtension(path) + ".partial" + Path.GetExtension(path));
        try
        {
            var result = await FfAsync([.. arguments, "-y", temp], parent, Long, ct);
            Ensure(result, Failure.RenderFailed, "A local media conversion failed.");
            if (!File.Exists(temp) || new FileInfo(temp).Length == 0)
                throw new StudioException(Failure.RenderFailed, "Media conversion produced an empty artifact.");
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    static byte[] Wave(ReadOnlySpan<byte> pcm)
    {
        var bytes = new byte[44 + pcm.Length];
        "RIFF"u8.CopyTo(bytes.AsSpan());
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        "data"u8.CopyTo(bytes.AsSpan(36));
        var values = new (int Offset, int Value)[] { (4, bytes.Length - 8), (16, 16), (20, 65537),
            (24, 48000), (28, 96000), (32, 1048578), (40, pcm.Length) };
        foreach (var (offset, value) in values)
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
        pcm.CopyTo(bytes.AsSpan(44));
        return bytes;
    }

    [GeneratedRegex(@"\bpts_time:([0-9.]+)")]
    private static partial Regex Pts();
}




