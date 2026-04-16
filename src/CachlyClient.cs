using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using StackExchange.Redis;

namespace Cachly;

// ── Exceptions ────────────────────────────────────────────────────────────────

/// <summary>Base exception for all cachly SDK errors.</summary>
public class CachlyException : Exception
{
    public CachlyException(string message, Exception? inner = null) : base(message, inner) { }
}

// ── New Result Types (SDK Feature Gap) ────────────────────────────────────────

/// <summary>Cache statistics returned by <see cref="SemanticCache.StatsAsync"/>.</summary>
public sealed record CacheStats(
    long Hits, long Misses, double HitRate, long Total,
    IReadOnlyList<JsonElement>? Namespaces = null);

/// <summary>One entry for bulk indexing via <see cref="SemanticCache.BatchIndexAsync"/>.</summary>
public sealed record BatchIndexEntry(
    string Id, string Prompt, double[] Embedding, string Namespace, string? ExpiresAt = null);

/// <summary>Result of <see cref="SemanticCache.BatchIndexAsync"/>.</summary>
public sealed record BatchIndexResult(int Indexed, int Skipped);

/// <summary>A single guardrail violation.</summary>
public sealed record GuardrailViolation(string Type, string Pattern, string Action);

/// <summary>Result of <see cref="SemanticCache.CheckGuardrailAsync"/>.</summary>
public sealed record GuardrailCheckResult(bool Safe, IReadOnlyList<GuardrailViolation> Violations);

/// <summary>Tags associated with a cache key.</summary>
public sealed record TagsResult(string Key, IReadOnlyList<string> Tags, bool Ok = true);

/// <summary>Result of <see cref="CachlyClient.InvalidateTagAsync"/>.</summary>
public sealed record InvalidateTagResult(
    string Tag, int KeysDeleted, IReadOnlyList<string> Keys, long DurationMs);

/// <summary>One entry in the SWR (Stale-While-Revalidate) registry.</summary>
public sealed record SwrEntry(
    string Key, string? FetcherHint, string? StaleFor, string? RefreshAt);

/// <summary>Result of <see cref="CachlyClient.SwrCheckAsync"/>.</summary>
public sealed record SwrCheckResult(
    IReadOnlyList<SwrEntry> StaleKeys, int Count, string CheckedAt);

/// <summary>Result of <see cref="CachlyClient.BulkWarmupAsync"/>.</summary>
public sealed record BulkWarmupResult(int Warmed, int Skipped, long DurationMs);

/// <summary>Result of <see cref="SemanticCache.SnapshotWarmupAsync"/>.</summary>
public sealed record SnapshotWarmupResult(int Warmed, long DurationMs);

/// <summary>LLM proxy statistics.</summary>
public sealed record LlmProxyStatsResult(
    long TotalRequests, long CacheHits, long CacheMisses,
    double EstimatedSavedUsd, long AvgLatencyMsCached, long AvgLatencyMsUncached);

/// <summary>A message received via <see cref="PubSubClient.SubscribeAsync"/>.</summary>
public sealed record PubSubMessage(string Channel, string Message, string At);

/// <summary>A workflow checkpoint.</summary>
public sealed record WorkflowCheckpoint(
    string Id, string RunId, int StepIndex, string StepName, string AgentName,
    string Status, string? State = null, string? Output = null,
    long? DurationMs = null, string? CreatedAt = null);

/// <summary>Summary of a workflow run.</summary>
public sealed record WorkflowRun(
    string RunId, int Steps, string LatestStatus,
    IReadOnlyList<WorkflowCheckpoint>? Checkpoints = null);

/// <summary>One entry for <see cref="CachlyClient.BulkWarmupAsync"/>.</summary>
public sealed record BulkWarmupEntry(string Key, string Value, int? Ttl = null);

// ── SemanticConfidence ────────────────────────────────────────────────────────

/// <summary>
/// Three-level quality band for a semantic cache hit.
/// </summary>
public enum SemanticConfidence
{
    /// <summary>similarity ≥ HighConfidenceThreshold (default 0.97). Serve directly.</summary>
    High,
    /// <summary>similarity ≥ Threshold. Consider A/B logging.</summary>
    Medium,
    /// <summary>Cache miss.</summary>
    Uncertain,
}

// ── SemanticResult ────────────────────────────────────────────────────────────

/// <summary>Returned by <see cref="SemanticCache.GetOrSetAsync{T}"/>.</summary>
/// <typeparam name="T">The cached value type.</typeparam>
public sealed record SemanticResult<T>(T Value, bool Hit, double? Similarity, SemanticConfidence? Confidence = null);

// ── SemanticOptions ───────────────────────────────────────────────────────────

/// <summary>Options for a semantic cache operation.</summary>
public sealed record SemanticOptions
{
    /// <summary>Cosine similarity threshold (0–1). Default: 0.85.</summary>
    public double SimilarityThreshold { get; init; } = 0.85;

    /// <summary>TTL for new cache entries. <c>null</c> = no expiry.</summary>
    public TimeSpan? Ttl { get; init; }

    /// <summary>Redis key namespace prefix. Default: <c>cachly:sem</c>.</summary>
    public string Namespace { get; init; } = "cachly:sem";

    /// <summary>
    /// Similarity ≥ this → <see cref="SemanticConfidence.High"/>. Default: 0.97.
    /// Between Threshold and this → <see cref="SemanticConfidence.Medium"/>.
    /// </summary>
    public double HighConfidenceThreshold { get; init; } = 0.97;

    /// <summary>
    /// §1 – fetch the server-side F1-calibrated threshold instead of using
    /// <see cref="SimilarityThreshold"/>. Requires vectorUrl. Default: false.
    /// </summary>
    public bool UseAdaptiveThreshold { get; init; } = false;

    /// <summary>
    /// §7 – quantize embeddings to int8 before sending to the API.
    /// Reduces JSON payload ~8x with &lt;1% quality loss.
    /// Accepted values: <c>"float32"</c> (default, no-op) or <c>"int8"</c>.
    /// </summary>
    public string Quantize { get; init; } = "float32";

    /// <summary>
    /// §4 – automatically classify the prompt into a semantic namespace.
    /// Ignored when <see cref="Namespace"/> differs from the default. Default: <c>false</c>.
    /// </summary>
    public bool AutoNamespace { get; init; } = false;

    /// <summary>
    /// §3 – enable Hybrid BM25+Vector RRF fusion search.
    /// Passes <c>hybrid: true</c> and the normalised prompt to the pgvector API
    /// so the backend merges lexical BM25 and vector cosine ranks via RRF.
    /// Requires vectorUrl. Default: <c>false</c>.
    /// </summary>
    public bool UseHybrid { get; init; } = false;

    /// <summary>
    /// Strip filler words and lowercase before embedding (default: <c>true</c>).
    /// Boosts hit rate +8–12% with no quality loss. Source of truth: sdk/shared/filler-words.ts.
    /// </summary>
    public bool NormalizePrompt { get; init; } = true;

    /// <summary>
    /// Custom filler words to strip during normalisation.
    /// When <c>null</c>, the built-in EN/DE/FR/ES/IT/PT word list is used.
    /// </summary>
    public string[]? FillerWords { get; init; } = null;
}

// ── Internal helpers ──────────────────────────────────────────────────────────

file static class SemKeyHelper
{
    /// <summary>Derive the val key from an emb key: {ns}:emb:{uuid} → {ns}:val:{uuid}</summary>
    public static string ValKey(string embKey)
    {
        var lastColon = embKey.LastIndexOf(':');
        var uuidPart = embKey[lastColon..]; // ":uuid-str"
        var nsType = embKey[..lastColon];   // "{ns}:emb"
        var secondLastColon = nsType.LastIndexOf(':');
        var ns = nsType[..secondLastColon]; // "{ns}"
        return $"{ns}:val{uuidPart}";
    }

    /// <summary>Extract the UUID (last segment) from any key.</summary>
    public static string ExtractId(string key)
    {
        var i = key.LastIndexOf(':');
        return i >= 0 ? key[(i + 1)..] : key;
    }

    /// <summary>Extract the namespace from an emb/val key: {ns}:emb:{uuid} → {ns}.</summary>
    public static string ExtractNamespace(string key, string fallback = "cachly:sem")
    {
        var last = key.LastIndexOf(':');
        if (last < 0) return fallback;
        var nsType = key[..last];
        var second = nsType.LastIndexOf(':');
        return second >= 0 ? nsType[..second] : fallback;
    }

    /// <summary>Cursor-based SCAN; collects all matching keys without blocking the server.</summary>
    public static async Task<List<string>> ScanAllAsync(IDatabase db, string pattern)
    {
        var result = new List<string>();
        long cursor = 0;
        do
        {
            var scan = await db.ExecuteAsync("SCAN",
                cursor.ToString(), "MATCH", pattern, "COUNT", "100");
            var parts = (RedisResult[])scan!;
            cursor = (long)parts[0];
            foreach (var key in (RedisResult[])parts[1]!)
                result.Add((string)key!);
        } while (cursor != 0);
        return result;
    }

    /// <summary>Returns the confidence band for a similarity score.</summary>
    public static SemanticConfidence ConfidenceBand(double sim, double threshold, double highThreshold)
    {
        if (sim >= highThreshold) return SemanticConfidence.High;
        if (sim >= threshold)     return SemanticConfidence.Medium;
        return SemanticConfidence.Uncertain;
    }
}

// ── SemanticCache ─────────────────────────────────────────────────────────────

/// <summary>
/// Cache LLM responses by <i>meaning</i>, not just exact key.
///
/// When <paramref name="vectorUrl"/> is set → uses cachly pgvector API (HNSW O(log n))
/// with graceful SCAN fallback if the API is unreachable.
/// </summary>
public sealed class SemanticCache
{
    private readonly IDatabase _db;
    private readonly string? _vectorUrl;

    // Static singleton HttpClient (best practice: reuse across requests).
    private static readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    // ── Prompt Normalisation ──────────────────────────────────────────────────

    /// <summary>
    /// Canonical filler-word list (EN/DE/FR/ES/IT/PT).
    /// Source of truth: sdk/shared/filler-words.ts
    /// Stripping these boosts hit rate +8–12% with no quality loss.
    /// </summary>
    private static readonly string[] _defaultFillerWords =
    [
        // EN
        "please", "hey", "hi", "hello",
        "could you", "can you", "would you", "will you",
        "just", "quickly", "briefly", "simply",
        "tell me", "show me", "give me", "help me", "assist me",
        "explain to me", "describe to me",
        "i need", "i want", "i would like", "i'd like", "i'm looking for",
        // DE
        "bitte", "mal eben", "schnell", "kurz", "einfach",
        "kannst du", "könntest du", "könnten sie", "würden sie", "würdest du",
        "hallo", "hi", "hey",
        "sag mir", "zeig mir", "gib mir", "hilf mir", "erkläre mir", "erklär mir",
        "ich brauche", "ich möchte", "ich hätte gerne", "ich suche",
        // FR
        "s'il vous plaît", "svp", "stp", "bonjour", "salut", "allô",
        "pouvez-vous", "pourriez-vous", "peux-tu", "pourrais-tu",
        "dis-moi", "dites-moi", "montre-moi", "montrez-moi",
        "j'ai besoin de", "je voudrais", "je cherche", "je souhaite",
        "expliquez-moi", "explique-moi", "aidez-moi", "aide-moi",
        // ES
        "por favor", "hola", "oye",
        "puedes", "podrías", "podría usted", "me puedes", "me podrías",
        "dime", "dígame", "muéstrame", "muéstreme", "dame", "deme",
        "necesito", "quisiera", "me gustaría", "quiero saber",
        "ayúdame", "ayúdeme", "explícame", "explíqueme",
        // IT
        "per favore", "perfavore", "ciao", "salve", "ehi",
        "potresti", "mi potresti", "potrebbe", "mi potrebbe",
        "dimmi", "mi dica", "mostrami", "dammi", "mi dia",
        "ho bisogno di", "vorrei", "mi piacerebbe",
        "aiutami", "mi aiuti", "spiegami", "mi spieghi",
        // PT
        "por favor", "olá", "oi", "ei",
        "pode", "poderia", "você poderia", "você pode", "podes",
        "me diga", "diga-me", "me mostre", "mostre-me", "me dê", "dê-me",
        "preciso de", "gostaria de", "quero saber", "estou procurando",
        "me ajude", "ajude-me", "explique-me", "me explique",
    ];

