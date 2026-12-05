using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PokeArena.Application.Matchmaking;
using StackExchange.Redis;

namespace PokeArena.Infrastructure.Matchmaking;

// Redis guarda opciones de presentación; PostgreSQL conserva la autoridad del juego.
public sealed class RedisMatchmakingDeckCache : IAsyncDisposable
{
    private static readonly Meter Meter = new(MatchmakingCacheOptions.MeterName);
    private static readonly Counter<long> Events = Meter.CreateCounter<long>("matchmaking.cache.events");
    private static readonly Histogram<double> LoadTime = Meter.CreateHistogram<double>("matchmaking.cache.database_load", "ms");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    // Leer valor y versión juntos evita mezclar datos de dos invalidaciones.
    private const string ReadScript = "return {redis.call('GET',KEYS[1]),redis.call('GET',KEYS[2]) or ''}";
    // Una lectura iniciada antes de guardar un mazo no puede repoblar una versión invalidada.
    private const string StoreScript = """
        if (redis.call('GET',KEYS[2]) or '') ~= ARGV[1] then return 0 end
        redis.call('SET',KEYS[1],ARGV[2],'PX',ARGV[3])
        return 1
        """;
    private const string InvalidateScript = """
        redis.call('SET',KEYS[2],ARGV[1],'PX',ARGV[2])
        redis.call('DEL',KEYS[1])
        return 1
        """;
    private readonly MatchmakingCacheOptions options;
    private readonly ILogger<RedisMatchmakingDeckCache> logger;
    private readonly Lazy<Task<ConnectionMultiplexer>> connection;
    private readonly SemaphoreSlim[] loadLocks;
    private long retryAfterTicks;

    public RedisMatchmakingDeckCache(IOptions<MatchmakingCacheOptions> options, ILogger<RedisMatchmakingDeckCache> logger)
    {
        this.options = options.Value;
        this.logger = logger;
        loadLocks = Enumerable.Range(0, MatchmakingCacheOptions.LoadLockCount).Select(_ => new SemaphoreSlim(1)).ToArray();
        connection = new(() =>
        {
            var config = ConfigurationOptions.Parse(this.options.ConnectionString!);
            config.AbortOnConnectFail = false;
            config.ConnectRetry = 0;
            config.ConnectTimeout = this.options.OperationTimeoutMilliseconds;
            config.AsyncTimeout = this.options.OperationTimeoutMilliseconds;
            config.SyncTimeout = this.options.OperationTimeoutMilliseconds;
            config.BacklogPolicy = BacklogPolicy.FailFast;
            config.IncludeDetailInExceptions = false;
            return ConnectionMultiplexer.ConnectAsync(config);
        });
    }

    public async Task<IReadOnlyList<MatchmakingDeckOption>> GetOrLoadAsync(Guid playerId,
        Func<Task<IReadOnlyList<MatchmakingDeckOption>>> load, CancellationToken token)
    {
        var read = await ReadAsync(playerId, token);
        if (read.Items is not null) { Record("hit"); return read.Items; }
        if (!read.Available) { Record("bypass"); return await LoadAsync(load); }

        // Un número fijo de semáforos agrupa cargas locales sin crecer por cada jugador.
        var gate = loadLocks[(playerId.GetHashCode() & int.MaxValue) % loadLocks.Length];
        await gate.WaitAsync(token);
        try
        {
            read = await ReadAsync(playerId, token);
            if (read.Items is not null) { Record("hit"); return read.Items; }
            Record(read.Available ? "miss" : "bypass");
            var result = await LoadAsync(load);
            if (read.Available) await StoreAsync(playerId, read, result, token);
            return result;
        }
        finally { gate.Release(); }
    }

    public async Task InvalidateAsync(Guid playerId)
    {
        // Se llama después del commit y también si el cliente ya cerró su petición.
        var result = await TryRedisAsync(async db => (long)await db.ScriptEvaluateAsync(InvalidateScript,
            Keys(playerId), [Guid.NewGuid().ToString("N"), options.DeckOptionsTtlSeconds * 2000]), CancellationToken.None);
        if (result.Available) Record("invalidated");
    }

