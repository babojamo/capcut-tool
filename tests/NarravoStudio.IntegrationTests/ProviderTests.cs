using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NarravoStudio.AI;
using NarravoStudio.Application;
using NarravoStudio.Domain;
using NarravoStudio.Infrastructure;
using Xunit;

namespace NarravoStudio.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class ProviderTests
{
    static readonly Guid Job = Guid.NewGuid();
    const string GooglePricing = "https://ai.google.dev/gemini-api/docs/pricing";
    const string OpenPricing = "https://developers.openai.com/api/docs/pricing";
    const string Credential = "fixture-key-never-used-on-network";
    static readonly StudioSettings Settings = new()
    {
        GeminiProfile = "free-project", AnalysisModel = "fixture-gemini-model", StoryModel = "fixture-story-model",
        TtsModel = "fixture-tts-model", Voice = "Kore", OpenAiProfile = "paid-project", OpenAiModel = "fixture-openai-model",
        Free = [Verification("analysis", "fixture-gemini-model"), Verification("story", "fixture-story-model"), Verification("tts", "fixture-tts-model")]
    };

    [Fact]
    public async Task GeminiAndOpenAiUseTheirOwnDocumentedEndpointsAndValidateContracts()
    {
        using var setup = await Setup.CreateAsync(async request =>
        {
            var wire = await request.Content!.ReadAsStringAsync();
            if (request.RequestUri!.Host == "api.openai.com")
            {
                Assert.Equal(Credential, request.Headers.Authorization!.Parameter);
                using var body = JsonDocument.Parse(wire);
                Assert.False(body.RootElement.GetProperty("store").GetBoolean());
                Assert.Equal("json_schema", body.RootElement.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
                var story = await File.ReadAllTextAsync(Example("story"));
                return Json(new { status = "completed", output = new[] { new { type = "message", content =
                    new[] { new { type = "output_text", text = story } } } }, usage = new { input_tokens = 100, output_tokens = 200 } });
            }
            Assert.Equal("generativelanguage.googleapis.com", request.RequestUri.Host);
            Assert.Equal(Credential, request.Headers.GetValues("x-goog-api-key").Single());
            Assert.DoesNotContain(Credential, request.RequestUri.AbsoluteUri);
            if (wire.Contains("AUDIO", StringComparison.Ordinal))
            {
                var audio = Providers.Wav(new byte[8000], 24000);
                return Gemini(new { inlineData = new { mimeType = "audio/wav", data = Convert.ToBase64String(audio) } });
            }
            Assert.Contains("responseJsonSchema", wire);
            Assert.Contains("image/jpeg", wire);
            return Gemini(new { text = await File.ReadAllTextAsync(Example("analysis")) });
        }, PaidSettings());
        var manifest = await Artifacts.ReadAsync<SceneManifest>(Example("scene-manifest"), default);
        var actual = new List<Scene>();
        foreach (var scene in manifest.Scenes)
        {
            var frame = scene.Frames[0];
            var path = Artifacts.Under(setup.Root, frame.RelativePath);
            await Artifacts.WriteBytesAsync(path, new byte[] { 255, 216, 255, 217 }, default);
            actual.Add(scene);
        }
        var context = new AiContext(Job, "request", setup.Root);
        var analysis = await setup.Provider.AnalyzeAsync(context, actual.ToArray(), [], "b001", null, default);
        Validation.Analysis(analysis, "b001", actual.ToArray());
        Assert.Equal(2, analysis.Events.Length);
        var voice = await setup.Provider.SynthesizeAsync(context with { Key = "voice" }, new GenerationOptions(), "Test sentence.", default);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(voice, 0, 4));
        var options = new GenerationOptions(6, OpenAi: true);
        var script = await setup.Provider.StoryAsync(context with { Key = "story" },
            options, analysis.Events, actual.ToArray(), 12, null, null, default);
        Validation.Story(script, options, analysis.Events, actual.ToArray(), true);
        var ledger = await setup.Store.UsageAsync(default);
        Assert.Equal(3, ledger.Length);
        Assert.Single(ledger, record => record.Call.Provider == "OpenAI" && record.Actual is > 0);
        Assert.DoesNotContain(Credential, JsonSerializer.Serialize(ledger));
    }

