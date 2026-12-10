using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToastmastersLanguageEvaluator.Services;

public sealed class LlmProviderSettings
{
    /// <summary>Internal key, also used in result file names: "Gemini" or "Muse".</summary>
    public string Name { get; set; } = "";

    [JsonIgnore]
    public string DisplayName => AppSettings.ProviderDisplayName(Name);

    [JsonIgnore]
    public bool IsGemini => string.Equals(Name, AppSettings.GeminiName, StringComparison.OrdinalIgnoreCase);

    public string Endpoint { get; set; } = "";
    public string Model { get; set; } = "";

    /// <summary>Comma-separated models tried in order when <see cref="Model"/> stays overloaded (HTTP 5xx) or is gone (404).</summary>
    public string FallbackModels { get; set; } = AppSettings.DefaultGeminiFallbackModels;

    public IEnumerable<string> ModelsToTry() =>
        new[] { Model }.Concat(FallbackModels.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
            .Select(m => m.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>API key encrypted with Windows DPAPI (current user scope).</summary>
    public string EncryptedApiKey { get; set; } = "";

    [JsonIgnore]
    public string ApiKey
    {
        get => SettingsService.Unprotect(EncryptedApiKey);
        set => EncryptedApiKey = SettingsService.Protect(value);
    }
}

public sealed class AppSettings
{
    public string OutputFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Toastmasters Language Evaluation");

    // ---- Speech to text ----
    public string WhisperModel { get; set; } = "LargeV3Turbo";
    public string WhisperQuantization { get; set; } = "Q5_0";
    public bool UseGpu { get; set; } = true;
    public string Language { get; set; } = "en";

    /// <summary>
    /// Initial prompt for Whisper. Containing fillers nudges Whisper to keep "um/uh" and
    /// not to "clean up" the speaker's grammar, which is exactly what a Language Evaluator needs.
    /// </summary>
    public string WhisperPrompt { get; set; } =
        "Um, uh, so, you know, I mean, like... Thank you, Toastmaster of the evening. Fellow Toastmasters and dear guests, good evening.";

    // ---- Audio ----
    public int MicrophoneDevice { get; set; } = -1; // -1 = Windows default
    public int Mp3BitrateKbps { get; set; } = 32;

    // ---- LLM ----
    public List<LlmProviderSettings> Providers { get; set; } = DefaultProviders();

    /// <summary>Name of the provider used for the Language Evaluation.</summary>
    public string SelectedProvider { get; set; } = GeminiName;

    [JsonIgnore]
    public LlmProviderSettings Provider => GetProvider(SelectedProvider);

    [JsonIgnore]
    public LlmProviderSettings Gemini => GetProvider(GeminiName);
    public string SystemPrompt { get; set; } = DefaultSystemPrompt;
    public string UserPromptTemplate { get; set; } = DefaultUserPromptTemplate;

    // ---- TTS ----
    public string TtsVoiceId { get; set; } = "";
    public double TtsSpeakingRate { get; set; } = 1.0;

    public LlmProviderSettings GetProvider(string name)
        => Providers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
           ?? Providers[0];

    /// <summary>
    /// Alias that always points at Google's newest Flash model (same as the AI Studio cURL quickstart).
    /// Works on the free tier; Pro models have a free-tier quota of 0.
    /// </summary>
    public const string DefaultGeminiModel = "gemini-flash-latest";

    /// <summary>A fixed older Flash (often less busy) and the Flash-Lite alias (always exists).</summary>
    public const string DefaultGeminiFallbackModels = "gemini-3.5-flash, gemini-flash-lite-latest";

    /// <summary>Old defaults that Google has retired for new users; migrated on load.</summary>
    internal static readonly string[] RetiredGeminiDefaults = ["gemini-2.5-pro"];

    public const string GeminiName = "Gemini";
    public const string MuseName = "Muse";

    public static string ProviderDisplayName(string name) => name switch
    {
        _ when name.Equals(GeminiName, StringComparison.OrdinalIgnoreCase) => "Google Gemini",
        _ when name.Equals(MuseName, StringComparison.OrdinalIgnoreCase) => "Meta Muse",
        _ => name,
    };

    /// <summary>Meta Model API (OpenAI-compatible chat completions). Muse Spark 1.3 is Meta's recommended model.</summary>
    public const string DefaultMuseModel = "muse-spark-1.3";
    public const string DefaultMuseFallbackModels = "muse-spark-1.2";

    public static List<LlmProviderSettings> DefaultProviders() =>
    [
        new() { Name = GeminiName, Endpoint = "https://generativelanguage.googleapis.com/v1beta", Model = DefaultGeminiModel },
        new() { Name = MuseName, Endpoint = "https://api.meta.ai/v1", Model = DefaultMuseModel, FallbackModels = DefaultMuseFallbackModels },
    ];

    public const string ScriptMarker = "===SCRIPT===";
    public const string SlidesMarker = "===SLIDES===";

    /// <summary>
    /// Asks for the slide content as JSON; the app renders the HTML deck itself so the layout is
    /// always consistent. Appended automatically when a (custom) template has no ===SLIDES=== part.
    /// </summary>
    public const string SlidesInstruction =
"""
===SLIDES===
One JSON object (no markdown code fences, no comments) with the content of the slides the presenter
shows while reading the SCRIPT. Include exactly the corrections mentioned in the SCRIPT, in the same order.
{
  "highlights": [ { "speaker": "Bob", "quote": "the exact words the speaker said", "note": "why it is good, max 15 words" } ],
  "corrections": [ {
      "speaker": "Alice",
      "category": "Grammar | Tense | Article | Preposition | Word choice | Collocation | Chinglish | Redundancy",
      "original": "the exact sentence the speaker said",
      "better": "what a native speaker would say",
      "alternatives": [ "another natural way to say it (optional)" ],
      "why": "short explanation, max 20 words" } ],
  "fillers": [ { "speaker": "Alice", "word": "um", "count": 3 } ],
  "takeaways": [ "three short tips for everyone" ]
}
Keep "original" and "better" as parallel as possible (change only what is needed) so the app can highlight the differences.
""";

    public const string DefaultSystemPrompt =
"""
You are an experienced Toastmasters Language Evaluator and a native English speaker who coaches non-native speakers.
You receive speech-to-text transcripts of every speaker at today's club meeting. Transcripts are machine generated:
ignore obvious recognition errors (odd homophones, missing punctuation) and focus on real language issues.

Look for:
- Grammar errors (tense, articles, prepositions, subject-verb agreement, plurals, word order).
- Word choice / collocations that are understandable but un-idiomatic, and what a native speaker would say instead.
- Chinglish or direct translations from the speaker's mother tongue.
- Excellent words, phrases or idioms worth praising ("Word of the Day" use, vivid expressions).
- Overused words and filler words (um, uh, so, you know, actually, basically) with rough counts.

Tone: warm, encouraging, specific. Always quote the original sentence, then give the better version.
""";

    public const string FeedbackMarkerExample = "===FEEDBACK 1===";

    /// <summary>
    /// One Markdown part per speaker, addressed to that speaker. Appended automatically when a
    /// (custom) template has no ===FEEDBACK part.
    /// </summary>
    public const string FeedbackInstruction =
"""
===FEEDBACK 1===
Write one part per speaker, each starting with a marker line that uses the speaker's number from the
transcript heading "### Speaker N: Name": ===FEEDBACK 1===, ===FEEDBACK 2===, and so on, for EVERY speaker.
Each part is personal feedback written directly to that speaker ("you"), in Markdown, with no length limit:
- a short, encouraging opening (1-2 sentences);
- a table of EVERY grammar error or unnatural expression: | What you said | A native speaker would say | Why |;
- expressions you used well, and why they work;
- your filler words with counts;
- 2-3 concrete suggestions for your next speech.
""";

    public const string DefaultUserPromptTemplate =
"""
Today's date: {{DATE}}

Below are the transcripts of all speakers today:

{{TRANSCRIPTS}}

Produce the following parts, using these exact marker lines:

===SCRIPT===
A Language Evaluation report that I will read aloud at the meeting. It MUST fit in 5 minutes
(about 600-650 words, spoken English, no markdown, no bullet symbols, no tables).
Structure: a short opening; 2-3 highlights of good language use; the most valuable 6-10 corrections
across different speakers ("Speaker X said '...'; a native speaker would say '...'"), pick the ones
the whole audience can learn from; a quick note on filler words; a short encouraging closing.

""" + FeedbackInstruction + "\n" + SlidesInstruction;

    // ---- Earlier default templates (one combined ===ANALYSIS=== part). Saved copies are upgraded on load. ----
    private const string LegacyAnalysisPart =
"""
===ANALYSIS===
A complete, detailed analysis with no length limit, in Markdown. For EACH speaker: every error or
unnatural expression found (original -> suggested -> short explanation), good expressions,
filler-word counts, and 2-3 personal suggestions. End with a summary table of common patterns.
""";

    private static string LegacyTemplate(string parts, bool withSlides) =>
        DefaultUserPromptTemplate[..DefaultUserPromptTemplate.IndexOf(FeedbackInstruction, StringComparison.Ordinal)]
            .Replace("Produce the following parts", $"Produce {parts} parts")
        + LegacyAnalysisPart + (withSlides ? "\n" + SlidesInstruction : "");

    private static string NormalizeWhitespace(string s) =>
        System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();

    /// <summary>True when the template is one of the app's earlier defaults (not customized by the user).</summary>
    public static bool IsLegacyDefaultTemplate(string template)
    {
        string t = NormalizeWhitespace(template);
        return t == NormalizeWhitespace(LegacyTemplate("TWO", withSlides: false))
            || t == NormalizeWhitespace(LegacyTemplate("THREE", withSlides: true));
    }
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string AppDataFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ToastmastersLanguageEvaluator");

    public static string ModelsFolder => Path.Combine(AppDataFolder, "models");

    private static string SettingsPath => Path.Combine(AppDataFolder, "settings.json");

    public AppSettings Current { get; private set; } = new();

    public event EventHandler? Saved;

    public void Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions) ?? new();
            }
        }
        catch
        {
            Current = new();
        }

        // Supported providers: Gemini and Meta Muse. Drop unknown ones, add missing ones with defaults.
        var defaults = AppSettings.DefaultProviders();
        Current.Providers.RemoveAll(p => !defaults.Any(d => string.Equals(d.Name, p.Name, StringComparison.OrdinalIgnoreCase)));
        foreach (var d in defaults)
            if (!Current.Providers.Any(p => string.Equals(p.Name, d.Name, StringComparison.OrdinalIgnoreCase)))
                Current.Providers.Add(d);
        if (!defaults.Any(d => string.Equals(d.Name, Current.SelectedProvider, StringComparison.OrdinalIgnoreCase)))
            Current.SelectedProvider = AppSettings.GeminiName;

        // An untouched earlier default prompt asked for one combined analysis; upgrade it to per-speaker feedback.
        if (AppSettings.IsLegacyDefaultTemplate(Current.UserPromptTemplate))
            Current.UserPromptTemplate = AppSettings.DefaultUserPromptTemplate;

        var gemini = Current.GetProvider("Gemini");
        if (AppSettings.RetiredGeminiDefaults.Contains(gemini.Model, StringComparer.OrdinalIgnoreCase))
            gemini.Model = AppSettings.DefaultGeminiModel;
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(AppDataFolder);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
        Current = settings;
        Saved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Deep copy, so the Settings window can be cancelled.</summary>
    public AppSettings Clone()
        => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(Current, JsonOptions), JsonOptions)!;

    internal static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(bytes);
    }

    internal static string Unprotect(string cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(cipher), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return "";
        }
    }
}
