namespace PokeArena.Application.Matchmaking;

// Solo acelera el selector; nunca sustituye la validación del mazo al entrar en cola.
public interface IMatchmakingDeckOptions
{
    Task<IReadOnlyList<MatchmakingDeckOption>> ListAsync(Guid playerId, CancellationToken token);
    Task InvalidateAsync(Guid playerId);
}