    /// <summary>
    /// Strip filler words, lowercase and collapse whitespace before embedding.
    /// +8–12% semantic hit-rate uplift at zero quality cost.
    /// </summary>
    /// <param name="text">Raw prompt text.</param>
    /// <param name="fillerWords">Custom word list; pass <c>null</c> for built-in EN/DE/FR/ES/IT/PT defaults.</param>
    public static string NormalizePromptText(string text, string[]? fillerWords = null)
    {
        var words = fillerWords ?? _defaultFillerWords;
        var s = text.Trim().ToLowerInvariant();
        foreach (var fw in words)
            s = System.Text.RegularExpressions.Regex.Replace(
                s,
                @"\b" + System.Text.RegularExpressions.Regex.Escape(fw) + @"\b",
                "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[?!]+$", "?");
        return s;
    }

    internal SemanticCache(IDatabase db, string? vectorUrl = null)
    {
        _db = db;
        _vectorUrl = vectorUrl;
    }

    // ── HTTP helper ───────────────────────────────────────────────────────────

    private async Task<JsonDocument?> HttpRequestAsync(
        HttpMethod method, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body != null)
            req.Content = JsonContent.Create(body);

        var resp = await _httpClient.SendAsync(req).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new CachlyException($"cachly API {method} {url} returned {(int)resp.StatusCode}: {text}");
        return text.Length > 0 ? JsonDocument.Parse(text) : null;
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Return a cached response for semantically similar prompts, or call
    /// <paramref name="fn"/> and cache the result.
    ///
    /// When a vectorUrl is configured → tries pgvector API (HNSW) first,
    /// falls back to linear SCAN gracefully.
    /// </summary>
    public async Task<SemanticResult<T>> GetOrSetAsync<T>(
        string prompt,
        Func<Task<T>> fn,
        Func<string, Task<double[]>> embedFn,
        SemanticOptions? options = null)
    {
        options ??= new SemanticOptions();

        // §4 – auto-detect namespace when requested and default ns is unchanged.
        if (options.AutoNamespace && options.Namespace == "cachly:sem")
            options = options with { Namespace = SemanticCache.DetectNamespace(prompt) };

        // Prompt normalisation – strip filler words before embedding (+8–12% hit rate).
        var textForEmbed = options.NormalizePrompt
            ? NormalizePromptText(prompt, options.FillerWords)
            : prompt;

        if (_vectorUrl != null)
        {
            // §1 – replace static threshold with server-calibrated value when requested.
            if (options.UseAdaptiveThreshold)
            {
                var adaptive = await AdaptiveThresholdAsync(options.Namespace).ConfigureAwait(false);
                options = options with { SimilarityThreshold = adaptive };
            }
            try
            {
                return await GetOrSetViaApiAsync(textForEmbed, prompt, fn, embedFn, options).ConfigureAwait(false);
            }
            catch
            {
                // Graceful degradation: API unreachable → fall back to linear SCAN.
            }
        }
        return await GetOrSetViaScanAsync(textForEmbed, prompt, fn, embedFn, options).ConfigureAwait(false);
    }

    // ── §4 Namespace Auto-Detection ───────────────────────────────────────────

    private static readonly string[] _codeKw = [
        "function ", "def ", "class ", "import ", "const ", "let ", "var ",
        "return ", " => ", "void ", "public class", "func ", "#include", "package ",
        "struct {", "interface {", "async def", "lambda ", "#!/"
    ];
    private static readonly string[] _translationKw = [
        "translate", "übersetze", "auf deutsch", "auf englisch",
        "in english", "in german", "ins deutsche", "ins englische", "übersetz",
        "traduce", "traduis", "vertaal"
    ];
    private static readonly string[] _summaryKw = [
        "summarize", "summarise", "summary", "zusammenfass", "tl;dr", "tldr",
        "key points", "stichpunkte", "fasse zusammen", "give me a brief",
        "kurze zusammenfassung", "in a nutshell"
    ];
    private static readonly string[] _qaPrefixes = [
        "what ", "who ", "where ", "when ", "why ", "how ", "which ",
        "is ", "are ", "was ", "were ", "does ", "do ", "did ",
        "can ", "could ", "would ", "should ", "will ",
        "wer ", "wie ", "wo ", "wann ", "warum ", "welche", "wieso "
    ];

    /// <summary>
    /// §4 – Classify a prompt into one of 5 semantic namespaces using text heuristics.
    /// Overhead: &lt;0.1 ms. No embedding required.
    /// Returns one of: <c>cachly:sem:code</c>, <c>:translation</c>, <c>:summary</c>,
    /// <c>:qa</c>, <c>:creative</c>.
    /// </summary>
    public static string DetectNamespace(string prompt)
    {
        var s = prompt.Trim().ToLowerInvariant();
        if (_codeKw.Any(kw => s.Contains(kw)))        return "cachly:sem:code";
        if (_translationKw.Any(kw => s.Contains(kw))) return "cachly:sem:translation";
        if (_summaryKw.Any(kw => s.Contains(kw)))     return "cachly:sem:summary";
        if (_qaPrefixes.Any(p => s.StartsWith(p)))    return "cachly:sem:qa";
        if (s.TrimEnd().EndsWith('?'))                 return "cachly:sem:qa";
        return "cachly:sem:creative";
    }

    // ── §8 Cache-Warming ──────────────────────────────────────────────────────

    /// <summary>§8 – One entry to pre-warm into the semantic cache.</summary>
    public sealed record WarmupEntry(
        string Prompt,
        Func<Task<object?>> Fn,
        string? Namespace = null);

    /// <summary>§8 – Result of a <see cref="WarmupAsync"/> call.</summary>
    public sealed record WarmupResult(int Warmed, int Skipped);

    /// <summary>
    /// §8 – Pre-warm the semantic cache with a list of prompt/fn pairs.
    ///
    /// Uses a high threshold (0.98) so already-cached entries are skipped without
    /// invoking <paramref name="embedFn"/> or each entry's Fn unnecessarily.
    /// </summary>
    public async Task<WarmupResult> WarmupAsync(
        IEnumerable<WarmupEntry> entries,
        Func<string, Task<double[]>> embedFn,
        SemanticOptions? options = null)
    {
        int warmed = 0, skipped = 0;
        var warmOpts = (options ?? new SemanticOptions()) with
        {
            SimilarityThreshold = options?.SimilarityThreshold is > 0
                ? options.SimilarityThreshold : 0.98,
        };
        foreach (var entry in entries)
        {
            var entryOpts = warmOpts with
            {
                Namespace = entry.Namespace ?? warmOpts.Namespace,
            };
            try
            {
                var result = await GetOrSetAsync(
                    entry.Prompt, entry.Fn, embedFn, entryOpts).ConfigureAwait(false);
                if (result.Hit) skipped++; else warmed++;
            }
            catch { skipped++; }
        }
        return new WarmupResult(warmed, skipped);
    }

    // ── §8 Import from JSONL log ─────────────────────────────────────────────

