using PokeArena.Application.Matchmaking;

namespace PokeArena.Infrastructure.Matchmaking;

// Mantiene el lector oficial separado de la copia temporal usada por la pantalla.
public sealed class CachedMatchmakingDeckOptions(IMatchmakingDeckReader source, RedisMatchmakingDeckCache cache)
    : IMatchmakingDeckOptions
{
    public Task<IReadOnlyList<MatchmakingDeckOption>> ListAsync(Guid playerId, CancellationToken token) =>
        cache.GetOrLoadAsync(playerId, () => source.ListAsync(playerId, token), token);

    public Task InvalidateAsync(Guid playerId) => cache.InvalidateAsync(playerId);
}
