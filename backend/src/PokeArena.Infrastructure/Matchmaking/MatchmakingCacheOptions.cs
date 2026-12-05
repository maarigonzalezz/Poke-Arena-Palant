namespace PokeArena.Infrastructure.Matchmaking;

// Los límites del caché son técnicos y no modifican las reglas de emparejamiento.
public sealed class MatchmakingCacheOptions
{
    public const string SectionName = "Matchmaking:Cache";
    public const int LoadLockCount = 64;
    public const string MeterName = "PokeArena.Matchmaking.Cache";
    public bool Enabled { get; set; }
    public string? ConnectionString { get; set; }
    public string Environment { get; set; } = "Production";
    public int DeckOptionsTtlSeconds { get; set; } = 30;
    public int MaximumPayloadBytes { get; set; } = 64 * 1024;
    public int OperationTimeoutMilliseconds { get; set; } = 200;
    public int FailureCooldownSeconds { get; set; } = 5;
}
