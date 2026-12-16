using NarravoStudio.Application;
using NarravoStudio.Domain;
using Whisper.net;

namespace NarravoStudio.AI;

public sealed class WhisperSpeech(StudioSettings settings) : ISpeech
{
    public async Task<Speech[]> TranscribeAsync(string wav, string language, CancellationToken ct)
    {
        var model = settings.WhisperModel;
        if (string.IsNullOrWhiteSpace(model) || !Path.IsPathFullyQualified(model) || !File.Exists(model))
            throw new StudioException(Failure.DependencyMissing, "Configure a verified local Whisper model in Settings.");
        Artifacts.SafePath(model);
        Artifacts.SafePath(wav);
        try
        {
            using var factory = WhisperFactory.FromPath(model);
            await using var processor = factory.CreateBuilder().WithLanguage(language).WithTokenTimestamps().WithMaxSegmentLength(60).SplitOnWord()
                .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8)).Build();
            await using var input = File.OpenRead(wav);
            var segments = new List<Speech>();
            await foreach (var result in processor.ProcessAsync(input, ct))
            {
                var text = result.Text.Trim();
                var start = checked((long)result.Start.TotalMilliseconds);
                var end = checked((long)result.End.TotalMilliseconds);
                if (text.Length > 0 && start >= 0 && end > start && !text.StartsWith('[') && !text.StartsWith('('))
                    segments.Add(new Speech($"w{segments.Count + 1:D5}", start, end, text));
            }
            return segments.ToArray();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or InvalidOperationException or
            TypeInitializationException or FileLoadException)
        {
            throw new StudioException(Failure.DependencyMissing, "The Whisper CPU runtime or configured model could not be loaded.");
        }
    }
}



