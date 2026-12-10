using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ToastmastersLanguageEvaluator.Services;

/// <param name="Feedback">Per-speaker Markdown keyed by the speaker number used in the prompt ("### Speaker N").</param>
public sealed record EvaluationResult(string Provider, string Model, string Script,
    IReadOnlyDictionary<int, string> Feedback, string SlidesJson, string Raw);

/// <summary>Google Gemini (generateContent) and Meta Muse (Meta Model API, OpenAI-compatible chat completions).</summary>
public sealed class LlmService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    public static string BuildUserPrompt(AppSettings settings, string transcripts)
    {
        string template = settings.UserPromptTemplate;
        if (!template.Contains("{{TRANSCRIPTS}}")) template += "\n\n{{TRANSCRIPTS}}";

        // Custom templates written for older versions may lack the per-speaker and/or slides parts.
        bool needFeedback = !Regex.IsMatch(template, @"===\s*FEEDBACK", RegexOptions.IgnoreCase);
        bool needSlides = !template.Contains(AppSettings.SlidesMarker, StringComparison.OrdinalIgnoreCase);
        if (needFeedback || needSlides)
            template = Regex.Replace(template, @"\b(TWO|THREE) parts\b", "the following parts", RegexOptions.IgnoreCase);
        if (needFeedback)
            template += "\n\nAlso write individual feedback for every speaker:\n\n" + AppSettings.FeedbackInstruction;
        if (needSlides)
            template += "\n\nThe final part is the content of the presentation slides:\n\n" + AppSettings.SlidesInstruction;

        return template
            .Replace("{{DATE}}", DateTime.Now.ToString("yyyy-MM-dd"))
            .Replace("{{TRANSCRIPTS}}", transcripts);
    }

    public async Task<EvaluationResult> EvaluateAsync(LlmProviderSettings p, string systemPrompt, string userPrompt,
        CancellationToken ct, IProgress<string>? progress = null)
    {
        var (raw, model) = await GenerateAsync(p, systemPrompt, userPrompt, jsonOutput: false, progress, ct);
        var parts = Split(raw);
        return new EvaluationResult(p.Name, model, parts.Script, parts.Feedback, parts.Slides, raw);
    }

    /// <summary>
    /// Separate, smaller request for the slide JSON – used when the main answer had no usable
    /// ===SLIDES=== part, or for results created before slides existed.
    /// </summary>
    public async Task<string> GenerateSlidesJsonAsync(LlmProviderSettings p, string systemPrompt, string script, string transcripts,
        CancellationToken ct, IProgress<string>? progress = null)
    {
        string user = $"""
            Below are today's speaker transcripts and the Language Evaluation script that will be read aloud.
            Create the content of the slides shown while the script is read.

            Transcripts:
            {transcripts}

            Script:
            {script}

            Answer with the JSON object only, following this description:
            {AppSettings.SlidesInstruction.Replace(AppSettings.SlidesMarker, "").Trim()}
            """;
        return (await GenerateAsync(p, systemPrompt, user, jsonOutput: true, progress, ct)).Text;
    }

    /// <summary>
    /// Tries the configured model, then each fallback model, when Gemini is overloaded (5xx after
    /// retries) or a model no longer exists (404). Returns the text and the model that answered.
    /// </summary>
    private static async Task<(string Text, string Model)> GenerateAsync(LlmProviderSettings p, string system, string user,
        bool jsonOutput, IProgress<string>? progress, CancellationToken ct)
    {
        var models = p.ModelsToTry().ToList();
        for (int i = 0; ; i++)
        {
            try
            {
                return (await GenerateWithModelAsync(p, models[i], system, user, jsonOutput, progress, ct), models[i]);
            }
            // 404 = model retired, 429 = this model's free daily/minute quota used up (quotas are per model),
            // 5xx = still overloaded after retries. In all three cases another model may work.
            catch (HttpRequestException ex) when (i + 1 < models.Count && ex.StatusCode is
                                                  System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.TooManyRequests ||
                                                  (int?)ex.StatusCode >= 500 && i + 1 < models.Count)
            {
                string why = ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests ? "quota used up" : $"HTTP {(int?)ex.StatusCode}";
                progress?.Report($"{models[i]} is unavailable ({why}), switching to {models[i + 1]}…");
            }
        }
    }

    private static Task<string> GenerateWithModelAsync(LlmProviderSettings p, string model, string system, string user,
        bool jsonOutput, IProgress<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(p.ApiKey))
            throw new InvalidOperationException($"No {p.DisplayName} API key. Open Settings and enter it first.");
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException($"No {p.DisplayName} model configured. Open Settings and set one.");
        return p.IsGemini
            ? GeminiGenerateAsync(p, model, system, user, jsonOutput, progress, ct)
            : ChatCompletionsGenerateAsync(p, model, system, user, progress, ct);
    }

    /// <summary>
    /// OpenAI-compatible POST {endpoint}/chat/completions with a Bearer key (Meta Model API: https://api.meta.ai/v1).
    /// No response_format is sent: the prompt already asks for plain JSON and the slide parser extracts the {…} object.
    /// </summary>
    private static async Task<string> ChatCompletionsGenerateAsync(LlmProviderSettings p, string model, string system, string user,
        IProgress<string>? progress, CancellationToken ct)
    {
        string key = p.ApiKey;
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user }),
        };
        string url = ChatCompletionsUrl(p.Endpoint);
        string payload = body.ToJsonString();
        var json = await SendAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            return req;
        }, p, model, progress, ct);

        var choice = json["choices"]?[0];
        var content = choice?["message"]?["content"];
        string text = content switch
        {
            JsonValue v => v.GetValue<string>(),
            JsonArray a => string.Concat(a.Select(x => x?["text"]?.GetValue<string>() ?? "")),
            _ => "",
        };
        if (text.Length == 0)
        {
            string reason = choice?["finish_reason"]?.ToString() ?? "unknown";
            throw new InvalidOperationException($"{p.DisplayName} returned no content (reason: {reason}).\n" + json.ToJsonString());
        }
        if (choice?["finish_reason"]?.ToString() == "length")
            progress?.Report($"⚠ {p.DisplayName} stopped at its output limit – the answer may be incomplete.");
        return text;
    }

    internal static string ChatCompletionsUrl(string endpoint)
    {
        string baseUrl = endpoint.Trim().TrimEnd('/');
        return baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? baseUrl : baseUrl + "/chat/completions";
    }

    private static async Task<string> GeminiGenerateAsync(LlmProviderSettings p, string model, string system, string user,
        bool jsonOutput, IProgress<string>? progress, CancellationToken ct)
    {
        string key = p.ApiKey;

        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) },
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = user }),
            }),
        };
        if (jsonOutput)
            body["generationConfig"] = new JsonObject { ["responseMimeType"] = "application/json" };

        string url = GeminiUrl(p.Endpoint, model);
        string payload = body.ToJsonString();
        var json = await SendAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("x-goog-api-key", key);
            return req;
        }, p, model, progress, ct);

        var parts = json["candidates"]?[0]?["content"]?["parts"]?.AsArray();
        if (parts == null)
        {
            string reason = json["candidates"]?[0]?["finishReason"]?.ToString()
                            ?? json["promptFeedback"]?["blockReason"]?.ToString() ?? "unknown";
            throw new InvalidOperationException($"Gemini returned no content (reason: {reason}).\n" + json.ToJsonString());
        }
        return string.Concat(parts.Where(x => x?["thought"]?.GetValue<bool>() != true)
                                  .Select(x => x?["text"]?.GetValue<string>() ?? ""));
    }

    /// <summary>
    /// Builds {base}/models/{model}:generateContent. The endpoint may also be the full URL copied from
    /// the AI Studio cURL quickstart (…/v1beta/models/gemini-flash-latest:generateContent); then the
    /// base is taken from it and the Model field still decides which model is called.
    /// </summary>
    internal static string GeminiUrl(string endpoint, string model)
    {
        string baseUrl = endpoint.Trim().TrimEnd('/');
        int m = baseUrl.IndexOf("/models/", StringComparison.OrdinalIgnoreCase);
        if (m >= 0) baseUrl = baseUrl[..m];
        if (model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) model = model["models/".Length..];
        return $"{baseUrl}/models/{Uri.EscapeDataString(model)}:generateContent";
    }

    // Waits before retry 1, 2 when a model is overloaded (HTTP 5xx, e.g. 503 "high demand").
    // After that the next fallback model is tried instead of waiting longer on a busy one.
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    private static async Task<JsonNode> SendAsync(Func<HttpRequestMessage> makeRequest, LlmProviderSettings p, string model,
        IProgress<string>? progress, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var req = makeRequest();
            using var resp = await Http.SendAsync(req, ct);
            string text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
                return JsonNode.Parse(text) ?? throw new InvalidOperationException("Empty response.");

            int status = (int)resp.StatusCode;
            if (status >= 500 && attempt < RetryDelays.Length)
            {
                var delay = RetryDelays[attempt];
                progress?.Report($"{p.DisplayName} is busy ({model}, HTTP {status}), retrying in {delay.TotalSeconds:0} s… ({attempt + 1}/{RetryDelays.Length})");
                await Task.Delay(delay, ct);
                continue;
            }
            throw new HttpRequestException(DescribeError(p, status, resp.ReasonPhrase, text), null, resp.StatusCode);
        }
    }

    /// <summary>First line: a readable hint + Gemini's own message. Then the raw body for details.</summary>
    private static string DescribeError(LlmProviderSettings p, int status, string? reason, string body)
    {
        string message = body;
        try
        {
            var err = JsonNode.Parse(body)?["error"];
            message = err?["message"]?.GetValue<string>() ?? err?.ToString() ?? body;
        }
        catch { /* not JSON */ }

        string hint = status switch
        {
            400 => "Bad request – check the model name and endpoint.",
            401 or 403 => "The API key is invalid or has no permission.",
            404 => "Model or endpoint not found – change the model in Settings.",
            402 => "Payment required – the Meta Model API account needs billing/credit.",
            429 when p.IsGemini => "Quota or rate limit exceeded – wait a while, or use a Flash model (Pro models have no free quota).",
            429 => "Rate limit or credit exceeded – wait a while or check the account's billing.",
            >= 500 => $"{p.DisplayName} had a server error or is overloaded – try again in a minute.",
            _ => "",
        };
        return $"HTTP {status} {reason}. {hint}\n\n{message}";
    }

    // Tolerates decorations models like to add: "## ===SCRIPT===", "**===FEEDBACK 2===**", "=== FEEDBACK: Speaker 2 ===".
    private static readonly Regex MarkerLine = new(
        @"^[ \t#*>`]*={3,}[ \t]*(?<name>SCRIPT|ANALYSIS|SLIDES|FEEDBACK)(?:[ \t]*[:#-]?[ \t]*(?:SPEAKER[ \t]*)?(?<n>\d+))?[^=\r\n]*={3,}[ \t*`]*$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase);

    public sealed record Parts(string Script, IReadOnlyDictionary<int, string> Feedback, string Slides);

    /// <summary>
    /// Splits the answer on the ===SCRIPT=== / ===FEEDBACK N=== / ===SLIDES=== marker lines.
    /// An ===ANALYSIS=== part (custom prompts from older versions) is recognized but not used.
    /// </summary>
    public static Parts Split(string raw)
    {
        var matches = MarkerLine.Matches(raw);
        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var feedback = new SortedDictionary<int, string>();
        for (int i = 0; i < matches.Count; i++)
        {
            int start = matches[i].Index + matches[i].Length;
            int end = i + 1 < matches.Count ? matches[i + 1].Index : raw.Length;
            string body = raw[start..end].Trim();
            string name = matches[i].Groups["name"].Value.ToUpperInvariant();
            if (name == "FEEDBACK")
            {
                if (int.TryParse(matches[i].Groups["n"].Value, out int n) && body.Length > 0) feedback[n] = body;
            }
            else
            {
                parts[name] = body;
            }
        }

        string script = parts.GetValueOrDefault("SCRIPT", "");
        // No markers at all: show everything as the script rather than nothing.
        if (matches.Count == 0) script = raw.Trim();
        return new Parts(script, feedback, parts.GetValueOrDefault("SLIDES", ""));
    }
}