    private async Task<CacheRead> ReadAsync(Guid playerId, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await TryRedisAsync(async db =>
        {
            var values = (RedisResult[])(await db.ScriptEvaluateAsync(ReadScript, Keys(playerId)))!;
            var version = (string?)values[1] ?? "";
            if (values[0].IsNull) return new CacheRead(true, version, null, started);
            var bytes = (byte[]?)values[0];
            // Una entrada corrupta o excesiva se trata como ausencia y se reconstruye.
            if (bytes is null || bytes.Length > options.MaximumPayloadBytes)
                return new CacheRead(true, version, null, started);
            MatchmakingDeckOption[]? items;
            try { items = JsonSerializer.Deserialize<MatchmakingDeckOption[]>(bytes, Json); }
            catch (JsonException) { Record("corrupt"); return new CacheRead(true, version, null, started); }
            if (items is null || items.Any(item => item is null || !Guid.TryParse(item.Id, out _) || item.Name is null))
                return new CacheRead(true, version, null, started);
            return new CacheRead(true, version, items, started);
        }, token);
        return result.Available ? result.Value! : new(false, "", null, started);
    }

    private async Task StoreAsync(Guid playerId, CacheRead read, IReadOnlyList<MatchmakingDeckOption> items, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(items, Json);
        if (bytes.Length > options.MaximumPayloadBytes) { Record("oversized"); return; }
        // El tiempo de consulta no extiende la vigencia de una instantánea antigua.
        var remaining = (long)(options.DeckOptionsTtlSeconds * 1000 - Stopwatch.GetElapsedTime(read.Started).TotalMilliseconds);
        if (remaining <= 0) return;
        var result = await TryRedisAsync(async db => (long)await db.ScriptEvaluateAsync(StoreScript,
            Keys(playerId), [read.Version, bytes, remaining]), token);
        if (result.Available && result.Value == 0) Record("superseded");
    }

    private async Task<(bool Available, T? Value)> TryRedisAsync<T>(Func<IDatabase, Task<T>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!options.Enabled || DateTime.UtcNow.Ticks < Interlocked.Read(ref retryAfterTicks)) return (false, default);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(options.OperationTimeoutMilliseconds);
            var redis = await connection.Value.WaitAsync(budget.Token);
            var result = await operation(redis.GetDatabase()).WaitAsync(budget.Token);
            return (true, result);
        }
        catch (Exception ex) when (ex is RedisException or JsonException or OperationCanceledException && !token.IsCancellationRequested)
        {
            Interlocked.Exchange(ref retryAfterTicks, DateTime.UtcNow.AddSeconds(options.FailureCooldownSeconds).Ticks);
            Record("error");
            // No registra la conexión ni la excepción, que podrían contener credenciales.
            logger.LogWarning("Caché de mazos no disponible ({FailureType}); se consulta PostgreSQL durante {Seconds} segundos.",
                ex.GetType().Name, options.FailureCooldownSeconds);
            return (false, default);
        }
    }

    private RedisKey[] Keys(Guid playerId)
    {
        // Las dos claves comparten slot en Redis Cluster y están aisladas por entorno y jugador.
        var prefix = $"pka:{Uri.EscapeDataString(options.Environment)}:v1:matchmaking:decks:{{{playerId:D}}}";
        return [$"{prefix}:data", $"{prefix}:version"];
    }

    private static async Task<IReadOnlyList<MatchmakingDeckOption>> LoadAsync(Func<Task<IReadOnlyList<MatchmakingDeckOption>>> load)
    {
        var started = Stopwatch.GetTimestamp();
        try { return await load(); }
        finally { LoadTime.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    }

    private static void Record(string outcome) => Events.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    private sealed record CacheRead(bool Available, string Version, MatchmakingDeckOption[]? Items, long Started);

    public async ValueTask DisposeAsync()
    {
        if (connection.IsValueCreated) await (await connection.Value).DisposeAsync();
        foreach (var gate in loadLocks) gate.Dispose();
    }
}