    /// <summary>
    /// §8 – Import prompts from a JSONL file and warm the semantic cache in batches.
    ///
    /// Each line must be a JSON object. The prompt is extracted from <paramref name="promptField"/>
    /// (default: <c>"prompt"</c>). <paramref name="responseFn"/> is called for every cache miss.
    /// </summary>
    /// <param name="filePath">Path to a JSONL file (one JSON object per line).</param>
    /// <param name="responseFn">Async factory called on cache miss.</param>
    /// <param name="embedFn">Embedding function.</param>
    /// <param name="promptField">JSON key holding the prompt text (default: <c>"prompt"</c>).</param>
    /// <param name="batchSize">Prompts processed per batch (default: 50).</param>
    /// <param name="options">Semantic options for warmup (threshold defaults to 0.98).</param>
    public async Task<WarmupResult> ImportFromLogAsync(
        string filePath,
        Func<string, Task<object?>> responseFn,
        Func<string, Task<double[]>> embedFn,
        string promptField = "prompt",
        int batchSize = 50,
        SemanticOptions? options = null)
    {
        var field = string.IsNullOrWhiteSpace(promptField) ? "prompt" : promptField;
        int bs = batchSize > 0 ? batchSize : 50;
        var warmOpts = (options ?? new SemanticOptions()) with
        {
            SimilarityThreshold = options?.SimilarityThreshold is > 0
                ? options.SimilarityThreshold : 0.98,
        };

        var lines = await File.ReadAllLinesAsync(filePath).ConfigureAwait(false);
        int totalWarmed = 0, totalSkipped = 0;

        for (int i = 0; i < lines.Length; i += bs)
        {
            var batch = new List<WarmupEntry>();
            for (int j = i; j < Math.Min(i + bs, lines.Length); j++)
            {
                var line = lines[j].Trim();
                if (string.IsNullOrEmpty(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (!doc.RootElement.TryGetProperty(field, out var pElem)) continue;
                    var prompt = pElem.GetString();
                    if (string.IsNullOrEmpty(prompt)) continue;
                    var capturedPrompt = prompt;
                    batch.Add(new WarmupEntry(capturedPrompt, () => responseFn(capturedPrompt)));
                }
                catch { /* skip malformed lines */ }
            }
            var result = await WarmupAsync(batch, embedFn, warmOpts).ConfigureAwait(false);
            totalWarmed  += result.Warmed;
            totalSkipped += result.Skipped;
        }
        return new WarmupResult(totalWarmed, totalSkipped);
    }

    // ── §1 Adaptive Threshold ─────────────────────────────────────────────────

    /// <summary>
    /// Record whether a cache hit was accepted as correct (§1).
    /// No-op when no vectorUrl is configured.
    /// </summary>
    public async Task FeedbackAsync(string hitId, bool accepted, double similarity = 0.0, string? ns = null)
    {
        if (_vectorUrl is null) return;
        ns ??= "cachly:sem";
        try
        {
            await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/feedback",
                new { hit_id = hitId, accepted, similarity, @namespace = ns }).ConfigureAwait(false);
        }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// Return the server-side F1-calibrated threshold for a namespace (§1).
    /// Falls back to 0.85 when no calibration data exists.
    /// </summary>
    public async Task<double> AdaptiveThresholdAsync(string? ns = null)
    {
        if (_vectorUrl is null) return 0.85;
        ns ??= "cachly:sem";
        try
        {
            using var doc = await HttpRequestAsync(
                HttpMethod.Get, $"{_vectorUrl}/threshold?namespace={Uri.EscapeDataString(ns)}")
                .ConfigureAwait(false);
            if (doc?.RootElement.TryGetProperty("threshold", out var el) == true)
                return el.GetDouble();
        }
        catch { /* best-effort */ }
        return 0.85;
    }

    // ── §7 int8 Quantization ──────────────────────────────────────────────────

    /// <summary>
    /// Scalar-quantize a float64 embedding to int8 range [-128, 127] (§7).
    /// Reduces API JSON payload ~8x (1536-dim: 12 KB → 1.5 KB) with &lt;1% quality loss.
    /// </summary>
    public static (int[] Values, double Min, double Max) QuantizeEmbedding(double[] vec)
    {
        if (vec.Length == 0) return (Array.Empty<int>(), 0.0, 0.0);
        var min = vec[0]; var max = vec[0];
        foreach (var v in vec) { if (v < min) min = v; if (v > max) max = v; }
        var rng = max - min;
        if (rng == 0) return (new int[vec.Length], min, max);
        var scale = 255.0 / rng;
        var values = vec.Select(v => Math.Clamp((int)Math.Round(scale * (v - min)) - 128, -128, 127)).ToArray();
        return (values, min, max);
    }

    private async Task<SemanticResult<T>> GetOrSetViaApiAsync<T>(
        string normalizedPrompt,
        string originalPrompt,
        Func<Task<T>> fn,
        Func<string, Task<double[]>> embedFn,
        SemanticOptions options)
    {
        var ns = options.Namespace;
        var queryEmbed = await embedFn(normalizedPrompt).ConfigureAwait(false);

        // §7 – build search body with optional int8 quantization.
        object searchBody;
        object indexEmbedding;
        if (options.Quantize == "int8")
        {
            var (values, min, max) = QuantizeEmbedding(queryEmbed);
            var q8 = new { values, min, max };
            searchBody = options.UseHybrid && normalizedPrompt.Length > 0
                ? new { embedding_q8 = q8, @namespace = ns, threshold = options.SimilarityThreshold, hybrid = true, prompt = normalizedPrompt }
                : (object)new { embedding_q8 = q8, @namespace = ns, threshold = options.SimilarityThreshold };
            indexEmbedding = q8;
        }
        else
        {
            searchBody = options.UseHybrid && normalizedPrompt.Length > 0
                ? new { embedding = queryEmbed, @namespace = ns, threshold = options.SimilarityThreshold, hybrid = true, prompt = normalizedPrompt }
                : (object)new { embedding = queryEmbed, @namespace = ns, threshold = options.SimilarityThreshold };
            indexEmbedding = queryEmbed;
        }

        // 1. Search via pgvector API.
        using var searchDoc = await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/search", searchBody)
            .ConfigureAwait(false);

        if (searchDoc != null)
        {
            var root = searchDoc.RootElement;
            if (root.TryGetProperty("found", out var foundEl) && foundEl.GetBoolean()
                && root.TryGetProperty("id", out var idEl))
            {
                var id = idEl.GetString() ?? "";
                var sim = root.TryGetProperty("similarity", out var simEl) ? simEl.GetDouble() : 0.0;
                var vKey = $"{ns}:val:{id}";
                var valRaw = await _db.StringGetAsync(vKey).ConfigureAwait(false);
                if (valRaw.HasValue)
                {
                    try
                    {
                        var hit = JsonSerializer.Deserialize<T>(valRaw.ToString())
                            ?? throw new CachlyException("Failed to deserialize cached value.");
                        var conf = SemKeyHelper.ConfidenceBand(sim, options.SimilarityThreshold, options.HighConfidenceThreshold);
                        return new SemanticResult<T>(hit, Hit: true, Similarity: sim, Confidence: conf);
                    }
                    catch { /* orphaned pgvector entry – fall through to miss */ }
                }
            }
        }

        // Cache miss – write val to Valkey, index in pgvector.
        var value = await fn().ConfigureAwait(false);
        var newId = Guid.NewGuid().ToString();
        var newVKey = $"{ns}:val:{newId}";
        var valPayload = JsonSerializer.Serialize(value);

        if (options.Ttl.HasValue)
            await _db.StringSetAsync(newVKey, valPayload, options.Ttl).ConfigureAwait(false);
        else
            await _db.StringSetAsync(newVKey, valPayload).ConfigureAwait(false);

        // Index in pgvector API (best-effort).
        try
        {
            object indexBody = options.Quantize == "int8"
                ? (options.Ttl.HasValue
                    ? new { id = newId, embedding_q8 = indexEmbedding, prompt = normalizedPrompt, @namespace = ns,
                            expires_at = DateTime.UtcNow.Add(options.Ttl.Value).ToString("O") }
                    : (object)new { id = newId, embedding_q8 = indexEmbedding, prompt = normalizedPrompt, @namespace = ns })
                : (options.Ttl.HasValue
                    ? new { id = newId, embedding = queryEmbed, prompt = normalizedPrompt, @namespace = ns,
                            expires_at = DateTime.UtcNow.Add(options.Ttl.Value).ToString("O") }
                    : (object)new { id = newId, embedding = queryEmbed, prompt = normalizedPrompt, @namespace = ns });

            await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/entries", indexBody).ConfigureAwait(false);
        }
        catch { /* best-effort */ }

        return new SemanticResult<T>(value, Hit: false, Similarity: null);
    }

    private async Task<SemanticResult<T>> GetOrSetViaScanAsync<T>(
        string normalizedPrompt,
        string originalPrompt,
        Func<Task<T>> fn,
        Func<string, Task<double[]>> embedFn,
        SemanticOptions options)
    {
        var ns = options.Namespace;
        var queryEmbed = await embedFn(normalizedPrompt).ConfigureAwait(false);

        var bestSim = double.NegativeInfinity;
        string? bestValKey = null;

        foreach (var embKey in await SemKeyHelper.ScanAllAsync(_db, $"{ns}:emb:*").ConfigureAwait(false))
        {
            var raw = await _db.StringGetAsync(embKey).ConfigureAwait(false);
            if (!raw.HasValue) continue;
            try
            {
                using var doc = JsonDocument.Parse(raw.ToString());
                var root = doc.RootElement;
                if (!root.TryGetProperty("embedding", out var embedEl)) continue;
                var stored = embedEl.EnumerateArray().Select(e => e.GetDouble()).ToArray();
                var sim = CosineSimilarity(queryEmbed, stored);
                if (sim > bestSim)
                {
                    bestSim = sim;
                    bestValKey = SemKeyHelper.ValKey(embKey);
                }
            }
            catch { /* skip malformed */ }
        }

        if (bestValKey != null && bestSim >= options.SimilarityThreshold)
        {
            var valRaw = await _db.StringGetAsync(bestValKey).ConfigureAwait(false);
            if (valRaw.HasValue)
            {
                try
                {
                    var hit = JsonSerializer.Deserialize<T>(valRaw.ToString())
                        ?? throw new CachlyException("Failed to deserialize cached value.");
                    var conf = SemKeyHelper.ConfidenceBand(bestSim, options.SimilarityThreshold, options.HighConfidenceThreshold);
                    return new SemanticResult<T>(hit, Hit: true, Similarity: bestSim, Confidence: conf);
                }
                catch { /* orphaned emb – fall through to miss */ }
            }
        }

        // Cache miss – write val first, then emb.
        var value = await fn().ConfigureAwait(false);
        var id = Guid.NewGuid().ToString();
        var embKey2 = $"{ns}:emb:{id}";
        var vKey2 = $"{ns}:val:{id}";

        var embPayload = JsonSerializer.Serialize(new
        {
            embedding        = queryEmbed,
            prompt           = normalizedPrompt,
            original_prompt  = string.IsNullOrEmpty(originalPrompt) ? normalizedPrompt : originalPrompt,
        });
        var valPayload2 = JsonSerializer.Serialize(value);

        if (options.Ttl.HasValue)
        {
            await _db.StringSetAsync(vKey2, valPayload2, options.Ttl).ConfigureAwait(false);
            await _db.StringSetAsync(embKey2, embPayload, options.Ttl).ConfigureAwait(false);
        }
        else
        {
            await _db.StringSetAsync(vKey2, valPayload2).ConfigureAwait(false);
            await _db.StringSetAsync(embKey2, embPayload).ConfigureAwait(false);
        }

        return new SemanticResult<T>(value, Hit: false, Similarity: null);
    }

    /// <summary>
    /// Remove a single semantic cache entry by its key ({ns}:emb:{uuid}).
    ///
    /// In API mode: deletes val from Valkey + calls DELETE on the pgvector API.
    /// In SCAN mode: deletes both emb and val from Valkey.
    /// </summary>
    public async Task<bool> InvalidateAsync(string key)
    {
        var id = SemKeyHelper.ExtractId(key);
        var ns = SemKeyHelper.ExtractNamespace(key);
        var vKey = $"{ns}:val:{id}";

        if (_vectorUrl != null)
        {
            await _db.KeyDeleteAsync(new RedisKey[] { vKey }).ConfigureAwait(false);
            try
            {
                await HttpRequestAsync(HttpMethod.Delete, $"{_vectorUrl}/entries/{id}")
                    .ConfigureAwait(false);
                return true;
            }
            catch { return false; }
        }

        var deleted = await _db.KeyDeleteAsync(new RedisKey[] { key, vKey }).ConfigureAwait(false);
        return deleted > 0;
    }

    /// <summary>
    /// List all cached prompts with their keys.
    ///
    /// In API mode: queries pgvector API, returns keys of the form {ns}:emb:{uuid}.
    /// In SCAN mode: scans Valkey emb keys.
    /// </summary>
    public async Task<List<(string Key, string Prompt)>> EntriesAsync(string? ns = null)
    {
        ns ??= "cachly:sem";

        if (_vectorUrl != null)
        {
            try
            {
                using var doc = await HttpRequestAsync(
                    HttpMethod.Get, $"{_vectorUrl}/entries?namespace={Uri.EscapeDataString(ns)}")
                    .ConfigureAwait(false);
                var result = new List<(string, string)>();
                if (doc?.RootElement.TryGetProperty("data", out var data) == true)
                {
                    foreach (var item in data.EnumerateArray())
                    {
                        var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        var prompt = item.TryGetProperty("prompt", out var p) ? p.GetString() ?? "" : "";
                        if (id.Length > 0) result.Add(($"{ns}:emb:{id}", prompt));
                    }
                }
                return result;
            }
            catch
            {
                // Graceful fallback to SCAN.
            }
        }

        var scanResult = new List<(string, string)>();
        foreach (var embKey in await SemKeyHelper.ScanAllAsync(_db, $"{ns}:emb:*").ConfigureAwait(false))
        {
            var raw = await _db.StringGetAsync(embKey).ConfigureAwait(false);
            if (!raw.HasValue) continue;
            try
            {
                using var doc2 = JsonDocument.Parse(raw.ToString());
                var root2 = doc2.RootElement;
                var prompt = (root2.TryGetProperty("original_prompt", out var ope) && ope.GetString() is { Length: > 0 } op)
                    ? op
                    : (root2.TryGetProperty("prompt", out var pe) ? pe.GetString() ?? "" : "");
                scanResult.Add((embKey, prompt));
            }
            catch { /* skip */ }
        }
        return scanResult;
    }

    /// <summary>
    /// Delete all entries in the semantic cache namespace.
    ///
    /// In API mode: calls the flush endpoint + purges val keys from Valkey.
    /// In SCAN mode: deletes all emb and val keys from Valkey.
    /// Returns count of logical entries deleted.
    /// </summary>
    public async Task<long> FlushAsync(string? ns = null)
    {
        ns ??= "cachly:sem";

        if (_vectorUrl != null)
        {
            long deleted = 0;
            try
            {
                using var doc = await HttpRequestAsync(
                    HttpMethod.Delete, $"{_vectorUrl}/flush?namespace={Uri.EscapeDataString(ns)}")
                    .ConfigureAwait(false);
                if (doc?.RootElement.TryGetProperty("deleted", out var d) == true)
                    deleted = d.GetInt64();
            }
            catch { /* best-effort */ }

            // Purge val keys from Valkey.
            var valKeys = await SemKeyHelper.ScanAllAsync(_db, $"{ns}:val:*").ConfigureAwait(false);
            if (valKeys.Count > 0)
                await _db.KeyDeleteAsync(valKeys.Select(k => (RedisKey)k).ToArray()).ConfigureAwait(false);

            return deleted;
        }

        var embKeys = await SemKeyHelper.ScanAllAsync(_db, $"{ns}:emb:*").ConfigureAwait(false);
        var allValKeys = await SemKeyHelper.ScanAllAsync(_db, $"{ns}:val:*").ConfigureAwait(false);
        var all = embKeys.Concat(allValKeys).Select(k => (RedisKey)k).ToArray();
        if (all.Length > 0) await _db.KeyDeleteAsync(all).ConfigureAwait(false);
        return embKeys.Count;
    }

    /// <summary>
    /// Return the number of entries in the semantic cache namespace.
    ///
    /// In API mode: queries the pgvector API.
    /// In SCAN mode: scans Valkey emb keys.
    /// </summary>
    public async Task<long> SizeAsync(string? ns = null)
    {
        ns ??= "cachly:sem";

        if (_vectorUrl != null)
        {
            try
            {
                using var doc = await HttpRequestAsync(
                    HttpMethod.Get, $"{_vectorUrl}/size?namespace={Uri.EscapeDataString(ns)}")
                    .ConfigureAwait(false);
                if (doc?.RootElement.TryGetProperty("size", out var s) == true)
                    return s.GetInt64();
            }
            catch
            {
                // Fallback to SCAN.
            }
        }
        return (await SemKeyHelper.ScanAllAsync(_db, $"{ns}:emb:*").ConfigureAwait(false)).Count;
    }

    private static double CosineSimilarity(double[] a, double[] b)
    {
        var len = Math.Min(a.Length, b.Length);
        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < len; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        var denom = Math.Sqrt(normA) * Math.Sqrt(normB);
        return denom == 0 ? 0 : dot / denom;
    }

    // ── New API Methods (SDK Feature Gap) ─────────────────────────────────────

    /// <summary>
    /// Set the F1-calibrated similarity threshold for a namespace.
    /// <c>POST /v1/sem/:token/threshold</c>
    /// </summary>
    public async Task SetThresholdAsync(string @namespace, double threshold)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for SetThresholdAsync");
        await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/threshold",
            new { @namespace, threshold }).ConfigureAwait(false);
    }

    /// <summary>
    /// Return cache statistics for a namespace.
    /// <c>GET /v1/sem/:token/stats</c>
    /// </summary>
    public async Task<CacheStats> StatsAsync(string? @namespace = null)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for StatsAsync");
        @namespace ??= "cachly:sem";
        using var doc = await HttpRequestAsync(HttpMethod.Get,
            $"{_vectorUrl}/stats?namespace={Uri.EscapeDataString(@namespace)}")
            .ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        return new CacheStats(
            Hits:       root.TryGetProperty("hits",     out var h) ? h.GetInt64() : 0,
            Misses:     root.TryGetProperty("misses",   out var m) ? m.GetInt64() : 0,
            HitRate:    root.TryGetProperty("hit_rate", out var hr) ? hr.GetDouble() : 0.0,
            Total:      root.TryGetProperty("total",    out var t) ? t.GetInt64() : 0,
            Namespaces: root.TryGetProperty("namespaces", out var ns)
                        ? ns.EnumerateArray().ToList() : null);
    }

    /// <summary>
    /// SSE-streaming semantic search – yields text chunks via <see cref="IAsyncEnumerable{T}"/>.
    /// <c>POST /v1/sem/:token/search/stream</c>
    /// </summary>
    public async IAsyncEnumerable<string> StreamSearchAsync(
        string prompt,
        Func<string, Task<double[]>> embedFn,
        string? @namespace = null,
        double threshold = 0.85,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_vectorUrl is null) yield break;
        @namespace ??= "cachly:sem";
        var textForEmbed = NormalizePromptText(prompt);
        var embedding = await embedFn(textForEmbed).ConfigureAwait(false);
        var body = JsonSerializer.Serialize(new
        {
            embedding, @namespace, threshold, prompt,
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_vectorUrl}/search/stream");
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        while (!reader.EndOfStream && !cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line["data:".Length..].Trim();
            if (data.Length == 0 || data == "{}") continue;
            string? text = null;
            try
            {
                using var chunk = JsonDocument.Parse(data);
                if (chunk.RootElement.TryGetProperty("text", out var textEl))
                    text = textEl.GetString();
            }
            catch { /* skip malformed lines */ }
            if (text?.Length > 0) yield return text;
        }
    }

    /// <summary>
    /// Bulk-index up to 500 semantic cache entries.
    /// <c>POST /v1/sem/:token/entries/batch</c>
    /// </summary>
    public async Task<BatchIndexResult> BatchIndexAsync(IEnumerable<BatchIndexEntry> entries)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for BatchIndexAsync");
        var list = entries.ToList();
        if (list.Count > 500) throw new CachlyException("BatchIndexAsync: max 500 entries per request");
        using var doc = await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/entries/batch",
            new
            {
                entries = list.Select(e => new
                {
                    id = e.Id, prompt = e.Prompt, embedding = e.Embedding,
                    @namespace = e.Namespace, expires_at = e.ExpiresAt,
                })
            }).ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        return new BatchIndexResult(
            Indexed: root.TryGetProperty("indexed", out var i) ? i.GetInt32() : 0,
            Skipped: root.TryGetProperty("skipped", out var s) ? s.GetInt32() : 0);
    }

    /// <summary>Create a new vector index. <c>POST /v1/sem/:token/indexes</c></summary>
    public async Task CreateIndexAsync(
        string @namespace, int dimensions = 1536,
        string model = "text-embedding-3-small",
        string metric = "cosine", bool hybridEnabled = false)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for CreateIndexAsync");
        await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/indexes",
            new { @namespace, dimensions, model, metric, hybrid_enabled = hybridEnabled })
            .ConfigureAwait(false);
    }

    /// <summary>Delete an index. <c>DELETE /v1/sem/:token/indexes/:namespace</c></summary>
    public async Task DeleteIndexAsync(string @namespace)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for DeleteIndexAsync");
        await HttpRequestAsync(HttpMethod.Delete,
            $"{_vectorUrl}/indexes/{Uri.EscapeDataString(@namespace)}")
            .ConfigureAwait(false);
    }

    /// <summary>Attach JSONB metadata to an entry. <c>POST /v1/sem/:token/metadata</c></summary>
    public async Task SetMetadataAsync(string entryId, object metadata)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for SetMetadataAsync");
        await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/metadata",
            new { entry_id = entryId, metadata }).ConfigureAwait(false);
    }

    /// <summary>
    /// Semantic search with metadata filter.
    /// <c>POST /v1/sem/:token/search/filtered</c>
    /// </summary>
    public async Task<JsonDocument?> FilteredSearchAsync(
        string prompt,
        Func<string, Task<double[]>> embedFn,
        string? @namespace = null,
        double threshold = 0.85,
        object? filter = null,
        int limit = 5)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for FilteredSearchAsync");
        @namespace ??= "cachly:sem";
        var embedding = await embedFn(NormalizePromptText(prompt)).ConfigureAwait(false);
        return await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/search/filtered",
            new { prompt, embedding, @namespace, threshold, filter = filter ?? new { }, limit })
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Configure content-safety guardrails.
    /// <c>POST /v1/sem/:token/guardrails</c>
    /// </summary>
    public async Task SetGuardrailAsync(
        string? @namespace = null,
        string piiAction = "block",
        string toxicAction = "flag",
        double toxicThreshold = 0.8)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for SetGuardrailAsync");
        @namespace ??= "cachly:sem";
        await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/guardrails",
            new { @namespace, pii_action = piiAction, toxic_action = toxicAction,
                  toxic_threshold = toxicThreshold })
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Remove guardrail configuration.
    /// <c>DELETE /v1/sem/:token/guardrails/:namespace</c>
    /// </summary>
    public async Task DeleteGuardrailAsync(string @namespace)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for DeleteGuardrailAsync");
        await HttpRequestAsync(HttpMethod.Delete,
            $"{_vectorUrl}/guardrails/{Uri.EscapeDataString(@namespace)}")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Check text against configured guardrails.
    /// <c>POST /v1/sem/:token/guardrails/check</c>
    /// </summary>
    public async Task<GuardrailCheckResult> CheckGuardrailAsync(string text, string? @namespace = null)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for CheckGuardrailAsync");
        @namespace ??= "cachly:sem";
        using var doc = await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/guardrails/check",
            new { text, @namespace }).ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        var safe = !root.TryGetProperty("safe", out var safeEl) || safeEl.GetBoolean();
        var violations = root.TryGetProperty("violations", out var vElem)
            ? vElem.EnumerateArray().Select(v => new GuardrailViolation(
                Type:    v.TryGetProperty("type",    out var t)   ? t.GetString() ?? "" : "",
                Pattern: v.TryGetProperty("pattern", out var pat) ? pat.GetString() ?? "" : "",
                Action:  v.TryGetProperty("action",  out var act) ? act.GetString() ?? "" : ""))
              .ToList()
            : new List<GuardrailViolation>();
        return new GuardrailCheckResult(safe, violations);
    }

    /// <summary>
    /// Re-warm the semantic cache from existing entries.
    /// <c>POST /v1/sem/:token/warmup/snapshot</c>
    /// </summary>
    public async Task<SnapshotWarmupResult> SnapshotWarmupAsync(string? @namespace = null, int limit = 100)
    {
        if (_vectorUrl is null) throw new CachlyException("vectorUrl is required for SnapshotWarmupAsync");
        @namespace ??= "cachly:sem";
        using var doc = await HttpRequestAsync(HttpMethod.Post, $"{_vectorUrl}/warmup/snapshot",
            new { @namespace, limit }).ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        return new SnapshotWarmupResult(
            Warmed:     root.TryGetProperty("warmed",      out var w) ? w.GetInt32() : 0,
            DurationMs: root.TryGetProperty("duration_ms", out var d) ? d.GetInt64() : 0);
    }
}

