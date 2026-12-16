using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NarravoStudio.Application;
using NarravoStudio.Domain;

namespace NarravoStudio.MediaEngine;

public sealed partial class LocalMedia
{
    public async Task<Quality> RenderAsync(string source, string directory, Timeline timeline, GenerationOptions options,
        IReadOnlyDictionary<string, string> audioPaths, int cueCount, IProgress<StageProgress>? progress, CancellationToken ct)
    {
        var work = Artifacts.Under(directory, "_render");
        Directory.CreateDirectory(work);
        foreach (var entry in Directory.EnumerateFiles(work))
        {
            if (ScratchFile().IsMatch(Path.GetFileName(entry)))
                File.Delete(Artifacts.Under(work, Path.GetFileName(entry)));
        }
        var cuts = timeline.Segments.SelectMany(b => b.Clips).ToArray();
        var created = new List<string>();
        var result = Artifacts.Under(directory, "result.mp4");
        var partial = Artifacts.Under(directory, "result.partial.mp4");
        var warnings = new List<string>();
        var encoder = settings.PreferGpu && await EncodeProbeAsync("h264_nvenc", ct) ? "h264_nvenc" : "libx264";
        try
        {
            long frame = 0;
            var list = new StringBuilder();
            for (var i = 0; i < cuts.Length; i++)
            {
                var cut = cuts[i];
                if (cut.OutputStartFrame != frame || cut.OutputFrameCount <= 0 || cut.SourceStartMs < 0 ||
                    cut.SourceEndMs > timeline.SourceDurationMs || cut.SourceEndMs <= cut.SourceStartMs ||
                    cut.CropMode is not ("fit" or "smart") || !double.IsFinite(cut.CropX) || !double.IsFinite(cut.CropY) ||
                    cut.CropX is < 0 or > 1 || cut.CropY is < 0 or > 1 ||
                    (cut.CropMode == "smart" && cut.CropConfidence < .6 && !cut.CropManual) ||
                    (cut.CropPath?.Length ?? 0) > 16 || (cut.CropPath ?? []).Any(p => p.SourceMs < cut.SourceStartMs ||
                        p.SourceMs >= cut.SourceEndMs || !double.IsFinite(p.X) || !double.IsFinite(p.Y) ||
                        p.X is < 0 or > 1 || p.Y is < 0 or > 1 || !double.IsFinite(p.Confidence) || p.Confidence < .6) ||
                    !(cut.CropPath ?? []).Select(p => p.SourceMs).SequenceEqual((cut.CropPath ?? []).Select(p => p.SourceMs).Order()))
                    throw new StudioException(Failure.RenderFailed, "A cut fails frame or source bounds validation.");
                frame += cut.OutputFrameCount;
                var name = $"clip{i:D5}.mp4";
                var path = Artifacts.Under(work, name);
                created.Add(path);
                var duration = Sec(cut.SourceEndMs - cut.SourceStartMs);
                var scale = cut.CropMode == "smart"
                    ? $"scale={timeline.Width}:{timeline.Height}:force_original_aspect_ratio=increase:force_divisible_by=2:reset_sar=1," +
                      $"crop={timeline.Width}:{timeline.Height}:x={CropOffset("iw-ow", cut.CropPath ?? [], cut.SourceStartMs, cut.CropX, true)}:" +
                      $"y={CropOffset("ih-oh", cut.CropPath ?? [], cut.SourceStartMs, cut.CropY, false)},setsar=1"
                    : $"scale={timeline.Width}:{timeline.Height}:force_original_aspect_ratio=decrease:" +
                      $"force_divisible_by=2:reset_sar=1,pad={timeline.Width}:{timeline.Height}:(ow-iw)/2:(oh-ih)/2,setsar=1";
                var filter = $"trim=duration={duration},setpts=PTS-STARTPTS,fps=30:start_time=0,tpad=stop_mode=clone:stop_duration=0.15,{scale}";
                await EncodeOutputAsync(path, ["-v", "error", "-xerror", "-ss", Sec(cut.SourceStartMs), .. VideoInput(source),
                    "-map", "0:V:0", "-an", "-vf", filter, "-frames:v", Inv(cut.OutputFrameCount), "-c:v", "libx264",
                    "-threads", "3", "-preset", "ultrafast", "-crf", "19", "-pix_fmt", "yuv420p", "-video_track_timescale", "30000"], ct);
                var clipInfo = await ProbeAsync(path, ct);
                if (Math.Abs(clipInfo.DurationMs - cut.OutputFrameCount * 1000.0 / 30) > 2)
                    throw new StudioException(Failure.RenderFailed, "A source cut does not decode to its scheduled frame count.");
                list.AppendLine($"file {name}");
                if (i == cuts.Length - 1 || i % 3 == 0)
                    progress?.Report(new StageProgress(Stage.Render, $"Normalized clip {i + 1} of {cuts.Length}", .6 * frame / timeline.TotalFrames));
            }
            if (frame != timeline.TotalFrames)
                throw new StudioException(Failure.RenderFailed, "The render timeline has missing output frames.");

            var concat = Artifacts.Under(work, "cuts.txt");
            created.Add(concat);
            await Artifacts.WriteBytesAsync(concat, Encoding.ASCII.GetBytes(list.ToString()), ct);
            var rawPath = Artifacts.Under(work, "mix.raw");
            created.Add(rawPath);
            var samples = checked(timeline.TotalFrames * Editing.SamplesPerFrame);
            await using (var raw = new FileStream(rawPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                raw.SetLength(samples * 2);
                long previous = 0;
                foreach (var beat in timeline.Segments)
                {
                    if (beat.AudioStartSample < previous || beat.AudioSampleCount + beat.AudioStartSample > samples)
                        throw new StudioException(Failure.RenderFailed, "Narration exceeds its scheduled sample bounds.");
                    var wav = await File.ReadAllBytesAsync(audioPaths[beat.AudioAssetId], ct);
                    if (wav.Length != 44 + beat.AudioSampleCount * 2 || !wav.AsSpan(36, 4).SequenceEqual("data"u8))
                        throw new StudioException(Failure.RenderFailed, "The narration asset differs from its scheduled sample count.");
                    raw.Position = beat.AudioStartSample * 2;
                    await raw.WriteAsync(wav.AsMemory(44), ct);
                    previous = beat.AudioStartSample + beat.AudioSampleCount;
                }
            }

            var ass = Artifacts.Under(work, "captions.ass");
            if (options.Captions != "Off" && cueCount > 0)
            {
                created.Add(ass);
                await Artifacts.WriteBytesAsync(ass, await File.ReadAllBytesAsync(Path.Combine(directory, "captions.ass"), ct), ct);
            }

            var normalized = Artifacts.Under(work, "normalized.wav");
            created.Add(normalized);
            var end = timeline.TotalFrames / 30d;
            List<string> audioArgs = [ "-v", "error", "-f", "s16le", "-ar", "48000", "-ac", "1", ..Input(rawPath) ];
            var prep = "loudnorm=I=-16:TP=-1.5:LRA=8";
            var trim = $"aresample=48000,apad=whole_len={samples},atrim=end_sample={samples}";
            if (options.Music is not null)
            {
                audioArgs.AddRange(["-stream_loop", "-1", "-format_whitelist", "wav,mp3,mov,flac,ogg", .. Input(Path.GetFullPath(options.Music))]);
                audioArgs.AddRange(["-filter_complex",
                    $"[0:a]{prep},aresample=48000,aformat=channel_layouts=mono,asplit=2[voice][side];" +
                    $"[1:a]aformat=sample_rates=48000:channel_layouts=mono,atrim=duration={Inv(end)},volume=0.11," +
                    $"afade=t=in:d=0.4,afade=t=out:st={Inv(Math.Max(0, end - .6))}:d=0.6[music];" +
                    $"[music][side]sidechaincompress=threshold=0.012:ratio=8:attack=12:release=220[duck];" +
                    $"[voice][duck]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.70:level=false:latency=true,{trim}[mix]", "-map", "[mix]"]);
            }
            else audioArgs.AddRange(["-af", $"{prep},{trim}"]);
            audioArgs.AddRange(["-c:a", "pcm_s16le"]);
            await EncodeOutputAsync(normalized, audioArgs.ToArray(), ct);

            async Task<Processes.Result> FinalEncode(string codec)
            {
                List<string> args = [ "-v", "error", "-progress", "pipe:1", "-f", "concat", "-safe", "1", ..Input(concat),
                    ..Input(normalized), "-map", "0:v:0", "-map", "1:a:0" ];
                if (File.Exists(ass) && options.Captions != "Off" && cueCount > 0) args.AddRange(["-vf", "ass=captions.ass"]);
                args.AddRange(["-frames:v", Inv(timeline.TotalFrames), "-c:v", codec, "-preset", codec == "h264_nvenc" ? "p4" : "veryfast"]);
                args.AddRange(codec == "h264_nvenc" ? ["-cq", "20"] : ["-crf", "19", "-threads", "4"]);
                args.AddRange(["-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "160k", "-ar", "48000",
                    "-movflags", "+faststart", "-y", partial]);
                var watch = Stopwatch.StartNew();
                return await FfAsync(args.ToArray(), work, Long, ct, (line, error) =>
                {
                    if (!error && line.StartsWith("out_time_us=", StringComparison.Ordinal) && watch.ElapsedMilliseconds >= 250 &&
                        long.TryParse(line.AsSpan(12), out var us))
                    {
                        watch.Restart();
                        progress?.Report(new StageProgress(Stage.Render, $"Encoding with {codec}", .6 + .35 * Math.Clamp(us / 1e6 / end, 0, 1)));
                    }
                });
            }

            var encoded = await FinalEncode(encoder);
            if (encoded.Exit != 0 && encoder == "h264_nvenc")
            {
                warnings.Add("NVENC failed during render. The result was encoded with CPU libx264.");
                encoder = "libx264";
                encoded = await FinalEncode(encoder);
            }
            Ensure(encoded, Failure.RenderFailed, "Final MP4 encoding failed.");
            progress?.Report(new StageProgress(Stage.Quality, "Decoding output and measuring audio"));
            var info = await ProbeAsync(partial, ct);
            if (info.Width != timeline.Width || info.Height != timeline.Height || info.VideoCodec != "h264" ||
                info.AudioCodec != "aac" || info.FrameRate != "30/1" || info.AudioRate != 48000 || info.VideoFrames != timeline.TotalFrames ||
                Math.Abs(info.VideoMs - info.AudioMs) > 100 || Math.Abs(info.VideoMs - Math.Round(end * 1000)) > 40)
                throw new StudioException(Failure.RenderFailed, "Final stream format, frame timing, or audio/video endpoint check failed.");

            var quality = await FfAsync(["-v", "info", "-xerror", ..Input(partial), "-map", "0:v:0", "-map", "0:a:0",
                "-vf", "blackdetect=d=1:pix_th=0.08,freezedetect=n=-55dB:d=2",
                "-af", "silencedetect=n=-45dB:d=2,ebur128=peak=true", "-f", "null", "-"], work, Long, ct);
            Ensure(quality, Failure.RenderFailed, "The completed MP4 failed a full decode.");
            var integrated = Measure(quality.Error, @"\bI:\s*(-?[0-9.]+)\s+LUFS");
            var peak = Measure(quality.Error, @"\bPeak:\s*(-?[0-9.]+)\s+dBFS");
            if (quality.Error.Contains("black_start:", StringComparison.Ordinal)) warnings.Add("QC detected black footage lasting at least one second.");
            if (quality.Error.Contains("freeze_start:", StringComparison.Ordinal)) warnings.Add("QC detected static footage lasting at least two seconds.");
            if (quality.Error.Contains("silence_start:", StringComparison.Ordinal)) warnings.Add("QC detected at least two seconds of silence.");
            if (integrated is null || integrated < -28) warnings.Add("Narration loudness is low or could not be measured.");
            if (peak > -1) warnings.Add("Measured true peak is above -1 dBTP.");
            var target = Editing.WithinTarget(info.DurationMs, timeline.TargetDurationMs);
            if (!target) warnings.Add($"Actual length {info.DurationMs / 1000d:F2}s falls outside the target tolerance.");
            var hash = await Artifacts.HashAsync(partial, ct);
            File.Move(partial, result, true);
            return new Quality("1.0", target && integrated is >= -32 && peak is <= 0, info, cuts.Length, cueCount, hash,
                encoder, warnings.ToArray(), integrated, peak);
        }
        finally
        {
            File.Delete(partial);
            foreach (var file in created) File.Delete(file);
            if (Directory.Exists(work) && !Directory.EnumerateFileSystemEntries(work).Any()) Directory.Delete(work);
        }
    }

    [GeneratedRegex(@"^(clip[0-9]{5}(\.partial)?\.mp4|cuts\.txt|mix\.raw|captions\.ass|normalized(\.partial)?\.wav)$")]
    private static partial Regex ScratchFile();

    static string Inv(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    static string CropOffset(string overflow, CropKeyframe[] track, long sourceStartMs, double fallback, bool xAxis)
    {
        if (track.Length == 0) return $"({overflow})*{Inv(fallback)}";
        var points = track.OrderBy(p => p.SourceMs).ToArray();
        static string Coordinate(CropKeyframe point, bool x) => Inv(x ? point.X : point.Y);
        static string Time(CropKeyframe point, long start) => Inv((point.SourceMs - start) / 1000d);
        var expression = Coordinate(points[^1], xAxis);
        for (var i = points.Length - 2; i >= 0; i--)
        {
            var start = Time(points[i], sourceStartMs);
            var stop = Time(points[i + 1], sourceStartMs);
            var first = Coordinate(points[i], xAxis);
            var second = Coordinate(points[i + 1], xAxis);
            var linear = $"{first}+({second}-{first})*(t-{start})/({stop}-{start})";
            expression = $"if(lte(t\\,{stop})\\,{linear}\\,{expression})";
        }
        var firstTime = Time(points[0], sourceStartMs);
        expression = $"if(lte(t\\,{firstTime})\\,{Coordinate(points[0], xAxis)}\\,{expression})";
        return $"'{overflow}*({expression})'";
    }
    static double? Measure(string text, string regex)
    {
        var matches = Regex.Matches(text, regex, RegexOptions.CultureInvariant);
        return matches.Count > 0 && double.TryParse(matches[^1].Groups[1].Value, NumberStyles.Float,
            CultureInfo.InvariantCulture, out var result) ? result : null;
    }
}






