using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using NarravoStudio.Application;
using NarravoStudio.Domain;

namespace NarravoStudio.AI;

public sealed class GuardedHttp(HttpClient http, IStore store, ISecretStore secrets, StudioSettings settings)
{
    readonly SemaphoreSlim serial = new(1, 1);
    public async Task CheckAsync(CloudUse call, CancellationToken ct)
    {
        _ = await AuthorizeAsync(call, ct);
    }

    async Task<(string Key, Price? Price)> AuthorizeAsync(CloudUse call, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(call.Profile) || call.Profile.Length > 100 || call.Profile.Contains('|') || string.IsNullOrWhiteSpace(call.Model) ||
            call.Model.EndsWith("-latest", StringComparison.OrdinalIgnoreCase) || call.Model.Length > 100 ||
            call.Model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new StudioException(Failure.ModelUnavailable, $"Configure a verified exact model and billing profile for {call.Stage}.");

        var key = await secrets.ReadAsync(call.Provider, call.Profile, ct);
        if (key is null || string.IsNullOrWhiteSpace(key.Value))
            throw new StudioException(Failure.CredentialsMissing, $"Save the {call.Provider} credential for the selected profile in Settings.");
        var now = DateTimeOffset.UtcNow;
        var price = settings.Prices.FirstOrDefault(p => p.Provider == call.Provider && p.Profile == call.Profile &&
            p.Model == call.Model && p.Stage == call.Stage && p.VerifiedUtc <= now && p.VerifiedUtc >= now.AddDays(-30) &&
            p.InputPerMillionUsd >= 0 && p.OutputPerMillionUsd >= 0 && OfficialPrice(p.Source, call.Provider));
        return (key.Value, price);
    }

