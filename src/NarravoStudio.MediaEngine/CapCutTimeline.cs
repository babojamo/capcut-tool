using System.Globalization;
using System.Text.RegularExpressions;
using NarravoStudio.Application;
using NarravoStudio.Domain;

namespace NarravoStudio.MediaEngine;

static class CapCutTimeline
{
    internal sealed record Item(double Start, double Duration, string? Path = null, double? SourceStart = null,
        int? Width = null, int? Height = null, double? Volume = null, double? Scale = null, double? X = null,
        double? Y = null, string? Text = null, double? FontSize = null, string? Color = null);
    internal sealed record Track(string Type, string Name, Item[] Items);
    internal sealed record Spec(string Name, int Width, int Height, int Fps, Track[] Tracks);

    internal static Spec Create(Project project, string source, Timeline timeline, GenerationOptions options,
        IReadOnlyDictionary<string, string> narration, double musicSeconds, string srt)
    {
        var sourceWidth = project.Media.Width;
        var sourceHeight = project.Media.Height;
        var contain = Math.Min(timeline.Width / (double)sourceWidth, timeline.Height / (double)sourceHeight);
        var cover = Math.Max(timeline.Width / (double)sourceWidth, timeline.Height / (double)sourceHeight);
        var cuts = timeline.Segments.SelectMany(s => s.Clips).Select(c =>
        {
            var duration = c.OutputFrameCount / (double)timeline.Fps;
            var sourceStart = Math.Clamp(c.SourceStartMs / 1000d, 0, Math.Max(0, project.Media.VideoMs / 1000d - duration));
            var fill = c.CropMode == "smart";
            return new Item(c.OutputStartFrame / (double)timeline.Fps, duration, source, sourceStart,
                sourceWidth, sourceHeight, 0, fill ? cover / contain : 1,
                fill ? (.5 - c.CropX) * (sourceWidth * cover / timeline.Width - 1) * 2 : 0,
                fill ? (c.CropY - .5) * (sourceHeight * cover / timeline.Height - 1) * 2 : 0);
        }).ToArray();
        var tracks = new List<Track>
        {
            new("video", "Source cuts", cuts),
            new("audio", "Narration", timeline.Segments.Select(s => new Item(
                s.AudioStartSample / (double)timeline.SampleRate, s.AudioSampleCount / (double)timeline.SampleRate,
                narration[s.AudioAssetId], Volume: 1)).ToArray())
        };
        if (options.Music is { } music)
        {
            var end = timeline.TotalFrames / (double)timeline.Fps;
            var count = (int)Math.Ceiling(end / musicSeconds);
            if (count > 2048)
                throw new StudioException(Failure.InvalidInput, "Choose a longer music track for this timeline.");
            tracks.Add(new Track("audio", "Music", Enumerable.Range(0, count)
                .Select(i => new Item(i * musicSeconds, Math.Min(musicSeconds, end - i * musicSeconds), music, Volume: .25))
                .Where(i => i.Duration >= .000001).ToArray()));
        }
        var captions = ParseCaptions(srt, timeline, options);
        if (captions.Length > 0) tracks.Add(new Track("text", "Captions", captions));
        return new Spec(project.Name, timeline.Width, timeline.Height, timeline.Fps, tracks.ToArray());
    }

    static Item[] ParseCaptions(string srt, Timeline timeline, GenerationOptions options)
    {
        if (options.Captions == "Off") return [];
        var design = options.CaptionStyle ?? new CaptionDesign();
        const double widthPerFontUnit = .0048;
        var maxWidth = (1 - 2 * design.SafeAreaPercent / 100d) / widthPerFontUnit;
        return Regex.Split(srt.Replace("\r\n", "\n").Trim(), @"\n\s*\n")
            .Where(block => !string.IsNullOrWhiteSpace(block)).Select(block =>
            {
                var lines = block.Split('\n');
                var times = lines[1].Split(" --> ", StringSplitOptions.TrimEntries);
                var start = Timestamp(times[0]);
                var end = Timestamp(times[1]);
                var size = timeline.Width < timeline.Height ? 12d : 10d;
                if (options.Captions == "Minimal") size *= .8;
                var words = Editing.Words(string.Join(' ', lines.Skip(2)));
                var wrapped = Wrap(words, maxWidth / size);
                while (wrapped.Count > 3 && size > 1)
                {
                    size -= .5;
                    wrapped = Wrap(words, maxWidth / size);
                }
                return new Item(start, end - start, Text: string.Join('\n', wrapped), FontSize: size, Color: design.TextColor,
                    X: 0, Y: -.68 + (design.SafeAreaPercent - 10) * .02 + (wrapped.Count - 1) * .045);
            }).ToArray();
    }

    static double Timestamp(string value) =>
        TimeSpan.ParseExact(value, @"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture).TotalSeconds;

    // CapCut's text units scale with canvas width. Allow extra horizontal space
    // for wide glyphs and break long individual words at grapheme boundaries.
    static List<string> Wrap(string[] words, double columns)
    {
        var lines = new List<string>();
        var line = "";
        double used = 0;
        foreach (var word in words)
        {
            var width = word.EnumerateRunes().Sum(r => r.Value switch
            {
                > 127 => 1.15,
                'W' or 'M' or '@' => 1.05,
                'i' or 'l' or 'I' or '.' or ',' or '\'' => .45,
                _ => .73
            });
            if (line.Length > 0 && used + width + .45 > columns)
            {
                lines.Add(line);
                line = "";
                used = 0;
            }
            if (width > columns)
            {
                var elements = StringInfo.ParseCombiningCharacters(word);
                var chunk = Math.Max(1, (int)(columns / 1.15));
                var begin = 0;
                while (begin + chunk < elements.Length)
                {
                    lines.Add(word[elements[begin]..elements[begin + chunk]]);
                    begin += chunk;
                }
                line = word[elements[begin]..];
                used = (elements.Length - begin) * 1.15;
                continue;
            }
            if (line.Length > 0)
            {
                line += " ";
                used += .45;
            }
            line += word;
            used += width;
        }
        if (line.Length > 0) lines.Add(line);
        return lines;
    }
}
