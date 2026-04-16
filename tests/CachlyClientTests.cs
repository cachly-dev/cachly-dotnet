// ── NOTE ──────────────────────────────────────────────────────────────────────
// Tests are split into two classes:
//   1. CosineSimilarityTests  – pure math, no Redis dependency
//   2. SemanticCacheTests     – uses Moq<IDatabase> (only sets up used methods)
// CachlyClient integration tests require a live Redis / testcontainer and are
// left for a future CI stage.
// ─────────────────────────────────────────────────────────────────────────────
using System.Text.Json;
using Cachly;
using Moq;
using StackExchange.Redis;
using Xunit;

namespace Cachly.Tests;

// ── Reflection helpers ────────────────────────────────────────────────────────

file static class Reflect
{
    public static TResult? InvokeStatic<T, TResult>(string method, params object[] args)
    {
        var m = typeof(T).GetMethod(
            method,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new MissingMethodException(typeof(T).Name, method);
        return (TResult?)m.Invoke(null, args);
    }

    public static T Construct<T>(params object[] args)
    {
        var ctor = typeof(T).GetConstructors(
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)[0];
        return (T)ctor.Invoke(args);
    }
}

// ── CosineSimilarity ──────────────────────────────────────────────────────────

public class CosineSimilarityTests
{
    private static double Cosine(double[] a, double[] b) =>
        Reflect.InvokeStatic<SemanticCache, double>("CosineSimilarity", a, b);

    [Fact] public void IdenticalVectors_ReturnsOne()
        => Assert.Equal(1.0, Cosine([1.0, 2.0, 3.0], [1.0, 2.0, 3.0]), precision: 9);

    [Fact] public void OrthogonalVectors_ReturnsZero()
        => Assert.Equal(0.0, Cosine([1.0, 0.0], [0.0, 1.0]), precision: 9);

    [Fact] public void ZeroVector_ReturnsZero()
        => Assert.Equal(0.0, Cosine([0.0, 0.0], [1.0, 2.0]));

    [Fact] public void OppositeVectors_ReturnsNegativeOne()
        => Assert.Equal(-1.0, Cosine([1.0, 0.0], [-1.0, 0.0]), precision: 9);

    [Fact] public void SimilarVectors_HighSimilarity()
        => Assert.True(Cosine([0.9, 0.1, 0.0], [0.85, 0.15, 0.0]) > 0.99);
}

// ── SemanticCacheTests ────────────────────────────────────────────────────────

public class SemanticCacheTests
{
    private static readonly double[] VecA = [1.0, 0.0, 0.0];
    private static readonly double[] VecB = [0.0, 1.0, 0.0]; // orthogonal to A → sim=0

    private static string Entry(double[] emb, string val) =>
        JsonSerializer.Serialize(new { embedding = emb, value = val, prompt = "q" });

    /// <summary>Build a MockBehavior.Loose IDatabase with only the methods SemanticCache uses.</summary>
    private static Mock<IDatabase> MockDb(IReadOnlyDictionary<string, string>? store = null)
    {
        store ??= new Dictionary<string, string>();
        var mock = new Mock<IDatabase>(MockBehavior.Loose);

        // KEYS ns:* → matching keys
        var keys = store.Keys
            .Where(k => k.StartsWith("cachly:sem:"))
            .Select(k => (RedisValue)k).ToArray();
        mock.Setup(d => d.ExecuteAsync("KEYS", It.IsAny<ICollection<object>>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(RedisResult.Create(keys));

        // GET per key
        foreach (var (k, v) in store)
            mock.Setup(d => d.StringGetAsync((RedisKey)k, It.IsAny<CommandFlags>()))
                .ReturnsAsync((RedisValue)v);

        // SET (cache-miss store)
        mock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(), It.IsAny<RedisValue>(),
                It.IsAny<TimeSpan?>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);

        // DEL (flush)
        mock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey[] ks, CommandFlags _) => (long)ks.Length);

        return mock;
    }

    private static SemanticCache Sem(Mock<IDatabase> db) =>
        Reflect.Construct<SemanticCache>(db.Object);

    [Fact]
    public async Task Miss_CallsFnAndStoresResult()
    {
        var db = MockDb(); var called = 0;
        var r  = await Sem(db).GetOrSetAsync<string>("q",
            fn: () => { called++; return Task.FromResult("answer"); },
            embedFn: _ => Task.FromResult(VecA));

        Assert.False(r.Hit);
        Assert.Equal("answer", r.Value);
        Assert.Null(r.Similarity);
        Assert.Equal(1, called);
        db.Verify(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(),
            It.IsAny<TimeSpan?>(), It.IsAny<When>(), It.IsAny<CommandFlags>()), Times.Once);
    }

    [Fact]
    public async Task Hit_ReturnsCachedValueWithoutCallingFn()
    {
        var db = MockDb(new Dictionary<string, string>
            { ["cachly:sem:abc"] = Entry(VecA, "cached") });
        var called = 0;
        var r = await Sem(db).GetOrSetAsync<string>("q",
            fn: () => { called++; return Task.FromResult("fresh"); },
            embedFn: _ => Task.FromResult(VecA),  // identical → sim = 1.0
            options: new SemanticOptions { SimilarityThreshold = 0.9 });

        Assert.True(r.Hit);
        Assert.Equal("cached", r.Value);
        Assert.True(r.Similarity > 0.99);
        Assert.Equal(0, called);
        db.Verify(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(),
            It.IsAny<TimeSpan?>(), It.IsAny<When>(), It.IsAny<CommandFlags>()), Times.Never);
    }

    [Fact]
    public async Task BelowThreshold_TriggersMiss()
    {
        var db = MockDb(new Dictionary<string, string>
            { ["cachly:sem:old"] = Entry(VecA, "old") });
        var r = await Sem(db).GetOrSetAsync<string>("different",
            fn: () => Task.FromResult("new"),
            embedFn: _ => Task.FromResult(VecB),  // orthogonal → sim = 0.0
            options: new SemanticOptions { SimilarityThreshold = 0.9 });

        Assert.False(r.Hit);
        Assert.Equal("new", r.Value);
    }

    [Fact]
    public async Task WithTtl_PassesExpiryToSetAsync()
    {
        var db = MockDb();
        await Sem(db).GetOrSetAsync<string>("q",
            fn: () => Task.FromResult("v"),
            embedFn: _ => Task.FromResult(VecA),
            options: new SemanticOptions { Ttl = TimeSpan.FromHours(1) });

        db.Verify(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(),
            TimeSpan.FromHours(1), It.IsAny<When>(), It.IsAny<CommandFlags>()), Times.Once);
    }

    [Fact]
    public async Task Flush_DeletesAllNamespaceKeys()
    {
        var db = MockDb(new Dictionary<string, string>
            { ["cachly:sem:x"] = "{}", ["cachly:sem:y"] = "{}" });
        Assert.Equal(2, await Sem(db).FlushAsync());
    }

    [Fact]
    public async Task Flush_EmptyNamespace_ReturnsZero()
        => Assert.Equal(0, await Sem(MockDb()).FlushAsync());

    [Fact]
    public async Task Size_ReturnsEntryCount()
    {
        var db = MockDb(new Dictionary<string, string>
            { ["cachly:sem:1"] = "{}", ["cachly:sem:2"] = "{}", ["cachly:sem:3"] = "{}" });
        Assert.Equal(3, await Sem(db).SizeAsync());
    }
}

