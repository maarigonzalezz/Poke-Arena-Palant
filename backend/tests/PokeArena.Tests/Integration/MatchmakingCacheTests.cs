using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PokeArena.Application.Decks;
using PokeArena.Application.Matchmaking;
using PokeArena.Infrastructure.Matchmaking;
using PokeArena.Infrastructure.Persistence;

namespace PokeArena.Tests.Integration;

[Collection("matchmaking-cache-integration")]
[Trait("Category", "Integration")]
public sealed class MatchmakingCacheTests(CatalogFixture fixture, RedisFixture redis)
{
    private const string Route = "/api/player/matchmaking";
    private readonly Guid player = Guid.NewGuid();
    private readonly Guid other = Guid.NewGuid();
    private readonly Guid deckId = Guid.NewGuid();
    private static readonly string[] Codes = Enumerable.Range(1, 12).Select(n => $"CACHE-{n}").ToArray();
    private string DataKey => $"pka:Testing:v1:matchmaking:decks:{{{player:D}}}:data";

    private async Task Seed()
    {
        await fixture.Reset();
        await fixture.Execute($"""
            INSERT INTO players(id,identity_provider,provider_subject,cubes,elo)
                VALUES ('{player}','Google','cache-first',8,0),('{other}','Google','cache-second',8,0);
            INSERT INTO cards(code,name,cost,power,card_type,rarity,ability_code)
                SELECT 'CACHE-'||n,'Carta '||n,1,1,'Fuego','Común','HAB-000' FROM generate_series(1,12) n;
            INSERT INTO player_cards(player_id,card_id,copies) SELECT '{player}',id,1 FROM cards;
            INSERT INTO player_decks(id,player_id,name,name_key) VALUES ('{deckId}','{player}','Inicial','INICIAL');
            INSERT INTO player_deck_cards SELECT '{deckId}',id FROM cards;
            """);
    }