// ── CachlyClient ──────────────────────────────────────────────────────────────

/// <summary>
/// Official .NET client for cachly.dev managed Valkey/Redis instances.
/// Wraps StackExchange.Redis with a typed API and optional semantic AI caching.
/// </summary>
/// <example>
/// <code>
/// await using var cache = await CachlyClient.ConnectAsync(
///     url: "redis://:password@host:6379",
///     vectorUrl: Environment.GetEnvironmentVariable("CACHLY_VECTOR_URL"));
///
/// // Semantic cache (Speed/Business tiers)
/// var result = await cache.Semantic.GetOrSetAsync(
///     prompt: question,
///     fn: () => openAI.AskAsync(question),
///     embedFn: text => openAI.EmbedAsync(text));
/// if (result.Hit)
///     Console.WriteLine($"⚡ Cache hit, similarity={result.Similarity:F3}");
/// </code>
/// </example>
public sealed class CachlyClient : IAsyncDisposable
{
    private readonly ConnectionMultiplexer _mux;
    private readonly IDatabase _db;
    private readonly string? _batchUrl;
    private readonly string? _pubsubUrl;
    private readonly string? _workflowUrl;
    private readonly string? _llmProxyUrl;
    private static readonly HttpClient _sharedHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    private CachlyClient(
        ConnectionMultiplexer mux, string? vectorUrl, string? batchUrl = null,
        string? pubsubUrl = null, string? workflowUrl = null, string? llmProxyUrl = null)
    {
        _mux = mux;
        _db = mux.GetDatabase();
        Semantic = new SemanticCache(_db, vectorUrl);
        _batchUrl    = batchUrl?.TrimEnd('/');
        _pubsubUrl   = pubsubUrl?.TrimEnd('/');
        _workflowUrl = workflowUrl?.TrimEnd('/');
        _llmProxyUrl = llmProxyUrl?.TrimEnd('/');
    }

