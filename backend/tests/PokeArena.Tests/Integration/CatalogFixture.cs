using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using PokeArena.Infrastructure.Persistence;
using PokeArena.Infrastructure.Authentication;
using PokeArena.Application.Authentication;

namespace PokeArena.Tests.Integration;

// Las pruebas de integración se omiten salvo que el entorno las habilite expresamente.
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute()
    { if (Environment.GetEnvironmentVariable("POKEARENA_INTEGRATION_TESTS") != "1") Skip="Ejecutar scripts/test-integration.ps1 con Docker iniciado."; }
}

[CollectionDefinition("catalog-integration")]
public sealed class CatalogCollection : ICollectionFixture<CatalogFixture>;

/// <summary>API real con JWT firmado, PostgreSQL desechable y archivos fuera del catálogo del usuario.</summary>
public class CatalogFixture : IAsyncLifetime
{
    private readonly bool platformAuthentication;
    public CatalogFixture() : this(false) { }
    protected CatalogFixture(bool platformAuthentication) => this.platformAuthentication = platformAuthentication;
    private readonly string container = "pokearena-tests-" + Guid.NewGuid().ToString("N");
    private readonly string root = Path.Combine(Path.GetTempPath(), "pokearena-integration-" + Guid.NewGuid().ToString("N"));
    private readonly SymmetricSecurityKey key = new(RandomNumberGenerator.GetBytes(32));
    private WebApplicationFactory<Program>? app;
    private string databaseConnectionString = "";
    public NpgsqlDataSource Database { get; private set; } = null!;
    public int StoredFiles => Directory.Exists(root) ? Directory.GetFiles(root,"*",SearchOption.AllDirectories).Length : 0;

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("POKEARENA_INTEGRATION_TESTS") != "1") return;
        try
        {
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            await Docker("run", "--detach", "--rm", "--name", container, "--publish", "127.0.0.1::5432",
                "--env", "POSTGRES_PASSWORD="+password, "postgres:17");
            var port = (await Docker("port",container,"5432/tcp")).Trim().Split(':')[^1];
            var connection = $"Host=127.0.0.1;Port={port};Database=postgres;Username=postgres;Password={password}";
            databaseConnectionString = connection;
            Database = NpgsqlDataSource.Create(connection);
            var ready = false;
            for (var attempt=0; attempt<60; attempt++)
            {
                try { await using var check=await Database.OpenConnectionAsync(); ready=true; break; }
                catch (NpgsqlException) { await Task.Delay(500); }
            }
            if (!ready) throw new InvalidOperationException("PostgreSQL de pruebas no inició.");
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/init.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/integrate.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/search_sessions.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/google_login.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/catalog_scale.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/player_inventory.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/initial_collection.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/matchmaking.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/matchmaking_lifecycle.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/match_preparation.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/deck_compatibility.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/match_card_actions.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/match_results.sql")));
            await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"TestData/match_start_integration.sql")));
            await ApplyPlayerDeckMigration();
            app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.ConfigureServices(services => services.AddControllers()
                    .AddApplicationPart(typeof(FailureProbeController).Assembly));
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string,string?>
                {
                    ["ConnectionStrings:Postgres"] = connection, ["Storage:Root"] = root,
                    ["Matchmaking:RunWorker"] = "false",
                    ["Authentication:Platform:SigningKeyBase64"] = Convert.ToBase64String(key.Key),
                    ["Authentication:Google:ClientId"] = Environment.GetEnvironmentVariable("POKEARENA_GOOGLE_CLIENT_ID") ?? ""
                }));
                if (!platformAuthentication) builder.ConfigureTestServices(services => services.PostConfigure<JwtBearerOptions>(PlatformTokenOptions.Scheme, options =>
                {
                    options.Authority=null; options.MetadataAddress=null!; options.ConfigurationManager=null!;
                    options.TokenValidationParameters=new TokenValidationParameters
                    {
                        ValidateIssuer=true, ValidIssuer="catalog-tests", ValidateAudience=true, ValidAudience="catalog-tests",
                        ValidateLifetime=true, ValidateIssuerSigningKey=true, IssuerSigningKey=key,
                        RoleClaimType="role", NameClaimType="sub", ClockSkew=TimeSpan.Zero
                    };
                }));
            });
        }
        catch { await DisposeAsync(); throw; }
    }

    // Firma tokens de prueba para comprobar usuarios anónimos, administradores y otros roles.
    public HttpClient Client(string? role="ContentAdmin", string actor="admin-tests", WebApplicationFactory<Program>? instance=null)
    {
        var client=(instance ?? app!).CreateClient();
        if (role is null) return client;
        var token=new JwtSecurityToken("catalog-tests","catalog-tests",
            new[] { new Claim("sub",actor), new Claim("role",role) },
            DateTime.UtcNow.AddMinutes(-1),DateTime.UtcNow.AddMinutes(10),new SigningCredentials(key,SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",new JwtSecurityTokenHandler().WriteToken(token));
        return client;
    }

    public async Task Execute(string sql)
    { await using var command=Database.CreateCommand(sql); await command.ExecuteNonQueryAsync(); }

    // Reutiliza credenciales temporales sin exponerlas en resultados ni archivos del repositorio.
    public NpgsqlDataSource DatabaseFor(string name) => NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(databaseConnectionString) { Database = name }.ConnectionString);

    public async Task ApplyPlayerDeckMigration() =>
        await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData/player_decks.sql")));

    public async Task<long> Count(string sql)
    { await using var command=Database.CreateCommand(sql); return Convert.ToInt64(await command.ExecuteScalarAsync()); }

    // Usa el contexto registrado por la API contra el PostgreSQL real del contenedor.
    public async Task<int> DeleteExpiredSessions()
    {
        await using var scope = app!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PokeArenaDbContext>().DeleteExpiredSearchSessionsAsync();
    }

    // Las pruebas de autenticación usan las implementaciones registradas por la API.
    public AsyncServiceScope CreateScope() => app!.Services.CreateAsyncScope();
    public HttpClient AnonymousClient() => app!.CreateClient();

    // Arranca otra API real sobre la misma base para verificar el worker entre instancias.
    public WebApplicationFactory<Program> MatchmakingInstance() =>
        app!.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Matchmaking:RunWorker"] = "true" })));

    // Permite verificar infraestructura real entre hosts sin sustituir servicios del negocio.
    public WebApplicationFactory<Program> ConfiguredInstance(Action<IWebHostBuilder> configure) =>
        app!.WithWebHostBuilder(configure);

    // Reinicia únicamente la base desechable para que cada caso tenga datos controlados.
    public async Task Reset()
    {
        await Execute("TRUNCATE matches, cards, locations, card_search_sessions, idempotency_requests, players RESTART IDENTITY CASCADE; UPDATE card_code_sequences SET last_number=0;");
    }

    public async Task DisposeAsync()
    {
        if (app is not null) await app.DisposeAsync();
        if (Database is not null) await Database.DisposeAsync();
        if (Environment.GetEnvironmentVariable("POKEARENA_INTEGRATION_TESTS") == "1") await Docker("rm","--force",container);
        if (Directory.Exists(root)) Directory.Delete(root,true);
    }

    internal static async Task<string> Docker(params string[] args)
    {
        var info=new ProcessStartInfo("docker") { RedirectStandardOutput=true, RedirectStandardError=true, UseShellExecute=false, CreateNoWindow=true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process=Process.Start(info)!;
        var output=process.StandardOutput.ReadToEndAsync(); var error=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        if (process.ExitCode!=0) throw new InvalidOperationException("Docker: "+await error);
        return await output;
    }
}