    private WebApplicationFactory<Program> Instance(DeckQueries queries, int ttl = 30, int maximumBytes = 65536,
        string environment = "Testing", bool enabled = true) => fixture.ConfiguredInstance(builder =>
    {
        builder.UseEnvironment(environment);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Redis"] = redis.ConnectionString,
            ["Matchmaking:Cache:Enabled"] = enabled.ToString(),
            ["Matchmaking:Cache:DeckOptionsTtlSeconds"] = ttl.ToString(),
            ["Matchmaking:Cache:MaximumPayloadBytes"] = maximumBytes.ToString(),
            ["Matchmaking:Cache:OperationTimeoutMilliseconds"] = "500",
            ["Matchmaking:Cache:FailureCooldownSeconds"] = "1"
        }));
        builder.ConfigureServices(services => services.AddDbContext<PokeArenaDbContext>(options => options.AddInterceptors(queries)));
    });

    private HttpClient Client(WebApplicationFactory<Program> app, Guid? id = null) => fixture.Client("Player", (id ?? player).ToString(), app);
    private static async Task<MatchmakingDeckOption[]> Options(HttpClient client) =>
        (await client.GetFromJsonAsync<MatchmakingDeckOption[]>($"{Route}/decks"))!;

    private static async Task<DeckResult> CreateDeck(HttpClient client, string name)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/player/decks")
        { Content = JsonContent.Create(new { name, cardCodes = Codes }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DeckResult>())!;
    }

    [IntegrationFact]
    public async Task Warm_options_are_shared_between_instances_but_accounts_and_http_responses_are_not_cached()
    {
        await Seed();
        var queriesA = new DeckQueries(); var queriesB = new DeckQueries();
        await using var a = Instance(queriesA); await using var b = Instance(queriesB);
        using var first = Client(a); using var second = Client(b); using var foreign = Client(b, other);
        Assert.Single(await Options(first));
        Assert.Single(await Options(second));
        Assert.Equal(1, queriesA.Count);
        Assert.Equal(0, queriesB.Count);
        Assert.Empty(await Options(foreign));
        using var response = await second.GetAsync($"{Route}/decks");
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var anonymous = fixture.Client(null, instance: b);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{Route}/decks")).StatusCode);
        await fixture.Execute($"UPDATE players SET active=false WHERE id='{player}'");
        Assert.Equal(HttpStatusCode.Forbidden, (await second.GetAsync($"{Route}/decks")).StatusCode);
    }

    [IntegrationFact]
    public async Task Expiration_is_absolute_and_other_environments_cannot_reuse_the_entry()
    {
        await Seed();
        var queries = new DeckQueries();
        await using var app = Instance(queries, ttl: 2); using var client = Client(app);
        Assert.Equal("Inicial", Assert.Single(await Options(client)).Name);
        var before = await redis.Database.KeyTimeToLiveAsync(DataKey);
        await Task.Delay(100);
        await Options(client);
        var after = await redis.Database.KeyTimeToLiveAsync(DataKey);
        Assert.NotNull(before); Assert.NotNull(after);
        Assert.True(before <= TimeSpan.FromSeconds(2) && after < before);
        await fixture.Execute($"UPDATE player_decks SET name='Actualizado',name_key='ACTUALIZADO' WHERE id='{deckId}'");
        var isolatedQueries = new DeckQueries();
        await using var isolated = Instance(isolatedQueries, environment: "CacheIsolation");
        using var separate = Client(isolated);
        Assert.Equal("Actualizado", Assert.Single(await Options(separate)).Name);
        Assert.Equal(1, isolatedQueries.Count);
        await Task.Delay(TimeSpan.FromSeconds(2.1));
        Assert.Equal("Actualizado", Assert.Single(await Options(client)).Name);
        Assert.Equal(2, queries.Count);
    }

    [IntegrationFact]
    public async Task Committed_creation_invalidates_the_selector_in_every_instance()
    {
        await Seed();
        var queries = new DeckQueries();
        await using var a = Instance(new DeckQueries()); await using var b = Instance(queries);
        using var first = Client(a); using var second = Client(b);
        await Options(second);
        var created = await CreateDeck(first, "Nuevo");
        Assert.False(await redis.Database.KeyExistsAsync(DataKey));
        var options = await Options(second);
        Assert.Equal(2, options.Length);
        Assert.Contains(options, option => option.Id == created.Id.ToString());
        Assert.Equal(2, queries.Count);
    }

    [IntegrationFact]
    public async Task An_old_in_flight_load_cannot_restore_data_after_creation_invalidated_it()
    {
        await Seed();
        await using var a = Instance(new DeckQueries()); await using var b = Instance(new DeckQueries());
        using var first = Client(a); using var second = Client(b);
        await using var scope = a.Services.CreateAsyncScope();
        var cache = scope.ServiceProvider.GetRequiredService<RedisMatchmakingDeckCache>();
        var source = scope.ServiceProvider.GetRequiredService<IMatchmakingDeckReader>();
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRead = cache.GetOrLoadAsync(player, async () =>
        {
            var options = await source.ListAsync(player, default);
            loaded.SetResult();
            await resume.Task;
            return options;
        }, default);
        try
        {
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await CreateDeck(second, "Durante lectura");
            Assert.Equal(2, (await Options(second)).Length);
        }
        finally { resume.TrySetResult(); }
        Assert.Single(await oldRead);
        Assert.Equal(2, (await Options(first)).Length);
    }

    [IntegrationFact]
    public async Task Concurrent_misses_share_one_database_load_and_oversized_entries_are_not_stored()
    {
        await Seed();
        var baseline = new DeckQueries();
        await using (var uncached = Instance(baseline, enabled: false))
        {
            using var direct = Client(uncached);
            await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Options(direct)));
            Assert.Equal(12, baseline.Count);
        }
        var queries = new DeckQueries();
        await using var app = Instance(queries, maximumBytes: 1024); using var client = Client(app);
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Options(client)));
        Assert.All(results, options => Assert.Single(options));
        Assert.Equal(1, queries.Count);
        await fixture.Execute($"""
            INSERT INTO player_decks(id,player_id,name,name_key)
                SELECT gen_random_uuid(),'{player}','Extra '||n,'EXTRA '||n FROM generate_series(1,30) n;
            INSERT INTO player_deck_cards
                SELECT d.id,c.id FROM player_decks d CROSS JOIN cards c WHERE d.name LIKE 'Extra %';
            """);
        await app.Services.GetRequiredService<RedisMatchmakingDeckCache>().InvalidateAsync(player);
        Assert.Equal(31, (await Options(client)).Length);
        Assert.Equal(31, (await Options(client)).Length);
        Assert.False(await redis.Database.KeyExistsAsync(DataKey));
        Assert.Equal(3, queries.Count);
    }

    [IntegrationFact]
    public async Task Redis_failure_falls_back_to_postgres_and_does_not_undo_a_committed_deck()
    {
        await Seed();
        await using var app = Instance(new DeckQueries()); using var client = Client(app);
        await Options(client);
        await redis.PauseAsync();
        try
        {
            await fixture.Execute($"UPDATE player_decks SET name='Sin Redis',name_key='SIN REDIS' WHERE id='{deckId}'");
            var timer = Stopwatch.StartNew();
            Assert.Equal("Sin Redis", Assert.Single(await Options(client)).Name);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5));
            await CreateDeck(client, "Guardado sin Redis");
            Assert.Equal(2, (await Options(client)).Length);
            Assert.Equal(2, await fixture.Count($"SELECT count(*) FROM player_decks WHERE player_id='{player}'"));
        }
        finally { await redis.ResumeAsync(); }
    }

    [IntegrationFact]
    public async Task Corrupt_entries_are_rebuilt_and_repository_errors_are_never_cached()
    {
        await Seed();
        var queries = new DeckQueries();
        await using var app = Instance(queries); using var client = Client(app);
        await Options(client);
        await redis.Database.StringSetAsync(DataKey, "{broken", TimeSpan.FromSeconds(30));
        Assert.Single(await Options(client));
        Assert.Single(await Options(client));
        Assert.Equal(2, queries.Count);
        await app.Services.GetRequiredService<RedisMatchmakingDeckCache>().InvalidateAsync(player);
        await fixture.Execute("ALTER VIEW matchmaking_deck_source RENAME TO cache_unavailable_decks");
        try
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync($"{Route}/decks")).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync($"{Route}/decks")).StatusCode);
            Assert.False(await redis.Database.KeyExistsAsync(DataKey));
            Assert.Equal(4, queries.Count);
        }
        finally { await fixture.Execute("ALTER VIEW cache_unavailable_decks RENAME TO matchmaking_deck_source"); }
    }

    [IntegrationFact]
    public async Task Queue_state_heartbeat_and_deck_eligibility_always_use_current_postgres_data()
    {
        await Seed();
        await using var app = Instance(new DeckQueries()); using var client = Client(app);
        await Options(client);
        await fixture.Execute($"UPDATE player_cards SET copies=0 WHERE player_id='{player}' AND card_id=(SELECT min(id) FROM cards)");
        var invalid = await client.PostAsJsonAsync($"{Route}/ranked", new { deckId });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("deck_cards_not_owned", await invalid.Content.ReadAsStringAsync());
        await fixture.Execute($"UPDATE player_cards SET copies=1 WHERE player_id='{player}'; UPDATE players SET cubes=7 WHERE id='{player}'");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{Route}/ranked", new { deckId })).StatusCode);
        await fixture.Execute($"UPDATE players SET cubes=8 WHERE id='{player}'");
        var started = await client.PostAsJsonAsync($"{Route}/ranked", new { deckId });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var search = (await started.Content.ReadFromJsonAsync<MatchSearchResult>())!;
        await fixture.Execute($"UPDATE matchmaking_searches SET last_polled_at='{DateTime.UtcNow.AddSeconds(-10):O}' WHERE id='{search.Id}'");
        var freshAfter = DateTime.UtcNow.AddSeconds(-5);
        Assert.Equal("Searching", (await client.GetFromJsonAsync<MatchSearchResult>($"{Route}/current"))!.Status);
        Assert.Equal(1, await fixture.Count($"SELECT count(*) FROM matchmaking_searches WHERE id='{search.Id}' AND last_polled_at>'{freshAfter:O}'::timestamptz"));
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"{Route}/{search.Id}")).StatusCode);
        Assert.Equal("Cancelled", (await client.GetFromJsonAsync<MatchSearchResult>($"{Route}/current"))!.Status);
        var next = (await (await client.PostAsJsonAsync($"{Route}/ranked", new { deckId })).Content.ReadFromJsonAsync<MatchSearchResult>())!;
        await fixture.Execute($"UPDATE matchmaking_searches SET last_polled_at='{DateTime.UtcNow.AddSeconds(-61):O}' WHERE id='{next.Id}'");
        Assert.Equal("Expired", (await client.GetFromJsonAsync<MatchSearchResult>($"{Route}/current"))!.Status);
        Assert.Equal(0, await fixture.Count("SELECT count(*) FROM matches"));
    }

    // Cuenta consultas SQL reales para comprobar ahorro sin simular el repositorio.
    public sealed class DeckQueries : DbCommandInterceptor
    {
        private int count;
        public int Count => Volatile.Read(ref count);
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("matchmaking_deck_source", StringComparison.Ordinal)) Interlocked.Increment(ref count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