    [Fact]
    public async Task TargetedVideoReviewUsesBoundedInlineGeminiRequestAndNormalQuotaJournal()
    {
        string? payload = null;
        using var setup = await Setup.CreateAsync(async request =>
        {
            Assert.Equal("generativelanguage.googleapis.com", request.RequestUri!.Host);
            Assert.Equal(Credential, request.Headers.GetValues("x-goog-api-key").Single());
            payload = await request.Content!.ReadAsStringAsync();
            var analysis = JsonNode.Parse(await File.ReadAllTextAsync(Example("analysis")))!.AsObject();
            analysis["batchId"] = "r001";
            analysis["events"] = new JsonArray(analysis["events"]![0]!.DeepClone());
            return Gemini(new { text = analysis.ToJsonString() });
        });
        var manifest = await Artifacts.ReadAsync<SceneManifest>(Example("scene-manifest"), default);
        var scene = manifest.Scenes[0];
        var reviewScene = scene with { StartMs = 0, EndMs = 6000 };
        var clip = Path.Combine(setup.Root, "target.mp4");
        await File.WriteAllBytesAsync(clip, new byte[128]);

        var reviewed = await setup.Provider.AnalyzeVideoChunkAsync(new AiContext(Job, "targeted", setup.Root), clip,
            [reviewScene], [], "r001", 0, null, default);

        Assert.Single(reviewed.Events);
        Assert.Contains("\"mimeType\":\"video/mp4\"", payload);
        Assert.Contains("\"inlineData\"", payload);
        Assert.DoesNotContain(Credential, payload);
        var entry = Assert.Single(await setup.Store.UsageAsync(default));
        Assert.Equal("analysis", entry.Call.Stage);
        Assert.Equal("generateContent", entry.Call.Operation);
        Assert.Equal("responded", entry.Outcome);
    }