    public async Task<T> SendAsync<T>(CloudUse call, object payload,
        Func<JsonElement, T> parse, CancellationToken ct)
    {
        await serial.WaitAsync(ct);
        try
        {
            var authorized = await AuthorizeAsync(call, ct);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            if (bytes.Length > 12 * 1024 * 1024 || call.MaxInputUnits <= 0 || call.MaxOutputUnits <= 0)
                throw new StudioException(Failure.InvalidInput, "The cloud payload exceeds the Phase 1 request bounds.");
            for (var attempt = 0; ; attempt++)
            {
                var entry = await ReserveAsync(call, authorized.Price, ct);
                using var request = Request(call, authorized.Key, bytes);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                var confirmed = false;
                try
                {
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if ((int)response.StatusCode == 429)
                    {
                        var delay = response.Headers.RetryAfter?.Delta ??
                            (response.Headers.RetryAfter?.Date is { } target ? target - DateTimeOffset.UtcNow : TimeSpan.Zero);
                        var retry = delay > TimeSpan.Zero && delay.TotalSeconds <= int.MaxValue
                            ? (int)Math.Ceiling(delay.TotalSeconds) : 0;
                        await FinishAsync(entry with { Actual = 0, Outcome = "rate-limited", RetrySeconds = retry });
                        confirmed = true;
                        if (retry is > 0 and <= 8 && attempt == 0)
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(retry * 1000 + Random.Shared.Next(200, 450)), ct);
                            continue;
                        }
                        throw new StudioException(Failure.RateLimited, "Provider rate or quota limit reached. Check the provider dashboard before resuming.", retry);
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        if ((int)response.StatusCode >= 500 || (int)response.StatusCode is 408 or 409)
                            throw new StudioException(Failure.UnknownCharge, "The provider outcome is uncertain. Review usage before replaying.");
                        await FinishAsync(entry with { Outcome = "rejected", Actual = 0 });
                        confirmed = true;
                        throw response.StatusCode switch
                        {
                            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                                new StudioException(Failure.CredentialsMissing, "The provider rejected this credential or profile."),
                            HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.PaymentRequired =>
                                new StudioException(Failure.ModelUnavailable, "The provider rejected the configured model, tier, or request format."),
                            _ => new StudioException(Failure.InvalidProviderResponse, "The provider rejected the request.")
                        };
                    }

                    using var body = await ReadBoundedAsync(response.Content, timeout.Token);
                    var meter = ReadMeter(body.RootElement, call);
                    var actual = authorized.Price is null ? 0m : meter is null ? (decimal?)null :
                        Cost(authorized.Price, meter.Input, checked(meter.Output + meter.Reasoning));
                    var meteringValid = meter is null || (meter.Input <= call.MaxInputUnits && meter.Output + (long)meter.Reasoning <= call.MaxOutputUnits);
                    await FinishAsync(entry with { Outcome = !meteringValid ? "bound-exceeded" : actual is null ? "unknown" : "responded",
                        Actual = actual, Meter = meter });
                    confirmed = true;
                    if (!meteringValid)
                        throw new StudioException(Failure.BudgetExceeded, "Provider usage exceeded the configured reservation assumptions. Audit the model settings.");
                    try { return parse(body.RootElement); }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or
                                               FormatException or ArgumentException or IndexOutOfRangeException)
                    {
                        throw new StudioException(Failure.InvalidProviderResponse, "The provider response did not match the required content format.");
                    }
                }
                catch (Exception ex) when (!confirmed && ex is HttpRequestException or OperationCanceledException or
                    IOException or JsonException or StudioException)
                {
                    await FinishAsync(entry with { Outcome = "unknown" });
                    if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                    if (attempt < 2)
                    {
                        var backoffMs = 800 * (1 << attempt) + Random.Shared.Next(100, 400);
                        await Task.Delay(backoffMs, ct);
                        continue;
                    }
                    throw new StudioException(Failure.UnknownCharge, "The request may have reached the provider; resuming will send it again and could duplicate a charge.");
                }
            }
        }
        finally { serial.Release(); }
    }

    async Task<UsageEntry> ReserveAsync(CloudUse call, Price? price, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var reserved = price is null ? 0 : Cost(price, call.MaxInputUnits, call.MaxOutputUnits);
        var entry = new UsageEntry(Guid.NewGuid(), call, now, reserved, null, "reserved", null, price);
        await store.SaveAsync(entry, ct);
        return entry;
    }

    Task FinishAsync(UsageEntry entry) => store.SaveAsync(entry, CancellationToken.None);
    static decimal Cost(Price price, int input, int output) =>
        (input * price.InputPerMillionUsd + output * price.OutputPerMillionUsd) / 1_000_000m;

    static bool OfficialPrice(string? source, string provider) => Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && (provider == "OpenAI" ? uri.Host is "developers.openai.com" or "platform.openai.com" or "openai.com" :
            uri.Host is "ai.google.dev" or "aistudio.google.com");

    static HttpRequestMessage Request(CloudUse use, string key, byte[] body)
    {
        var uri = use.Provider == "OpenAI" ? "https://api.openai.com/v1/responses" :
            use.Operation == "interactions" ? "https://generativelanguage.googleapis.com/v1beta/interactions" :
            $"https://generativelanguage.googleapis.com/v1beta/models/{use.Model}:generateContent";
        var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (use.Provider == "OpenAI") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        else request.Headers.Add("x-goog-api-key", key);
        return request;
    }

    static async Task<JsonDocument> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        const int limit = 20 * 1024 * 1024;
        if (content.Headers.ContentLength > limit) throw new IOException("Oversized cloud response.");
        await using var input = await content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var chunk = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(chunk, ct)) > 0)
        {
            if (output.Length + count > limit) throw new IOException("Oversized cloud response.");
            output.Write(chunk, 0, count);
        }
        return JsonDocument.Parse(output.GetBuffer().AsMemory(0, (int)output.Length));
    }

    static Meter? ReadMeter(JsonElement root, CloudUse call)
    {
        static int? Number(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var count) && count >= 0 ? count : null;
        static JsonElement Member(JsonElement item, string name) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;
        var open = call.Provider == "OpenAI";
        var interaction = Member(root, "interaction");
        var response = interaction.ValueKind == JsonValueKind.Object ? interaction : root;
        var usage = Member(response, open || call.Operation == "interactions" ? "usage" : "usageMetadata");
        var input = Number(usage, open ? "input_tokens" : call.Operation == "interactions" ? "total_input_tokens" : "promptTokenCount");
        var output = Number(usage, open ? "output_tokens" : call.Operation == "interactions" ? "total_output_tokens" : "candidatesTokenCount");
        if (input is null || output is null) return null;
        var cache = open ? Number(Member(usage, "input_tokens_details"), "cached_tokens") :
            Number(usage, call.Operation == "interactions" ? "total_cached_tokens" : "cachedContentTokenCount");
        var id = Member(response, open || call.Operation == "interactions" ? "id" : "responseId");
        var requestId = id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        if (requestId is not null && (requestId.Length > 128 || requestId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))))
            requestId = null;
        return new Meter(input.Value, output.Value, cache ?? 0, call.AudioOutput ? output.Value : 0, requestId,
            open ? 0 : Number(usage, call.Operation == "interactions" ? "total_thought_tokens" : "thoughtsTokenCount") ?? 0);
    }
}



