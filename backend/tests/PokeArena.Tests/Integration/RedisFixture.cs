using StackExchange.Redis;

namespace PokeArena.Tests.Integration;

[CollectionDefinition("matchmaking-cache-integration")]
public sealed class MatchmakingCacheCollection : ICollectionFixture<CatalogFixture>, ICollectionFixture<RedisFixture>;

// Las pruebas usan Redis y PostgreSQL desechables; no acceden al catálogo del desarrollador.
public sealed class RedisFixture : IAsyncLifetime
{
    private readonly string container = "pokearena-cache-tests-" + Guid.NewGuid().ToString("N");
    private ConnectionMultiplexer? connection;
    public string ConnectionString { get; private set; } = "";
    public IDatabase Database => connection!.GetDatabase();

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("POKEARENA_INTEGRATION_TESTS") != "1") return;
        try
        {
            await CatalogFixture.Docker("run", "--detach", "--rm", "--name", container,
                "--publish", "127.0.0.1::6379", "redis:8-alpine", "redis-server",
                "--maxmemory", "64mb", "--maxmemory-policy", "allkeys-lru", "--save", "", "--appendonly", "no");
            var port = (await CatalogFixture.Docker("port", container, "6379/tcp")).Trim().Split(':')[^1];
            ConnectionString = $"127.0.0.1:{port},abortConnect=false";
            connection = await ConnectionMultiplexer.ConnectAsync(ConnectionString);
            await Database.PingAsync();
        }
        catch { await DisposeAsync(); throw; }
    }

    public Task PauseAsync() => CatalogFixture.Docker("pause", container);
    public Task ResumeAsync() => CatalogFixture.Docker("unpause", container);

    public async Task DisposeAsync()
    {
        if (connection is not null) await connection.DisposeAsync();
        if (Environment.GetEnvironmentVariable("POKEARENA_INTEGRATION_TESTS") == "1")
            await CatalogFixture.Docker("rm", "--force", container);
    }
}
