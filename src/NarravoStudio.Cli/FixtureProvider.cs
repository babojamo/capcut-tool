using System.Buffers.Binary;
using NarravoStudio.AI;
using NarravoStudio.Application;
using NarravoStudio.Domain;

namespace NarravoStudio.Cli;

// Accessible only through the CLI's explicit synthetic fixture mode.
internal sealed class FixtureProvider : IProvider
{
    public string Provenance => "test-fixture-v2";
    public Task CheckAsync(GenerationOptions options, CancellationToken ct) => Task.CompletedTask;

    public Task<Analysis> AnalyzeAsync(AiContext context, Scene[] scenes, Speech[] speech, string batch, string? repair, CancellationToken ct) =>
        Task.FromResult(new Analysis("1.0", batch, "Synthetic test scenes.", scenes.Select((s, i) => new AnalysisEvent(
            $"e{i:D3}", "A synthetic test pattern is visible.", "observed", 1, [s.SceneId], [s.Frames[0].FrameId], [],
            s.StartMs, s.EndMs, 1)).ToArray(), []));

    public Task<Story> StoryAsync(AiContext context, GenerationOptions options, AnalysisEvent[] events, Scene[] scenes, int wordGoal,
        string? repair, Story? previous, CancellationToken ct)
    {
        var beats = new List<Beat>();
        var left = options.TargetMs;
        foreach (var item in events)
        {
            var ms = Math.Min(left, Math.Min(12000, item.EndMs - item.StartMs - 200));
            if (ms < 400) continue;
            var seconds = ms / 1000d;
            var text = FormattableString.Invariant($"Synthetic test beat {seconds:F3} seconds.");
            beats.Add(new Beat($"n{beats.Count:D3}", text, [item.EventId],
                [new CandidateClip(item.SceneIds[0], item.StartMs, item.EndMs)], 1));
            left -= ms;
            if (left < 400) break;
        }
        return Task.FromResult(new Story("1.0", "ready", options.TargetMs, options.Language, "Synthetic fixture",
            "Synthetic test plan.", beats.ToArray(), []));
    }

    public Task<byte[]> SynthesizeAsync(AiContext context, GenerationOptions options, string text, CancellationToken ct)
    {
        var seconds = double.Parse(text.Split(' ')[3], System.Globalization.CultureInfo.InvariantCulture);
        var count = (int)Math.Round(seconds * 24000);
        var pcm = new byte[count * 2];
        for (var i = 0; i < count; i++)
        {
            var phase = (i % 12000) / 12000d;
            var envelope = .7 + .3 * Math.Sin(2 * Math.PI * phase);
            var volume = (short)(6500 * envelope * Math.Sin(2 * Math.PI * 440 * i / 24000));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), volume);
        }
        return Task.FromResult(Providers.Wav(pcm, 24000));
    }
}