    [Theory]
    [InlineData(401, Failure.CredentialsMissing, "rejected")]
    [InlineData(403, Failure.CredentialsMissing, "rejected")]
    [InlineData(404, Failure.ModelUnavailable, "rejected")]
    [InlineData(429, Failure.RateLimited, "rate-limited")]
    [InlineData(503, Failure.UnknownCharge, "unknown")]
    public async Task HandlesProviderStatusWithoutLeakingPrivateBody(int status, Failure code, string outcome)
    {
        using var setup = await Setup.CreateAsync(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent(Credential) }));
        var err = await Assert.ThrowsAsync<StudioException>(() => setup.SendAsync());
        Assert.Equal(code, err.Code);
        Assert.DoesNotContain(Credential, err.Message);
        var entries = await setup.Store.UsageAsync(default);
        Assert.Equal(status == 503 ? 3 : 1, entries.Length);
        Assert.All(entries, entry => Assert.Equal(outcome, entry.Outcome));
    }

    [Fact]
    public async Task ProviderDispatchDoesNotRequireLocalConsentQuotaOrPriceConfiguration()
    {
        using var setup = await Setup.CreateAsync(_ => Task.FromResult(Gemini(new { text = "{}" })), new StudioSettings());
        await setup.SendAsync();
        Assert.Equal(1, setup.Handler.Calls);
        Assert.Equal("responded", Assert.Single(await setup.Store.UsageAsync(default)).Outcome);

        await setup.SendAsync(call: Use() with { Model = "unverified-model" });
        Assert.Equal(2, setup.Handler.Calls);
        setup.Secrets.Key = null;
        Assert.Equal(Failure.CredentialsMissing, (await Assert.ThrowsAsync<StudioException>(() => setup.SendAsync())).Code);
        Assert.Equal(2, setup.Handler.Calls);
    }

    [Fact]
    public async Task LocalQuotaAndUnknownOutcomeDoNotBlockSubsequentDispatch()
    {
        using var free = await Setup.CreateAsync(_ => Task.FromResult(Gemini(new { text = "{}" })),
            Settings with { Free = [Verification("analysis", "fixture-gemini-model") with { RequestsPerDay = 1 }] });
        await free.SendAsync();
        await free.SendAsync();
        Assert.Equal(2, free.Handler.Calls);

        var sends = 0;
        using var paid = await Setup.CreateAsync(_ => Task.FromResult(++sends <= 3
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Json(new { ok = true })), new StudioSettings());
        var use = new CloudUse(Job, "story", "OpenAI", "paid-project", "fixture-openai-model", 100, 100, "story");
        Assert.Equal(Failure.UnknownCharge, (await Assert.ThrowsAsync<StudioException>(() => paid.SendAsync(use))).Code);
        var unknown = (await paid.Store.UsageAsync(default))[0];
        Assert.Equal(0, unknown.Reserved);
        Assert.Null(unknown.Actual);
        await paid.SendAsync(use);
        Assert.Equal(4, paid.Handler.Calls);
        Assert.Equal(4, (await paid.Store.UsageAsync(default)).Length);
    }

    [Theory]
    [InlineData("SAFETY", Failure.UnsafeContent)]
    [InlineData("MAX_TOKENS", Failure.InvalidProviderResponse)]
    [InlineData("STOP", Failure.InvalidProviderResponse)]
    public async Task RefusalIncompleteAndInvalidAudioCannotSucceed(string finish, Failure failure)
    {
        using var setup = await Setup.CreateAsync(_ => Task.FromResult(Gemini(new { text = "text, not audio" }, finish)));
        var result = await Assert.ThrowsAsync<StudioException>(() => setup.Provider.SynthesizeAsync(
            new AiContext(Job, "test", setup.Root), new GenerationOptions(), "Test.", default));
        Assert.Equal(failure, result.Code);
    }

    [Fact]
    public async Task ExampleSceneAndTimelineAreLocallyConsistentAndUnknownClipIsRejected()
    {
        var manifest = await Artifacts.ReadAsync<SceneManifest>(Example("scene-manifest"), default);
        var script = await Artifacts.ReadAsync<Story>(Example("story"), default);
        var analysis = await Artifacts.ReadAsync<Analysis>(Example("analysis"), default);
        var timeline = await Artifacts.ReadAsync<Timeline>(Example("timeline"), default);
        Validation.Manifest(manifest, []);
        Validation.Analysis(analysis, "b001", manifest.Scenes);
        Validation.Story(script, new GenerationOptions(6), analysis.Events, manifest.Scenes, true);
        Assert.Equal(timeline.TotalFrames, timeline.Segments.Sum(s => s.OutputFrameCount));
        var altered = script with { Segments = [script.Segments[0] with { CandidateClips = [new("missing", 0, 100)] }] };
        Assert.Equal(Failure.InvalidProviderResponse, Assert.Throws<StudioException>(() =>
            Validation.Story(altered, new GenerationOptions(6), analysis.Events, manifest.Scenes, true)).Code);
    }

    [Fact]
    public async Task InvalidAnalysisReferencesAreExcludedAfterRepairWithoutChangingValidEvents()
    {
        var manifest = await Artifacts.ReadAsync<SceneManifest>(Example("scene-manifest"), default);
        var analysis = await Artifacts.ReadAsync<Analysis>(Example("analysis"), default);
        var invalid = analysis.Events[0] with { TranscriptIds = ["unknown-transcript"] };
        var mixed = analysis with { Events = [analysis.Events[0], invalid, analysis.Events[1]] };

        var filtered = Validation.ExcludeInvalidAnalysisEvents(mixed, manifest.Scenes, []);

        Assert.Equal(2, filtered.Events.Length);
        Assert.Contains("Excluded 1 analysis event", Assert.Single(filtered.Warnings));
        Validation.Analysis(filtered, "b001", manifest.Scenes);
    }

    [Fact]
    public void StoryRejectsInsufficientDistinctClipDurationBeforeNarrationIsSynthesized()
    {
        var scenes = new[] { new Scene("s1", 0, 60_000, [new Frame("f1", 1000, "evidence/f1.jpg", new string('a', 64))], []) };
        var events = new[] { new AnalysisEvent("e1", "A visible object moves.", "observed", .9, ["s1"], ["f1"], [], 0, 60_000, .8) };
        var narration = string.Join(' ', Enumerable.Repeat("grounded", 120));
        var story = new Story("1.0", "ready", 60_000, "en", "Title", "Summary",
            [new Beat("beat1", narration, ["e1"], [new CandidateClip("s1", 0, 1000)], .8)], []);

        var error = Assert.Throws<StudioException>(() => Validation.Story(story, new GenerationOptions(60), events, scenes, false));

        Assert.Equal(Failure.InvalidProviderResponse, error.Code);
        Assert.Contains("enough distinct candidate footage", error.Message);
    }

    [Fact]
    public void RepairedStoryClipIsClippedToVerifiedSceneWithoutExpandingEvidence()
    {
        var scenes = new[] { new Scene("s1", 1_000, 5_000, [new Frame("f1", 1_200, "evidence/f1.jpg", new string('a', 64))], []) };
        var events = new[] { new AnalysisEvent("e1", "A visible object moves.", "observed", .9, ["s1"], ["f1"], [], 1_000, 5_000, .8) };
        var story = new Story("1.0", "ready", 6_000, "en", "Title", "Summary",
            [new Beat("beat1", "Grounded narration.", ["e1"], [new CandidateClip("s1", 0, 6_000)], .8)], []);

        var bounded = Validation.BoundStoryClipsToScenes(story, events, scenes);

        Assert.Equal(new CandidateClip("s1", 1_000, 5_000), Assert.Single(bounded.Segments[0].CandidateClips));
        Assert.Contains("verified scene limits", Assert.Single(bounded.Warnings));
        Validation.Story(bounded, new GenerationOptions(6), events, scenes, true);
    }

    [Fact]
    public void RepairedStoryDropsClipThatDoesNotIntersectItsVerifiedScene()
    {
        var scenes = new[] { new Scene("s1", 1_000, 5_000, [new Frame("f1", 1_200, "evidence/f1.jpg", new string('a', 64))], []) };
        var events = new[] { new AnalysisEvent("e1", "A visible object moves.", "observed", .9, ["s1"], ["f1"], [], 1_000, 5_000, .8) };
        var story = new Story("1.0", "ready", 6_000, "en", "Title", "Summary",
            [new Beat("beat1", "Grounded narration.", ["e1"], [new CandidateClip("s1", 6_000, 7_000)], .8)], []);

        var bounded = Validation.BoundStoryClipsToScenes(story, events, scenes);

        Assert.Empty(bounded.Segments[0].CandidateClips);
        Assert.Throws<StudioException>(() => Validation.Story(bounded, new GenerationOptions(6), events, scenes, true));
    }

    static string Example(string name) => Path.Combine(AppContext.BaseDirectory, "examples", name + ".example.json");
    static FreeVerification Verification(string stage, string model) =>
        new("free-project", model, stage, DateTimeOffset.UtcNow.AddMinutes(-2), 100, true, GooglePricing, 50, 5_000_000);
    static StudioSettings PaidSettings() => Settings with { PaidEnabled = true, JobUsd = 1, MonthlyUsd = 1, DailyUsd = 1,
        Prices = [new Price("paid-project", "OpenAI", "fixture-openai-model", "story", DateTimeOffset.UtcNow.AddMinutes(-2), OpenPricing, 1, 1)] };
    static CloudUse Use() => new(Job, "analysis", "Gemini", "free-project", "fixture-gemini-model", 500, 500, "analysis");
    static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json") };
    static HttpResponseMessage Gemini(object part, string finish = "STOP") => Json(new
    {
        candidates = new[] { new { finishReason = finish, content = new { parts = new[] { part } } } },
        usageMetadata = new { promptTokenCount = 100, candidatesTokenCount = 80 }, responseId = "fixture-response"
    });

    sealed class Setup : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "NarravoHttp-" + Guid.NewGuid().ToString("N"));
        public Workspace Store { get; }
        public Stub Handler { get; }
        public KeyStore Secrets { get; } = new();
        readonly HttpClient http;
        readonly GuardedHttp guarded;
        public Providers Provider { get; }

        Setup(Func<HttpRequestMessage, Task<HttpResponseMessage>> send, StudioSettings settings)
        {
            Store = new Workspace(Path.Combine(Root, "data"), Path.Combine(Root, "workspace"));
            Handler = new Stub(send);
            http = new HttpClient(Handler);
            guarded = new GuardedHttp(http, Store, Secrets, settings);
            Provider = new Providers(guarded, settings);
        }

        public static async Task<Setup> CreateAsync(Func<HttpRequestMessage, Task<HttpResponseMessage>> send, StudioSettings? settings = null)
        {
            var setup = new Setup(send, settings ?? Settings);
            await setup.Store.InitializeAsync(default);
            return setup;
        }

        public Task<string> SendAsync(CloudUse? call = null) =>
            guarded.SendAsync(call ?? Use(), new { test = true }, _ => "ok", default);

        public void Dispose()
        {
            http.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    sealed class Stub(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return send(request);
        }
    }

    sealed class KeyStore : ISecretStore
    {
        public string? Key { get; set; } = Credential;
        public Task<Credential?> ReadAsync(string provider, string profile, CancellationToken ct) =>
            Task.FromResult(Key is null ? null : new Credential(Key, DateTimeOffset.UtcNow.AddDays(-1)));
        public Task SaveAsync(string provider, string profile, string? value, CancellationToken ct) =>
            throw new InvalidOperationException();
    }
}


