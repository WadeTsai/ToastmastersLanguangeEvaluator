using System.Net;
using System.Text;
using System.Text.Json;

namespace ToastmastersLanguageEvaluator.Services;

public sealed class SlideDeck
{
    public List<Highlight> Highlights { get; set; } = [];
    public List<Correction> Corrections { get; set; } = [];
    public List<Filler> Fillers { get; set; } = [];
    public List<string> Takeaways { get; set; } = [];

    public sealed class Highlight
    {
        public string Speaker { get; set; } = "";
        public string Quote { get; set; } = "";
        public string Note { get; set; } = "";
    }

    public sealed class Correction
    {
        public string Speaker { get; set; } = "";
        public string Category { get; set; } = "";
        public string Original { get; set; } = "";
        public string Better { get; set; } = "";
        public List<string> Alternatives { get; set; } = [];
        public string Why { get; set; } = "";
    }

    public sealed class Filler
    {
        public string Speaker { get; set; } = "";
        public string Word { get; set; } = "";
        public int Count { get; set; }
    }
}

/// <summary>Turns the LLM's ===SLIDES=== JSON into a self-contained HTML slide deck.</summary>
public static class SlidesBuilder
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>Parses the slides section; tolerates ```json fences and text around the object.</summary>
    public static SlideDeck? TryParse(string slidesSection, out string? error)
    {
        error = null;
        int a = slidesSection.IndexOf('{');
        int b = slidesSection.LastIndexOf('}');
        if (a < 0 || b <= a)
        {
            error = "The LLM response had no slides JSON.";
            return null;
        }
        try
        {
            var deck = JsonSerializer.Deserialize<SlideDeck>(slidesSection[a..(b + 1)], Json);
            deck?.Corrections.RemoveAll(c => string.IsNullOrWhiteSpace(c.Original) && string.IsNullOrWhiteSpace(c.Better));
            if (deck == null || (deck.Corrections.Count == 0 && deck.Highlights.Count == 0))
            {
                error = "The slides JSON was empty.";
                return null;
            }
            return deck;
        }
        catch (JsonException ex)
        {
            error = "The slides JSON could not be read: " + ex.Message;
            return null;
        }
    }

    public static string Render(SlideDeck deck, DateTime date, string provider)
    {
        var slides = new List<string>();

        slides.Add($"""
            <section class="slide title">
              <div class="kicker">Toastmasters · {E(date.ToString("MMMM d, yyyy"))}</div>
              <h1>Language Evaluation</h1>
              <p class="sub">{deck.Corrections.Count} refinements · {deck.Highlights.Count} highlights</p>
            </section>
            """);

        // Highlights, up to 3 per slide
        for (int i = 0; i < deck.Highlights.Count; i += 3)
        {
            var sb = new StringBuilder();
            foreach (var h in deck.Highlights.Skip(i).Take(3))
            {
                sb.Append($"""
                    <div class="card good">
                      <div class="who">{E(h.Speaker)}</div>
                      <div class="quote">“{E(h.Quote)}”</div>
                      <div class="note">{E(h.Note)}</div>
                    </div>
                    """);
            }
            slides.Add($"""
                <section class="slide">
                  <h2><span class="tag good">★</span> Great expressions</h2>
                  <div class="cards">{sb}</div>
                </section>
                """);
        }

        // One slide per correction
        for (int i = 0; i < deck.Corrections.Count; i++)
        {
            var c = deck.Corrections[i];
            var (orig, better) = WordDiff(c.Original, c.Better);
            string alts = c.Alternatives.Count(x => !string.IsNullOrWhiteSpace(x)) == 0 ? ""
                : $"""<div class="alts"><span class="label">Also natural</span>{string.Join("", c.Alternatives.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => $"<span class=\"alt\">{E(x)}</span>"))}</div>""";
            slides.Add($"""
                <section class="slide correction">
                  <div class="meta">
                    <span class="count">{i + 1} / {deck.Corrections.Count}</span>
                    {(string.IsNullOrWhiteSpace(c.Category) ? "" : $"<span class=\"tag\">{E(c.Category)}</span>")}
                    <span class="who">{E(c.Speaker)}</span>
                  </div>
                  <div class="pair">
                    <div class="row said"><span class="label">We heard</span><p>{orig}</p></div>
                    <div class="arrow">↓</div>
                    <div class="row native"><span class="label">A native speaker would say</span><p>{better}</p></div>
                  </div>
                  {alts}
                  {(string.IsNullOrWhiteSpace(c.Why) ? "" : $"<div class=\"why\">💡 {E(c.Why)}</div>")}
                </section>
                """);
        }

        // Filler words
        var fillers = deck.Fillers.Where(f => f.Count > 0).OrderByDescending(f => f.Count).ToList();
        if (fillers.Count > 0)
        {
            int max = fillers.Max(f => f.Count);
            var rows = string.Concat(fillers.Take(10).Select(f => $"""
                <div class="bar-row">
                  <span class="bar-label">{E(f.Speaker)} · <b>{E(f.Word)}</b></span>
                  <span class="bar"><span style="width:{Math.Max(4, f.Count * 100 / max)}%"></span></span>
                  <span class="bar-num">{f.Count}</span>
                </div>
                """));
            slides.Add($"""
                <section class="slide">
                  <h2><span class="tag">⏸</span> Filler words</h2>
                  <div class="bars">{rows}</div>
                  <p class="hint">Tip: replace a filler with a short, confident pause.</p>
                </section>
                """);
        }

        if (deck.Takeaways.Count > 0)
        {
            slides.Add($"""
                <section class="slide">
                  <h2><span class="tag good">✓</span> Takeaways for everyone</h2>
                  <ol class="takeaways">{string.Concat(deck.Takeaways.Select(t => $"<li>{E(t)}</li>"))}</ol>
                </section>
                """);
        }

        slides.Add("""
            <section class="slide title end">
              <h1>Thank you!</h1>
              <p class="sub">Keep speaking, keep growing.</p>
            </section>
            """);

        return Template
            .Replace("{{TITLE}}", E($"Language Evaluation {date:yyyy-MM-dd}"))
            .Replace("{{FOOTER}}", E($"Generated with {provider}"))
            .Replace("{{SLIDES}}", string.Join("\n", slides));
    }

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    /// <summary>
    /// Word-level LCS diff: words removed from the original get &lt;del&gt;, words added in the
    /// better version get &lt;ins&gt;. Comparison ignores case and surrounding punctuation.
    /// </summary>
    internal static (string Original, string Better) WordDiff(string original, string better)
    {
        var a = original.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var b = better.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        static string Key(string w) => w.Trim('.', ',', '!', '?', ';', ':', '"', '“', '”', '\'', '(', ')').ToLowerInvariant();

        var lcs = new int[a.Length + 1, b.Length + 1];
        for (int i = a.Length - 1; i >= 0; i--)
            for (int j = b.Length - 1; j >= 0; j--)
                lcs[i, j] = Key(a[i]) == Key(b[j]) ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var keepA = new bool[a.Length];
        var keepB = new bool[b.Length];
        for (int i = 0, j = 0; i < a.Length && j < b.Length;)
        {
            if (Key(a[i]) == Key(b[j])) { keepA[i++] = true; keepB[j++] = true; }
            else if (lcs[i + 1, j] >= lcs[i, j + 1]) i++;
            else j++;
        }

        // If almost nothing is shared, a diff is noise – show plain sentences.
        int shared = keepA.Count(k => k);
        if (shared == 0 || shared < Math.Min(a.Length, b.Length) / 3)
            return (E(original), E(better));

        return (Mark(a, keepA, "del"), Mark(b, keepB, "ins"));

        static string Mark(string[] words, bool[] keep, string tag)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < words.Length;)
            {
                if (sb.Length > 0) sb.Append(' ');
                if (keep[i]) { sb.Append(E(words[i])); i++; continue; }
                int j = i;
                while (j < words.Length && !keep[j]) j++;
                sb.Append($"<{tag}>{E(string.Join(' ', words[i..j]))}</{tag}>");
                i = j;
            }
            return sb.ToString();
        }
    }

    private const string Template = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{{TITLE}}</title>
<style>
  :root {
    --blue: #004165; --maroon: #772432; --gray: #a9b2b1;
    --bg: #f6f7f8; --ink: #1d2327; --muted: #5d6970;
    --bad: #b3261e; --bad-bg: #fde8e7; --ok: #1b6e3a; --ok-bg: #e3f4e8;
  }
  * { box-sizing: border-box; }
  html, body { margin: 0; height: 100%; background: #10171c; overflow: hidden;
    font-family: "Segoe UI", system-ui, -apple-system, Roboto, sans-serif; color: var(--ink); }
  #stage { position: absolute; width: 1600px; height: 900px; left: 50%; top: 50%;
    transform-origin: center center; }
  .slide { position: absolute; inset: 0; display: none; flex-direction: column; padding: 80px 110px;
    background: var(--bg); border-top: 14px solid var(--blue); }
  .slide.active { display: flex; animation: in .25s ease-out; }
  @keyframes in { from { opacity: 0; transform: translateX(24px); } to { opacity: 1; transform: none; } }

  .title { justify-content: center; background: linear-gradient(135deg, var(--blue), #00293f); color: #fff; border: 0; }
  .title h1 { font-size: 120px; margin: 0 0 24px; letter-spacing: -2px; }
  .title .kicker { font-size: 32px; opacity: .8; text-transform: uppercase; letter-spacing: 4px; margin-bottom: 18px; }
  .title .sub { font-size: 40px; opacity: .85; margin: 0; }
  .end { background: linear-gradient(135deg, var(--maroon), #4a1520); }

  h2 { font-size: 64px; margin: 0 0 48px; color: var(--blue); display: flex; align-items: center; gap: 24px; }
  .tag { display: inline-block; font-size: 26px; font-weight: 600; padding: 8px 20px; border-radius: 999px;
    background: var(--blue); color: #fff; }
  .tag.good { background: var(--ok); }

  .cards { display: grid; grid-template-columns: repeat(auto-fit, minmax(380px, 1fr)); gap: 32px; }
  .card { background: #fff; border-radius: 20px; padding: 36px; box-shadow: 0 4px 18px rgba(0,0,0,.08);
    border-left: 10px solid var(--ok); }
  .card .who { font-size: 26px; color: var(--muted); font-weight: 600; margin-bottom: 14px; }
  .card .quote { font-size: 40px; font-weight: 600; line-height: 1.3; margin-bottom: 18px; }
  .card .note { font-size: 26px; color: var(--muted); line-height: 1.4; }

  .correction .meta { display: flex; align-items: center; gap: 20px; font-size: 30px; margin-bottom: 40px; }
  .correction .count { color: var(--muted); font-variant-numeric: tabular-nums; }
  .correction .who { margin-left: auto; font-weight: 600; color: var(--maroon); }
  .pair { display: flex; flex-direction: column; gap: 10px; }
  .row { border-radius: 20px; padding: 30px 40px; }
  .row .label { display: block; font-size: 24px; text-transform: uppercase; letter-spacing: 2px; font-weight: 700; margin-bottom: 10px; }
  .row p { margin: 0; font-size: 50px; line-height: 1.35; }
  .said { background: var(--bad-bg); } .said .label { color: var(--bad); }
  .native { background: var(--ok-bg); } .native .label { color: var(--ok); }
  .arrow { text-align: center; font-size: 40px; color: var(--gray); line-height: 1; }
  del { color: var(--bad); text-decoration: line-through 4px; background: rgba(179,38,30,.12); border-radius: 6px; padding: 0 6px; }
  ins { color: var(--ok); text-decoration: none; font-weight: 700; background: rgba(27,110,58,.15); border-radius: 6px; padding: 0 6px;
    border-bottom: 4px solid var(--ok); }
  .alts { margin-top: 28px; font-size: 30px; display: flex; flex-wrap: wrap; gap: 14px; align-items: center; }
  .alts .label { color: var(--muted); font-weight: 600; margin-right: 6px; }
  .alt { background: #fff; border: 2px solid #d5dbde; border-radius: 999px; padding: 6px 22px; }
  .why { margin-top: auto; font-size: 34px; line-height: 1.4; color: var(--ink); background: #fff; border-radius: 16px; padding: 24px 32px; }

  .bars { display: flex; flex-direction: column; gap: 22px; }
  .bar-row { display: grid; grid-template-columns: 420px 1fr 80px; align-items: center; gap: 24px; font-size: 34px; }
  .bar { height: 40px; background: #e2e6e8; border-radius: 10px; overflow: hidden; }
  .bar span { display: block; height: 100%; background: var(--maroon); border-radius: 10px; }
  .bar-num { font-weight: 700; text-align: right; }
  .hint { margin-top: auto; font-size: 30px; color: var(--muted); }
  .takeaways { font-size: 46px; line-height: 1.4; padding-left: 60px; margin: 0; }
  .takeaways li { margin-bottom: 28px; }

  #progress { position: fixed; left: 0; bottom: 0; height: 6px; background: var(--maroon); transition: width .25s; }
  #footer { position: fixed; right: 16px; bottom: 12px; color: #8a979e; font-size: 13px; }
  #help { position: fixed; left: 16px; bottom: 12px; color: #8a979e; font-size: 13px; }

  @media print {
    html, body { overflow: visible; background: #fff; height: auto; }
    #stage { position: static; transform: none !important; width: auto; height: auto; }
    .slide { display: flex !important; position: relative; width: 1600px; height: 900px; page-break-after: always; animation: none; }
    #progress, #footer, #help { display: none; }
    @page { size: 1600px 900px; margin: 0; }
  }
</style>
</head>
<body>
<div id="stage">
{{SLIDES}}
</div>
<div id="progress"></div>
<div id="help">← → / Space / clicker to navigate · F fullscreen</div>
<div id="footer">{{FOOTER}}</div>
<script>
  const slides = [...document.querySelectorAll('.slide')];
  const stage = document.getElementById('stage');
  let current = 0;

  function fit() {
    const s = Math.min(window.innerWidth / 1600, window.innerHeight / 900);
    stage.style.transform = `translate(-50%, -50%) scale(${s})`;
  }
  function show(i) {
    current = Math.max(0, Math.min(slides.length - 1, i));
    slides.forEach((el, k) => el.classList.toggle('active', k === current));
    document.getElementById('progress').style.width = ((current + 1) / slides.length * 100) + '%';
    history.replaceState(null, '', '#' + (current + 1));
  }
  document.addEventListener('keydown', e => {
    if (['ArrowRight', 'ArrowDown', 'PageDown', ' ', 'Enter'].includes(e.key)) { show(current + 1); e.preventDefault(); }
    else if (['ArrowLeft', 'ArrowUp', 'PageUp', 'Backspace'].includes(e.key)) { show(current - 1); e.preventDefault(); }
    else if (e.key === 'Home') show(0);
    else if (e.key === 'End') show(slides.length - 1);
    else if (e.key === 'f' || e.key === 'F') {
      if (document.fullscreenElement) document.exitFullscreen(); else document.documentElement.requestFullscreen();
    }
  });
  document.addEventListener('click', e => { if (e.button === 0) show(current + (e.clientX < window.innerWidth / 4 ? -1 : 1)); });
  window.addEventListener('resize', fit);
  fit();
  show((parseInt(location.hash.slice(1), 10) || 1) - 1);
</script>
</body>
</html>
""";
}