    /// <summary>Semantic cache helper for AI workloads (Speed/Business tiers).</summary>
    public SemanticCache Semantic { get; }

    /// <summary>Pub/Sub client. <c>null</c> when <c>pubsubUrl</c> was not configured.</summary>
    public PubSubClient? PubSub => _pubsubUrl is null ? null : new PubSubClient(_pubsubUrl, _sharedHttp);

    /// <summary>Workflow checkpoint client. <c>null</c> when <c>workflowUrl</c> was not configured.</summary>
    public WorkflowClient? Workflow => _workflowUrl is null ? null : new WorkflowClient(_workflowUrl, _sharedHttp);

    /// <summary>
    /// Connect to a cachly instance by URL.
    /// </summary>
    /// <param name="url">Format: <c>redis://:password@host:port</c></param>
    /// <param name="vectorUrl">
    /// Optional pgvector API URL: <c>https://api.cachly.dev/v1/sem/{token}</c>.
    /// When set, <see cref="Semantic"/> uses HNSW O(log n) with graceful SCAN fallback.
    /// </param>
    /// <param name="batchUrl">
    /// Optional KV Batch API URL: <c>https://api.cachly.dev/v1/cache/{token}</c>.
    /// When set, <see cref="BatchAsync"/> sends all ops in one HTTP request.
    /// </param>
    public static async Task<CachlyClient> ConnectAsync(
        string url,
        string? vectorUrl  = null,
        string? batchUrl   = null,
        string? pubsubUrl  = null,
        string? workflowUrl= null,
        string? llmProxyUrl= null)
    {
        var uri = new Uri(url);
        var host = uri.Host;
        var port = uri.Port > 0 ? uri.Port : 6379;
        var password = Uri.UnescapeDataString(uri.UserInfo.TrimStart(':'));

        var config = new ConfigurationOptions
        {
            EndPoints = { $"{host}:{port}" },
            Password = string.IsNullOrEmpty(password) ? null : password,
            Ssl = url.StartsWith("rediss://"),
            AbortOnConnectFail = false,
            ConnectTimeout = 5000,
            AsyncTimeout = 5000,
        };

        var mux = await ConnectionMultiplexer.ConnectAsync(config).ConfigureAwait(false);
        return new CachlyClient(mux, vectorUrl, batchUrl, pubsubUrl, workflowUrl, llmProxyUrl);
    }

    // ── Basic operations ──────────────────────────────────────────────────────

    /// <summary>Retrieve a value by key. Returns <c>null</c> when not found.</summary>
    public async Task<T?> GetAsync<T>(string key)
    {
        var raw = await _db.StringGetAsync(key).ConfigureAwait(false);
        if (!raw.HasValue) return default;
        return JsonSerializer.Deserialize<T>(raw.ToString());
    }

    /// <summary>Store a value. Pass <paramref name="ttl"/> for automatic expiry.</summary>
    public async Task SetAsync<T>(string key, T value, TimeSpan? ttl = null)
    {
        var serialized = JsonSerializer.Serialize(value);
        await _db.StringSetAsync(key, serialized, ttl).ConfigureAwait(false);
    }

    /// <summary>Delete one or more keys. Returns the number of keys deleted.</summary>
    public async Task<long> DelAsync(params string[] keys)
        => await _db.KeyDeleteAsync(keys.Select(k => (RedisKey)k).ToArray()).ConfigureAwait(false);

    /// <summary>Check whether a key exists.</summary>
    public Task<bool> ExistsAsync(string key) => _db.KeyExistsAsync(key);

    /// <summary>Update TTL for an existing key.</summary>
    public Task<bool> ExpireAsync(string key, TimeSpan ttl) => _db.KeyExpireAsync(key, ttl);

    /// <summary>Atomic counter increment. Returns the new value.</summary>
    public Task<long> IncrAsync(string key) => _db.StringIncrementAsync(key);

    /// <summary>
    /// Return the remaining TTL for a key.
    /// Returns <c>null</c> if the key has no expiry; <c>TimeSpan.Zero</c> if the key does not exist.
    /// </summary>
    public async Task<TimeSpan?> GetTtlAsync(string key)
    {
        var ttl = await _db.KeyTimeToLiveAsync(key).ConfigureAwait(false);
        return ttl; // null = no expiry, TimeSpan.Zero = key not found by convention
    }

    /// <summary>
    /// Check connectivity to the cache server.
    /// Returns <c>true</c> if the server responds to PING.
    /// </summary>
    public async Task<bool> PingAsync()
    {
        try
        {
            var latency = await _db.PingAsync().ConfigureAwait(false);
            return latency >= TimeSpan.Zero;
        }
        catch { return false; }
    }

    /// <summary>Get-or-set: return cached value or call <paramref name="fn"/>, cache and return result.</summary>
    public async Task<T> GetOrSetAsync<T>(string key, Func<Task<T>> fn, TimeSpan? ttl = null)
    {
        var cached = await GetAsync<T>(key).ConfigureAwait(false);
        if (cached is not null) return cached;
        var value = await fn().ConfigureAwait(false);
        await SetAsync(key, value, ttl).ConfigureAwait(false);
        return value;
    }

    /// <summary>Direct access to the underlying StackExchange.Redis database.</summary>
    public IDatabase Raw => _db;

    // ── Bulk operations ───────────────────────────────────────────────────────

    /// <summary>One item in a bulk <see cref="MSetAsync"/> call.</summary>
    public sealed record MSetItem(string Key, object Value, TimeSpan? Ttl = null);

