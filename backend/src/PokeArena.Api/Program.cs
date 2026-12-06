
using Azure.Core;
using Azure.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Serilog;

using PokeArena.Api;

using PokeArena.Application.Common;
using PokeArena.Application.Cards;
using PokeArena.Application.Locations;
using PokeArena.Application.Inventory;
using PokeArena.Application.Catalog;
using PokeArena.Application.Decks;

using PokeArena.Infrastructure.Catalog;
using PokeArena.Infrastructure.Decks;
using PokeArena.Infrastructure.Persistence;
using PokeArena.Infrastructure.Cards;
using PokeArena.Infrastructure.Inventory;
using PokeArena.Application.Matchmaking;
using PokeArena.Infrastructure.Matchmaking;

// Punto de entrada: conecta HTTP, autenticación y repositorios del catálogo.
var builder = WebApplication.CreateBuilder(args);

if (builder.Configuration["KeyVault:Uri"] is { Length: > 0 } vaultAddress)
{
    if (!Uri.TryCreate(vaultAddress, UriKind.Absolute, out var vaultUri) || vaultUri.Scheme != Uri.UriSchemeHttps)
        throw new InvalidOperationException("KeyVault:Uri debe ser la URL HTTPS del almacén de Azure Key Vault.");

    TokenCredential credential = builder.Environment.IsDevelopment()
        ? new AzureCliCredential()
        : new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned);

    builder.Configuration.AddAzureKeyVault(vaultUri, credential);
}

/*===============================[Serilog]===============================*/
/* Agregamos Serilog como un respaldo de los logs para generar archivos de logs.
 * esto permite mantener logs en consola y en archivos.
 */
// << Configurar Serilog >>
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .WriteTo.File(
        path: "../../logs/poke-arena-.log",    // ruta: /backend/logs/poke-arena-.log
        rollingInterval: RollingInterval.Hour, // generar/cambiar de archivo cada hora
        retainedFileCountLimit: 40,            // maximo de 40 archivos en /backend/logs
        fileSizeLimitBytes: 10 * 1024 * 1024,  // maximo de 10 MB/archivo
        rollOnFileSizeLimit: true,             // cambiar de archivo al llegar al limite de 10 MB
        outputTemplate:
            "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}"
    )
    .CreateLogger();
// << Registrar Serilog >>
builder.Host.UseSerilog();
/*===============================[Serilog]===============================*/

builder.Services.AddControllers(options => options.Filters.Add<CatalogExceptionFilter>());
builder.Services.AddExceptionHandler<UnhandledExceptionHandler>();
builder.Services.AddProblemDetails();

// CORS permite que el frontend autorizado consulte la API desde otro origen.
builder.Services.AddCors(options =>
{
    options.AddPolicy("ReactFrontend", policy =>
    {
        policy
            .WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:5173"])
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

// Npgsql reutiliza conexiones PostgreSQL mediante un pool compartido.
builder.Services.AddSingleton(services => NpgsqlDataSource.Create(
    services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Falta ConnectionStrings:Postgres.")));

// Un DbContext por solicitud comparte seguimiento y transacciones sin compartir estado entre usuarios.
builder.Services.AddDbContext<PokeArenaDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlDataSource>()));

// Asocia cada interfaz de Application con su implementación en Infrastructure.
builder.Services.AddScoped<
    ICardSearchRepository,
    PostgresCardSearchRepository
>();

builder.Services.AddSingleton<IImageStore>(services => new CatalogImageStore(StorageRoot(
    services.GetRequiredService<IConfiguration>(), services.GetRequiredService<IHostEnvironment>())));
// Los controladores usan servicios; los repositorios de escritura nacen dentro de la transacción.
builder.Services.AddSingleton<CatalogValidationService>();
builder.Services.AddScoped<CardService>();
builder.Services.AddScoped<LocationService>();
builder.Services.AddScoped<ICatalogTransaction, CatalogTransaction>();
builder.Services.AddHostedService<SearchSessionCleanup>();
builder.Services.AddScoped<IAbilityRepository, PostgresAbilityRepository>();

// Servicio y repositorio usan el DbContext de la misma solicitud HTTP.
builder.Services.AddScoped<InventoryService>();
builder.Services.AddScoped<IInventoryRepository, PostgresInventoryRepository>();
builder.Services.AddScoped<PlayerCatalogService>();
builder.Services.AddScoped<IPlayerCatalogRepository, PostgresPlayerCatalogRepository>();
builder.Services.AddScoped<DeckService>();
builder.Services.AddScoped<IDeckRepository, PostgresDeckRepository>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<MatchmakingService>();
builder.Services.AddScoped<IMatchmakingDeckGuard>(services => services.GetRequiredService<MatchmakingService>());
builder.Services.AddScoped<IMatchmakingRepository, PostgresMatchmakingRepository>();
builder.Services.AddScoped<IMatchmakingDeckReader, PostgresMatchmakingDeckReader>();
// Solo las opciones del selector admiten caché; la cola y las partidas conservan lectura oficial.
builder.Services.AddOptions<MatchmakingCacheOptions>().Configure(options =>
{
    builder.Configuration.GetSection(MatchmakingCacheOptions.SectionName).Bind(options);
    options.ConnectionString = builder.Configuration.GetConnectionString("Redis");
    options.Environment = builder.Environment.EnvironmentName;
}).Validate(options => !options.Enabled || !string.IsNullOrWhiteSpace(options.ConnectionString),
    "Falta ConnectionStrings:Redis para habilitar el caché de matchmaking.")
  .Validate(options => options.DeckOptionsTtlSeconds is >= 1 and <= 300
    && options.MaximumPayloadBytes is >= 1024 and <= 1048576
    && options.OperationTimeoutMilliseconds is >= 50 and <= 2000
    && options.FailureCooldownSeconds is >= 1 and <= 60, "Límites de caché de matchmaking inválidos.")
  .ValidateOnStart();
builder.Services.AddSingleton<RedisMatchmakingDeckCache>();
builder.Services.AddScoped<IMatchmakingDeckOptions, CachedMatchmakingDeckOptions>();
builder.Services.AddHostedService<MatchmakingWorker>();

// Registra Google, emisión propia y autorización administrativa separada.
builder.Services.AddPlatformAuthentication(builder.Environment);

var app = builder.Build();
// Cubre excepciones fuera de MVC sin exponer trazas ni datos internos.
app.UseExceptionHandler();

var filesDirectory = StorageRoot(app.Configuration, app.Environment);
Directory.CreateDirectory(filesDirectory);

app.UseCors("ReactFrontend");

// Las imágenes se sirven públicamente en /files; los endpoints administrativos requieren JWT.
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(
        filesDirectory),
    RequestPath = "/files"
});

// Primero se identifica al usuario y después se comprueba su permiso para la operación.
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// Activa las rutas declaradas en los controladores del catálogo.
app.MapControllers();

// Indica disponibilidad HTTP; no consulta PostgreSQL ni MongoDB.
app.MapGet("/api/health", () =>
{
    return Results.Ok(new
    {
        status = "OK",
        application = "PokeArena",
        message = "Backend funcionando correctamente"
    });
});

app.Run();

static string StorageRoot(IConfiguration config, IHostEnvironment environment) =>
    Path.GetFullPath(config["Storage:Root"] ?? Path.Combine(environment.ContentRootPath, "../../files"));

// Punto de entrada accesible para pruebas HTTP con WebApplicationFactory.
public partial class Program;