    /// <summary>
    /// Set multiple key-value pairs in a single pipeline round-trip.
    /// Supports per-key TTL – unlike native MSET which has no expiry option.
    /// </summary>
    /// <example>
    /// <code>
    /// await cache.MSetAsync(new[] {
    ///     new CachlyClient.MSetItem("user:1", new { name = "Alice" }, TimeSpan.FromMinutes(5)),
    ///     new CachlyClient.MSetItem("user:2", new { name = "Bob" }),
    /// });
    /// </code>
    /// </example>
    public async Task MSetAsync(IEnumerable<MSetItem> items)
    {
        var list = items.ToList();
        if (list.Count == 0) return;
        var batch = _db.CreateBatch();
        var tasks = new List<Task>();
        foreach (var item in list)
        {
            var json = JsonSerializer.Serialize(item.Value);
            tasks.Add(batch.StringSetAsync(item.Key, json, item.Ttl));
        }
        batch.Execute();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Retrieve multiple keys in one round-trip (native MGET).
    /// Returns an array in the same order as <paramref name="keys"/>; missing keys are <c>null</c>.
    /// </summary>
    /// <example>
    /// <code>
    /// var results = await cache.MGetAsync&lt;User&gt;(new[] { "user:1", "user:2" });
    /// </code>
    /// </example>
    public async Task<T?[]> MGetAsync<T>(IEnumerable<string> keys)
    {
        var keyList = keys.ToList();
        if (keyList.Count == 0) return Array.Empty<T?>();
        var redisKeys = keyList.Select(k => (RedisKey)k).ToArray();
        var raws = await _db.StringGetAsync(redisKeys).ConfigureAwait(false);
        return raws.Select(raw =>
        {
            if (!raw.HasValue) return default;
            return JsonSerializer.Deserialize<T>(raw.ToString());
        }).ToArray();
    }

    // ── Distributed lock ──────────────────────────────────────────────────────

    /// <summary>
    /// Handle returned by a successful <see cref="LockAsync"/> call.
    /// Call <see cref="ReleaseAsync"/> in a <c>finally</c> block to free the lock early.
    /// </summary>
    public sealed class LockHandle : IAsyncDisposable
    {
        private readonly IDatabase _db;
        private readonly string _lockKey;
        private bool _released;

        /// <summary>Unique fencing token for this lock acquisition.</summary>
        public string Token { get; }

        internal LockHandle(IDatabase db, string lockKey, string token)
        {
            _db = db; _lockKey = lockKey; Token = token;
        }

        private const string ReleaseScript =
            "if redis.call('get', KEYS[1]) == ARGV[1] then " +
            "  return redis.call('del', KEYS[1]) " +
            "else " +
            "  return 0 " +
            "end";

        /// <summary>Release the lock atomically. No-op if already expired or released.</summary>
        public async Task ReleaseAsync()
        {
            if (_released) return;
            _released = true;
            await _db.ScriptEvaluateAsync(ReleaseScript,
                new RedisKey[] { _lockKey },
                new RedisValue[] { Token }).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync() => await ReleaseAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Acquire a distributed lock using Redis <c>SET NX PX</c> (Redlock-lite pattern).
    /// Returns a <see cref="LockHandle"/> on success, or <c>null</c> when all attempts are exhausted.
    /// The lock auto-expires after <paramref name="ttl"/> to prevent deadlocks.
    /// </summary>
    /// <example>
    /// <code>
    /// await using var lock = await cache.LockAsync("job:invoice:42", TimeSpan.FromSeconds(5), retries: 5);
    /// if (lock is null) throw new InvalidOperationException("Busy");
    /// await ProcessInvoiceAsync();
    /// </code>
    /// </example>
    public async Task<LockHandle?> LockAsync(string key, TimeSpan ttl, int retries = 3, TimeSpan? retryDelay = null)
    {
        var delay = retryDelay ?? TimeSpan.FromMilliseconds(50);
        var lockKey = $"cachly:lock:{key}";
        var token = Guid.NewGuid().ToString("N");
        for (var attempt = 0; attempt <= retries; attempt++)
        {
            var acquired = await _db.StringSetAsync(lockKey, token, ttl, When.NotExists).ConfigureAwait(false);
            if (acquired) return new LockHandle(_db, lockKey, token);
            if (attempt < retries)
                await Task.Delay(delay).ConfigureAwait(false);
        }
        return null;
    }

    // ── Batch API ─────────────────────────────────────────────────────────────

    /// <summary>One operation in a <see cref="BatchAsync"/> call.</summary>
    public sealed record BatchOp(string Op, string Key, string? Value = null, int? Ttl = null)
    {
        public static BatchOp Get(string key) => new("get", key);
        public static BatchOp Set(string key, string value, int? ttl = null) => new("set", key, value, ttl);
        public static BatchOp Del(string key) => new("del", key);
        public static BatchOp Exists(string key) => new("exists", key);
        public static BatchOp GetTtl(string key) => new("ttl", key);
    }

    /// <summary>Result of a single op in a <see cref="BatchAsync"/> call.</summary>
    public sealed class BatchOpResult
    {
        /// <summary>Value for "get" ops. <c>null</c> = key not found.</summary>
        public string? Value { get; init; }
        /// <summary><c>true</c> if the "get" key existed.</summary>
        public bool Found { get; init; }
        /// <summary><c>true</c> for successful "set" and "del" (≥1 key deleted).</summary>
        public bool Ok { get; init; }
        /// <summary>Result of "exists" op.</summary>
        public bool Exists { get; init; }
        /// <summary>Remaining TTL in seconds. -1 = no expiry, -2 = not found.</summary>
        public long TtlSeconds { get; init; } = -2;
        /// <summary>Per-op error message (non-fatal).</summary>
        public string? Error { get; init; }
    }

    /// <summary>
    /// Execute multiple cache operations in a <b>single round-trip</b>.
    ///
    /// When <c>batchUrl</c> is configured, all ops are sent via
    /// <c>POST {batchUrl}/batch</c> (one HTTP call).
    /// Otherwise they fall back to a Redis pipeline.
    ///
    /// Supported ops: "get" → Value+Found, "set" → Ok, "del" → Ok,
    /// "exists" → Exists, "ttl" → TtlSeconds.
    /// </summary>
    /// <example>
    /// <code>
    /// var results = await cache.BatchAsync(new[] {
    ///     CachlyClient.BatchOp.Get("user:1"),
    ///     CachlyClient.BatchOp.Get("config:app"),
    ///     CachlyClient.BatchOp.Set("visits", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ttl: 86400),
    /// });
    /// string? user   = results[0].Value;   // null if not found
    /// string? config = results[1].Value;
    /// bool ok        = results[2].Ok;
    /// </code>
    /// </example>
    public async Task<IReadOnlyList<BatchOpResult>> BatchAsync(
        IEnumerable<BatchOp> ops, CancellationToken cancellationToken = default)
    {
        var list = ops.ToList();
        if (list.Count == 0) return Array.Empty<BatchOpResult>();

        return _batchUrl != null
            ? await BatchViaHttpAsync(list, cancellationToken).ConfigureAwait(false)
            : await BatchViaPipelineAsync(list, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<BatchOpResult>> BatchViaHttpAsync(
        List<BatchOp> ops, CancellationToken ct)
    {
        using var http = new HttpClient();
        var body = new { ops = ops.Select(o => new { op = o.Op, key = o.Key, value = o.Value, ttl = o.Ttl }) };
        var json = JsonSerializer.Serialize(body);
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync($"{_batchUrl}/batch", content, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var results = new List<BatchOpResult>(ops.Count);
        var arr = doc.RootElement.GetProperty("results");
        var idx = 0;
        foreach (var r in arr.EnumerateArray())
        {
            if (idx >= ops.Count) break;
            var op = ops[idx++];
            if (r.TryGetProperty("error", out var errEl) && errEl.GetString() is { Length: > 0 } errStr)
            {
                results.Add(new BatchOpResult { Error = errStr });
                continue;
            }
            results.Add(op.Op switch
            {
                "get" => new BatchOpResult
                {
                    Value = r.TryGetProperty("value", out var v) ? v.GetString() : null,
                    Found = r.TryGetProperty("found", out var f) && f.GetBoolean(),
                },
                "set" => new BatchOpResult { Ok = r.TryGetProperty("ok", out var ok) && ok.GetBoolean() },
                "del" => new BatchOpResult { Ok = r.TryGetProperty("deleted", out var d) && d.GetInt64() > 0 },
                "exists" => new BatchOpResult { Exists = r.TryGetProperty("exists", out var ex) && ex.GetBoolean() },
                "ttl" => new BatchOpResult
                {
                    TtlSeconds = r.TryGetProperty("ttl_seconds", out var ts) ? ts.GetInt64() : -2,
                },
                _ => new BatchOpResult(),
            });
        }
        return results;
    }

    private async Task<IReadOnlyList<BatchOpResult>> BatchViaPipelineAsync(
        List<BatchOp> ops, CancellationToken _)
    {
        var batch = _db.CreateBatch();
        var tasks = new List<Task>();
        var getResults  = new List<(int idx, Task<RedisValue>)>();
        var setResults  = new List<(int idx, Task<bool>)>();
        var delResults  = new List<(int idx, Task<long>)>();
        var exResults   = new List<(int idx, Task<bool>)>();
        var ttlResults  = new List<(int idx, Task<TimeSpan?>)>();

        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            switch (op.Op)
            {
                case "get":
                    var gt = batch.StringGetAsync(op.Key); getResults.Add((i, gt)); tasks.Add(gt); break;
                case "set":
                    var st = batch.StringSetAsync(op.Key, op.Value, op.Ttl.HasValue ? TimeSpan.FromSeconds(op.Ttl.Value) : null);
                    setResults.Add((i, st)); tasks.Add(st); break;
                case "del":
                    var dt = batch.KeyDeleteAsync(new RedisKey[] { op.Key }); delResults.Add((i, dt)); tasks.Add(dt); break;
                case "exists":
                    var et = batch.KeyExistsAsync(op.Key); exResults.Add((i, et)); tasks.Add(et); break;
                case "ttl":
                    var tt = batch.KeyTimeToLiveAsync(op.Key); ttlResults.Add((i, tt)); tasks.Add(tt); break;
            }
        }
        batch.Execute();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        var output = new BatchOpResult[ops.Count];
        foreach (var (i, t) in getResults)
        {
            var v = t.Result;
            output[i] = new BatchOpResult { Value = v.HasValue ? v.ToString() : null, Found = v.HasValue };
        }
        foreach (var (i, t) in setResults) output[i] = new BatchOpResult { Ok = t.Result };
        foreach (var (i, t) in delResults) output[i] = new BatchOpResult { Ok = t.Result > 0 };
        foreach (var (i, t) in exResults)  output[i] = new BatchOpResult { Exists = t.Result };
        foreach (var (i, t) in ttlResults)
        {
            var ts = t.Result;
            output[i] = new BatchOpResult { TtlSeconds = ts.HasValue ? (long)ts.Value.TotalSeconds : -2 };
        }
        return output;
    }

    // ── Streaming cache ───────────────────────────────────────────────────────

    /// <summary>
    /// Cache a streaming response chunk-by-chunk via Redis <c>RPUSH</c>.
    /// Replay with <see cref="StreamGetAsync"/>.
    /// </summary>
    /// <example>
    /// <code>
    /// await cache.StreamSetAsync("chat:42", TokenChunks(stream), ttl: TimeSpan.FromHours(1));
    /// </code>
    /// </example>
    public async Task StreamSetAsync(string key, IAsyncEnumerable<string> chunks, TimeSpan? ttl = null)
    {
        var listKey = $"cachly:stream:{key}";
        await _db.KeyDeleteAsync(listKey).ConfigureAwait(false);
        await foreach (var chunk in chunks)
            await _db.ListRightPushAsync(listKey, chunk).ConfigureAwait(false);
        if (ttl.HasValue)
            await _db.KeyExpireAsync(listKey, ttl.Value).ConfigureAwait(false);
    }

    /// <summary>
    /// Retrieve a cached stream as an <see cref="IAsyncEnumerable{T}"/>.
    /// Returns <c>null</c> on cache miss (key absent or empty list).
    /// </summary>
    /// <example>
    /// <code>
    /// var cached = await cache.StreamGetAsync("chat:42");
    /// if (cached != null)
    ///     await foreach (var chunk in cached) response.Write(chunk);
    /// </code>
    /// </example>
    public async Task<IAsyncEnumerable<string>?> StreamGetAsync(string key, int replayDelayMs = 0)
    {
        var listKey = $"cachly:stream:{key}";
        var length = await _db.ListLengthAsync(listKey).ConfigureAwait(false);
        if (length == 0) return null;
        return StreamReplay(listKey, length, replayDelayMs);
    }

    private async IAsyncEnumerable<string> StreamReplay(string listKey, long length, int replayDelayMs)
    {
        for (long i = 0; i < length; i++)
        {
            var val = await _db.ListGetByIndexAsync(listKey, i).ConfigureAwait(false);
            if (!val.HasValue) yield break;
            yield return val.ToString();
            if (replayDelayMs > 0)
                await Task.Delay(replayDelayMs).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await _mux.CloseAsync().ConfigureAwait(false);

    // ── HTTP helper ───────────────────────────────────────────────────────────

    private async Task<JsonDocument?> HttpAsync(HttpMethod method, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body != null) req.Content = JsonContent.Create(body);
        var resp = await _sharedHttp.SendAsync(req).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new CachlyException($"cachly API {method} {url} → {(int)resp.StatusCode}: {text}");
        return text.Length > 0 ? JsonDocument.Parse(text) : null;
    }

    // ── Tag-based invalidation ────────────────────────────────────────────────

    /// <summary>Associate a cache key with tags. <c>POST /v1/cache/:token/tags</c></summary>
    public async Task<TagsResult> SetTagsAsync(string key, IEnumerable<string> tags)
    {
        if (_batchUrl is null) throw new CachlyException("batchUrl is required for SetTagsAsync");
        using var doc = await HttpAsync(HttpMethod.Post, $"{_batchUrl}/tags",
            new { key, tags }).ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        return new TagsResult(
            Key:  root.TryGetProperty("key",  out var k) ? k.GetString() ?? key : key,
            Tags: root.TryGetProperty("tags", out var t)
                  ? t.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                  : new List<string>(),
            Ok:   !root.TryGetProperty("ok", out var ok) || ok.GetBoolean());
    }

    /// <summary>Delete all keys with given tag. <c>POST /v1/cache/:token/invalidate</c></summary>
    public async Task<InvalidateTagResult> InvalidateTagAsync(string tag)
    {
        if (_batchUrl is null) throw new CachlyException("batchUrl is required for InvalidateTagAsync");
        using var doc = await HttpAsync(HttpMethod.Post, $"{_batchUrl}/invalidate",
            new { tag }).ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        return new InvalidateTagResult(
            Tag:        root.TryGetProperty("tag",          out var t)  ? t.GetString() ?? tag : tag,
            KeysDeleted:root.TryGetProperty("keys_deleted", out var kd) ? kd.GetInt32() : 0,
            Keys:       root.TryGetProperty("keys",         out var ks)
                        ? ks.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                        : new List<string>(),
            DurationMs: root.TryGetProperty("duration_ms",  out var d)  ? d.GetInt64() : 0);
    }

    /// <summary>Get tags for a key. <c>GET /v1/cache/:token/tags/:key</c></summary>
    public async Task<TagsResult> GetTagsAsync(string key)
    {
        if (_batchUrl is null) throw new CachlyException("batchUrl is required for GetTagsAsync");
        using var doc = await HttpAsync(HttpMethod.Get,
            $"{_batchUrl}/tags/{Uri.EscapeDataString(key)}").ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        return new TagsResult(
            Key:  root.TryGetProperty("key",  out var k) ? k.GetString() ?? key : key,
            Tags: root.TryGetProperty("tags", out var t)
                  ? t.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                  : new List<string>());
    }

    /// <summary>Remove all tag associations for a key. <c>DELETE /v1/cache/:token/tags/:key</c></summary>
    public async Task DeleteTagsAsync(string key)
    {
        if (_batchUrl is null) throw new CachlyException("batchUrl is required for DeleteTagsAsync");
        await HttpAsync(HttpMethod.Delete, $"{_batchUrl}/tags/{Uri.EscapeDataString(key)}")
            .ConfigureAwait(false);
    }

    // ── Stale-While-Revalidate (SWR) ─────────────────────────────────────────

    /// <summary>Register a key for SWR. <c>POST /v1/cache/:token/swr/register</c></summary>
    public async Task SwrRegisterAsync(
        string key, long ttlSeconds, long staleWindowSeconds, string? fetcherHint = null)
    {
        if (_batchUrl is null) throw new CachlyException("batchUrl is required for SwrRegisterAsync");
        await HttpAsync(HttpMethod.Post, $"{_batchUrl}/swr/register",
            new { key, ttl_seconds = ttlSeconds, stale_window_seconds = staleWindowSeconds,
                  fetcher_hint = fetcherHint }).ConfigureAwait(false);
    }

    /// <summary>Query stale keys. <c>POST /v1/cache/:token/swr/check</c></summary>
    public async Task<SwrCheckResult> SwrCheckAsync()
    {
        if (_batchUrl is null) throw new CachlyException("batchUrl is required for SwrCheckAsync");
        using var doc = await HttpAsync(HttpMethod.Post, $"{_batchUrl}/swr/check", new { })
            .ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        var staleKeys = root.TryGetProperty("stale_keys", out var sk)
            ? sk.EnumerateArray().Select(k => new SwrEntry(
                Key:         k.TryGetProperty("key",          out var key) ? key.GetString() ?? "" : "",
                FetcherHint: k.TryGetProperty("fetcher_hint", out var fh)  ? fh.GetString() : null,
                StaleFor:    k.TryGetProperty("stale_for",    out var sf)  ? sf.GetString() : null,
                RefreshAt:   k.TryGetProperty("refresh_at",   out var ra)  ? ra.GetString() : null))
              .ToList()
            : new List<SwrEntry>();
        return new SwrCheckResult(
            StaleKeys: staleKeys,
            Count:     root.TryGetProperty("count",      out var c)  ? c.GetInt32() : staleKeys.Count,
            CheckedAt: root.TryGetProperty("checked_at", out var ca) ? ca.GetString() ?? "" : "");
    }

    /// <summary>Remove a key from the SWR registry. <c>DELETE /v1/cache/:token/swr/:key</c></summary>
    public async Task SwrRemoveAsync(string key)
    {
        if (_batchUrl is null) throw new CachlyException("batchUrl is required for SwrRemoveAsync");
        await HttpAsync(HttpMethod.Delete, $"{_batchUrl}/swr/{Uri.EscapeDataString(key)}")
            .ConfigureAwait(false);
    }

    // ── Bulk Warmup ───────────────────────────────────────────────────────────

    /// <summary>Bulk-warm the KV cache. <c>POST /v1/cache/:token/warm</c></summary>
    public async Task<BulkWarmupResult> BulkWarmupAsync(IEnumerable<BulkWarmupEntry> entries)
    {
        if (_batchUrl is null) throw new CachlyException("batchUrl is required for BulkWarmupAsync");
        using var doc = await HttpAsync(HttpMethod.Post, $"{_batchUrl}/warm",
            new { entries }).ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        return new BulkWarmupResult(
            Warmed:     root.TryGetProperty("warmed",      out var w) ? w.GetInt32() : 0,
            Skipped:    root.TryGetProperty("skipped",     out var s) ? s.GetInt32() : 0,
            DurationMs: root.TryGetProperty("duration_ms", out var d) ? d.GetInt64() : 0);
    }

    // ── LLM Proxy Stats ───────────────────────────────────────────────────────

    /// <summary>Return LLM proxy statistics. <c>GET /v1/llm-proxy/:token/stats</c></summary>
    public async Task<LlmProxyStatsResult> LlmProxyStatsAsync()
    {
        if (_llmProxyUrl is null) throw new CachlyException("llmProxyUrl is required for LlmProxyStatsAsync");
        using var doc = await HttpAsync(HttpMethod.Get, $"{_llmProxyUrl}/stats").ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        return new LlmProxyStatsResult(
            TotalRequests:        root.TryGetProperty("total_requests",          out var tr)  ? tr.GetInt64()  : 0,
            CacheHits:            root.TryGetProperty("cache_hits",              out var ch)  ? ch.GetInt64()  : 0,
            CacheMisses:          root.TryGetProperty("cache_misses",            out var cm)  ? cm.GetInt64()  : 0,
            EstimatedSavedUsd:    root.TryGetProperty("estimated_saved_usd",     out var esu) ? esu.GetDouble(): 0.0,
            AvgLatencyMsCached:   root.TryGetProperty("avg_latency_ms_cached",   out var alc) ? alc.GetInt64() : 0,
            AvgLatencyMsUncached: root.TryGetProperty("avg_latency_ms_uncached", out var alu) ? alu.GetInt64() : 0);
    }
}

// ── PubSubClient ──────────────────────────────────────────────────────────────

/// <summary>
/// Pub/Sub client for cachly.dev.
/// Obtain via <see cref="CachlyClient.PubSub"/> (requires <c>pubsubUrl</c>).
/// </summary>
public sealed class PubSubClient
{
    private readonly string _pubsubUrl;
    private readonly HttpClient _http;

    internal PubSubClient(string pubsubUrl, HttpClient http)
    {
        _pubsubUrl = pubsubUrl;
        _http = http;
    }

    private async Task<JsonDocument?> HttpAsync(HttpMethod method, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body != null) req.Content = JsonContent.Create(body);
        var resp = await _http.SendAsync(req).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new CachlyException($"cachly pubsub {method} {url} → {(int)resp.StatusCode}");
        return text.Length > 0 ? JsonDocument.Parse(text) : null;
    }

    /// <summary>Publish a message. <c>POST /v1/pubsub/:token/publish</c></summary>
    public async Task<JsonDocument?> PublishAsync(string channel, string message)
        => await HttpAsync(HttpMethod.Post, $"{_pubsubUrl}/publish",
            new { channel, message }).ConfigureAwait(false);

    /// <summary>
    /// Subscribe to channels via SSE – yields <see cref="PubSubMessage"/> items.
    /// <c>POST /v1/pubsub/:token/subscribe</c>
    /// </summary>
    public async IAsyncEnumerable<PubSubMessage> SubscribeAsync(
        IEnumerable<string> channels,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_pubsubUrl}/subscribe");
        req.Content = JsonContent.Create(new { channels });
        req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        while (!reader.EndOfStream && !cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line["data:".Length..].Trim();
            if (data.Length == 0 || data == "{}") continue;
            PubSubMessage? msg = null;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                msg = new PubSubMessage(
                    Channel: root.TryGetProperty("channel", out var ch) ? ch.GetString() ?? "" : "",
                    Message: root.TryGetProperty("message", out var ms) ? ms.GetString() ?? "" : "",
                    At:      root.TryGetProperty("at",      out var at) ? at.GetString() ?? "" : "");
            }
            catch { /* skip malformed lines */ }
            if (msg is not null) yield return msg;
        }
    }

    /// <summary>List active channels. <c>GET /v1/pubsub/:token/channels</c></summary>
    public Task<JsonDocument?> ChannelsAsync()
        => HttpAsync(HttpMethod.Get, $"{_pubsubUrl}/channels");

    /// <summary>Pub/Sub statistics. <c>GET /v1/pubsub/:token/stats</c></summary>
    public Task<JsonDocument?> StatsAsync()
        => HttpAsync(HttpMethod.Get, $"{_pubsubUrl}/stats");
}

// ── WorkflowClient ────────────────────────────────────────────────────────────

/// <summary>
/// Agent-workflow checkpoint client for cachly.dev.
/// Obtain via <see cref="CachlyClient.Workflow"/> (requires <c>workflowUrl</c>).
/// </summary>
public sealed class WorkflowClient
{
    private readonly string _workflowUrl;
    private readonly HttpClient _http;

    internal WorkflowClient(string workflowUrl, HttpClient http)
    {
        _workflowUrl = workflowUrl;
        _http = http;
    }

    private async Task<JsonDocument?> HttpAsync(HttpMethod method, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body != null) req.Content = JsonContent.Create(body);
        var resp = await _http.SendAsync(req).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new CachlyException($"cachly workflow {method} {url} → {(int)resp.StatusCode}");
        return text.Length > 0 ? JsonDocument.Parse(text) : null;
    }

    private static WorkflowCheckpoint ToCheckpoint(JsonElement el) => new(
        Id:        el.TryGetProperty("id",          out var id)  ? id.GetString()  ?? "" : "",
        RunId:     el.TryGetProperty("run_id",       out var rid) ? rid.GetString() ?? "" : "",
        StepIndex: el.TryGetProperty("step_index",   out var si)  ? si.GetInt32()       : 0,
        StepName:  el.TryGetProperty("step_name",    out var sn)  ? sn.GetString()  ?? "" : "",
        AgentName: el.TryGetProperty("agent_name",   out var an)  ? an.GetString()  ?? "" : "",
        Status:    el.TryGetProperty("status",       out var st)  ? st.GetString()  ?? "" : "",
        State:     el.TryGetProperty("state",        out var sta) ? sta.GetString()       : null,
        Output:    el.TryGetProperty("output",       out var out_) ? out_.GetString()     : null,
        DurationMs: el.TryGetProperty("duration_ms", out var dm)  ? dm.GetInt64()         : null,
        CreatedAt: el.TryGetProperty("created_at",   out var ca)  ? ca.GetString()        : null);

    private static WorkflowRun ToRun(JsonElement el)
    {
        var cps = el.TryGetProperty("checkpoints", out var cpEl)
            ? cpEl.EnumerateArray().Select(ToCheckpoint).ToList()
            : new List<WorkflowCheckpoint>();
        return new WorkflowRun(
            RunId:        el.TryGetProperty("run_id",        out var rid) ? rid.GetString() ?? "" : "",
            Steps:        el.TryGetProperty("steps",         out var s)   ? s.GetInt32()         : cps.Count,
            LatestStatus: el.TryGetProperty("latest_status", out var ls)  ? ls.GetString()  ?? "" : "",
            Checkpoints:  cps);
    }

    /// <summary>Save a checkpoint. <c>POST /v1/workflow/:token/checkpoints</c></summary>
    public async Task<WorkflowCheckpoint> SaveCheckpointAsync(
        string runId, int stepIndex, string stepName, string agentName, string status,
        string? state = null, string? output = null, long? durationMs = null)
    {
        using var doc = await HttpAsync(HttpMethod.Post, $"{_workflowUrl}/checkpoints",
            new { run_id = runId, step_index = stepIndex, step_name = stepName,
                  agent_name = agentName, status, state, output, duration_ms = durationMs })
            .ConfigureAwait(false);
        return doc is null ? new WorkflowCheckpoint("","",0,"","","")
                           : ToCheckpoint(doc.RootElement);
    }

    /// <summary>List all workflow runs. <c>GET /v1/workflow/:token/runs</c></summary>
    public async Task<IReadOnlyList<WorkflowRun>> ListRunsAsync()
    {
        using var doc = await HttpAsync(HttpMethod.Get, $"{_workflowUrl}/runs").ConfigureAwait(false);
        if (doc is null) return Array.Empty<WorkflowRun>();
        return doc.RootElement.TryGetProperty("runs", out var runs)
            ? runs.EnumerateArray().Select(ToRun).ToList()
            : Array.Empty<WorkflowRun>();
    }

    /// <summary>Get checkpoints for a run. <c>GET /v1/workflow/:token/runs/:runId</c></summary>
    public async Task<WorkflowRun> GetRunAsync(string runId)
    {
        using var doc = await HttpAsync(HttpMethod.Get,
            $"{_workflowUrl}/runs/{Uri.EscapeDataString(runId)}").ConfigureAwait(false);
        return doc is null
            ? new WorkflowRun(runId, 0, "")
            : ToRun(doc.RootElement);
    }

    /// <summary>Get the latest checkpoint. <c>GET /v1/workflow/:token/runs/:runId/latest</c></summary>
    public async Task<WorkflowCheckpoint> LatestCheckpointAsync(string runId)
    {
        using var doc = await HttpAsync(HttpMethod.Get,
            $"{_workflowUrl}/runs/{Uri.EscapeDataString(runId)}/latest").ConfigureAwait(false);
        return doc is null
            ? new WorkflowCheckpoint("", runId, 0, "", "", "")
            : ToCheckpoint(doc.RootElement);
    }

    /// <summary>Delete a workflow run. <c>DELETE /v1/workflow/:token/runs/:runId</c></summary>
    public Task DeleteRunAsync(string runId)
        => HttpAsync(HttpMethod.Delete, $"{_workflowUrl}/runs/{Uri.EscapeDataString(runId)}");
}

// ── Edge Cache (Feature #5) ──────────────────────────────────────────────────

/// <summary>Edge cache configuration for an instance.</summary>
public sealed record EdgeCacheConfig(
    string Id, string InstanceId, bool Enabled, int EdgeTtl, string WorkerUrl,
    string CloudflareZoneId, bool PurgeOnWrite, bool CacheSearchResults,
    long TotalHits, long TotalMisses, double HitRate);

/// <summary>Fields to update in edge cache configuration.</summary>
public sealed record EdgeCacheConfigUpdate(
    bool? Enabled = null, int? EdgeTtl = null, string? WorkerUrl = null,
    string? CloudflareZoneId = null, bool? PurgeOnWrite = null, bool? CacheSearchResults = null);

/// <summary>Specifies what to purge from the edge cache.</summary>
public sealed record EdgePurgeOptions(
    IReadOnlyList<string>? Namespaces = null, IReadOnlyList<string>? Urls = null);

/// <summary>Result of an edge cache purge operation.</summary>
public sealed record EdgePurgeResult(int Purged, IReadOnlyList<string> Urls);

/// <summary>Edge cache hit/miss statistics.</summary>
public sealed record EdgeCacheStats(
    bool Enabled, string WorkerUrl, int EdgeTtl, long TotalHits, long TotalMisses, double HitRate);

/// <summary>
/// Client for managing Cloudflare Edge Cache.
/// Obtain via <see cref="CachlyClient.Edge"/> (requires <c>edgeApiUrl</c>).
/// </summary>
public sealed class EdgeCacheClient
{
    private readonly string _edgeUrl;
    private readonly HttpClient _http;

    internal EdgeCacheClient(string edgeUrl, HttpClient http)
    {
        _edgeUrl = edgeUrl;
        _http = http;
    }

    private async Task<JsonDocument?> HttpAsync(HttpMethod method, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body != null) req.Content = JsonContent.Create(body);
        var resp = await _http.SendAsync(req).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new CachlyException($"cachly edge {method} {url} → {(int)resp.StatusCode}");
        return text.Length > 0 ? JsonDocument.Parse(text) : null;
    }

    /// <summary>Get the current edge cache configuration. <c>GET /config</c></summary>
    public async Task<EdgeCacheConfig> GetConfigAsync()
    {
        using var doc = await HttpAsync(HttpMethod.Get, $"{_edgeUrl}/config").ConfigureAwait(false);
        var el = doc?.RootElement ?? default;
        return new EdgeCacheConfig(
            Id:                 el.TryGetProperty("id",                  out var id)  ? id.GetString()  ?? "" : "",
            InstanceId:         el.TryGetProperty("instance_id",         out var iid) ? iid.GetString() ?? "" : "",
            Enabled:            el.TryGetProperty("enabled",             out var en)  && en.GetBoolean(),
            EdgeTtl:            el.TryGetProperty("edge_ttl",            out var ttl) ? ttl.GetInt32()        : 0,
            WorkerUrl:          el.TryGetProperty("worker_url",          out var wu)  ? wu.GetString()  ?? "" : "",
            CloudflareZoneId:   el.TryGetProperty("cloudflare_zone_id",  out var cz)  ? cz.GetString() ?? ""  : "",
            PurgeOnWrite:       el.TryGetProperty("purge_on_write",      out var pow) && pow.GetBoolean(),
            CacheSearchResults: el.TryGetProperty("cache_search_results",out var csr) && csr.GetBoolean(),
            TotalHits:          el.TryGetProperty("total_hits",          out var th)  ? th.GetInt64()         : 0,
            TotalMisses:        el.TryGetProperty("total_misses",        out var tm)  ? tm.GetInt64()         : 0,
            HitRate:            el.TryGetProperty("hit_rate",            out var hr)  ? hr.GetDouble()        : 0);
    }

    /// <summary>Update edge cache configuration. <c>PUT /config</c></summary>
    public async Task<EdgeCacheConfig> SetConfigAsync(EdgeCacheConfigUpdate update)
    {
        var body = new Dictionary<string, object?>();
        if (update.Enabled.HasValue)            body["enabled"]              = update.Enabled.Value;
        if (update.EdgeTtl.HasValue)            body["edge_ttl"]             = update.EdgeTtl.Value;
        if (update.WorkerUrl != null)           body["worker_url"]           = update.WorkerUrl;
        if (update.CloudflareZoneId != null)    body["cloudflare_zone_id"]   = update.CloudflareZoneId;
        if (update.PurgeOnWrite.HasValue)       body["purge_on_write"]       = update.PurgeOnWrite.Value;
        if (update.CacheSearchResults.HasValue) body["cache_search_results"] = update.CacheSearchResults.Value;

        using var doc = await HttpAsync(HttpMethod.Put, $"{_edgeUrl}/config", body).ConfigureAwait(false);
        var el = doc?.RootElement ?? default;
        return new EdgeCacheConfig(
            Id:                 el.TryGetProperty("id",                  out var id)  ? id.GetString()  ?? "" : "",
            InstanceId:         el.TryGetProperty("instance_id",         out var iid) ? iid.GetString() ?? "" : "",
            Enabled:            el.TryGetProperty("enabled",             out var en)  && en.GetBoolean(),
            EdgeTtl:            el.TryGetProperty("edge_ttl",            out var ttl) ? ttl.GetInt32()        : 0,
            WorkerUrl:          el.TryGetProperty("worker_url",          out var wu)  ? wu.GetString()  ?? "" : "",
            CloudflareZoneId:   el.TryGetProperty("cloudflare_zone_id",  out var cz)  ? cz.GetString() ?? ""  : "",
            PurgeOnWrite:       el.TryGetProperty("purge_on_write",      out var pow) && pow.GetBoolean(),
            CacheSearchResults: el.TryGetProperty("cache_search_results",out var csr) && csr.GetBoolean(),
            TotalHits:          el.TryGetProperty("total_hits",          out var th)  ? th.GetInt64()         : 0,
            TotalMisses:        el.TryGetProperty("total_misses",        out var tm)  ? tm.GetInt64()         : 0,
            HitRate:            el.TryGetProperty("hit_rate",            out var hr)  ? hr.GetDouble()        : 0);
    }

    /// <summary>Delete edge cache configuration. <c>DELETE /config</c></summary>
    public Task DeleteConfigAsync()
        => HttpAsync(HttpMethod.Delete, $"{_edgeUrl}/config");

    /// <summary>
    /// Purge cached entries from Cloudflare CDN.
    /// Pass null to purge all, or specify namespaces/URLs to purge selectively.
    /// <c>POST /purge</c>
    /// </summary>
    public async Task<EdgePurgeResult> PurgeAsync(EdgePurgeOptions? options = null)
    {
        var body = new Dictionary<string, object?>();
        if (options?.Namespaces != null) body["namespaces"] = options.Namespaces;
        if (options?.Urls != null)       body["urls"]       = options.Urls;

        using var doc = await HttpAsync(HttpMethod.Post, $"{_edgeUrl}/purge", body).ConfigureAwait(false);
        var el = doc?.RootElement ?? default;
        var urls = el.TryGetProperty("urls", out var u)
            ? u.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
            : new List<string>();
        return new EdgePurgeResult(
            Purged: el.TryGetProperty("purged", out var p) ? p.GetInt32() : 0,
            Urls: urls);
    }

    /// <summary>Get edge cache statistics. <c>GET /stats</c></summary>
    public async Task<EdgeCacheStats> StatsAsync()
    {
        using var doc = await HttpAsync(HttpMethod.Get, $"{_edgeUrl}/stats").ConfigureAwait(false);
        var el = doc?.RootElement ?? default;
        return new EdgeCacheStats(
            Enabled:     el.TryGetProperty("enabled",      out var en)  && en.GetBoolean(),
            WorkerUrl:   el.TryGetProperty("worker_url",   out var wu)  ? wu.GetString()  ?? "" : "",
            EdgeTtl:     el.TryGetProperty("edge_ttl",     out var ttl) ? ttl.GetInt32()        : 0,
            TotalHits:   el.TryGetProperty("total_hits",   out var th)  ? th.GetInt64()         : 0,
            TotalMisses: el.TryGetProperty("total_misses", out var tm)  ? tm.GetInt64()         : 0,
            HitRate:     el.TryGetProperty("hit_rate",     out var hr)  ? hr.GetDouble()        : 0);
    }
}

