using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PokeArena.Application.Matchmaking;
using PokeArena.Domain.Entities;
using PokeArena.Domain.Matchmaking;
using PokeArena.Infrastructure.Persistence;

namespace PokeArena.Tests.Integration;

// Comprueba preparación y recuperación con API, barajado y PostgreSQL reales.
public sealed partial class MatchmakingTests
{
    private async Task<MatchStateResult> Prepare(bool bot = false)
    {
        await Seed();
        var search = await Start(first, FirstDeck);
        using var client = Client(first);
        if (bot)
        {
            await OfferBot(first);
            Assert.Equal(HttpStatusCode.OK, (await AcceptBot(client, search.Id)).StatusCode);
        }
        else
        {
            await Start(second, SecondDeck);
            Assert.Equal(1, await Process());
        }
        var current = (await client.GetFromJsonAsync<MatchSearchResult>("/api/player/matchmaking/current"))!;
        return (await client.GetFromJsonAsync<MatchStateResult>($"/api/player/matchmaking/{current.MatchId}/state"))!;
    }

    private async Task<MatchStateResult> ExpireTurn(HttpClient client, MatchStateResult state)
    {
        await fixture.Execute($"UPDATE matches SET turn_ends_at='{DateTime.UtcNow.AddSeconds(-1):O}'::timestamptz WHERE id='{state.MatchId}'");
        var response = await client.PostAsJsonAsync($"/api/player/matchmaking/{state.MatchId}/turn/advance", new { state.TurnNumber });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MatchStateResult>())!;
    }

    [IntegrationFact]
    public async Task Preparation_persists_replay_data_and_both_players_see_only_their_own_hand()
    {
        var state = await Prepare();
        await using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PokeArenaDbContext>();
        var match = await db.Set<GameMatch>().AsNoTracking().Include(x => x.Locations).SingleAsync();
        var participants = await db.Set<MatchPlayer>().AsNoTracking().ToListAsync();
        var searches = await db.Set<MatchSearch>().AsNoTracking().ToListAsync();
        Assert.Equal(MatchmakingRules.LocationCount, match.Locations.Select(x => x.LocationId).Distinct().Count());
        var locations = match.Locations.OrderBy(x => x.Slot).Select(x =>
            JsonSerializer.Deserialize<Location>(x.Snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web))!).ToArray();
        Assert.True(locations.Count(MatchPreparationRules.IsPlayableAndUnrestricted) >= MatchmakingRules.MinimumUnrestrictedLocations);
        Assert.Equal(MatchmakingRules.TurnDurationSeconds, (match.TurnEndsAt!.Value - match.TurnStartedAt!.Value).TotalSeconds);
        foreach (var participant in participants)
        {
            var original = searches.Single(x => x.PlayerId == participant.PlayerId).CardIds;
            var seed = match.PreparationSeed ^ BinaryPrimitives.ReadInt64LittleEndian(participant.PlayerId.ToByteArray());
            Assert.Equal(MatchPreparationRules.ShuffleDeck(original, seed), participant.CardIds);
            Assert.Equal(participant.CardIds.Take(MatchmakingRules.InitialHandSize + 1), participant.HandCardIds);
            Assert.Equal(participant.CardIds.Skip(MatchmakingRules.InitialHandSize + 1), participant.RemainingCardIds);
            Assert.Empty(participant.CemeteryCardIds);
            Assert.Equal(3, participant.Energy);
        }
        using var own = Client(first);
        using var rival = Client(second);
        using var outsider = Client(Guid.NewGuid());
        var ownJson = await own.GetStringAsync($"/api/player/matchmaking/{state.MatchId}/state");
        using var json = JsonDocument.Parse(ownJson);
        Assert.False(json.RootElement.TryGetProperty("preparationSeed", out _));
        Assert.False(json.RootElement.GetProperty("player").TryGetProperty("remainingCardIds", out _));
        Assert.False(json.RootElement.GetProperty("opponent").TryGetProperty("handCards", out _));
        Assert.DoesNotContain("botCardIds", ownJson, StringComparison.OrdinalIgnoreCase);
        var rivalState = (await rival.GetFromJsonAsync<MatchStateResult>($"/api/player/matchmaking/{state.MatchId}/state"))!;
        Assert.Equal(JsonSerializer.Serialize(state.Locations), JsonSerializer.Serialize(rivalState.Locations));
        Assert.Equal(participants.Single(x => x.PlayerId == second).HandCardIds, rivalState.Player.HandCards.Select(x => x.Id));
        Assert.False((await outsider.GetAsync($"/api/player/matchmaking/{state.MatchId}/state")).IsSuccessStatusCode);
    }

    [IntegrationFact]
    public async Task Selected_location_snapshots_survive_catalog_changes_and_mid_creation_failure_rolls_back()
    {
        var state = await Prepare();
        await fixture.Execute("UPDATE locations SET name='Editada',extra_energy=CASE WHEN energy_mode='Fixed' THEN 3 ELSE 2 END,active=FALSE");
        using var client = Client(first);
        var next = await ExpireTurn(client, state);
        Assert.Equal(4, next.Player.Energy);
        Assert.DoesNotContain(next.Locations, location => location.Name == "Editada");

        await Seed();
        await Start(first, FirstDeck);
        await Start(second, SecondDeck);
        await fixture.Execute("""
            CREATE FUNCTION reject_location_snapshot() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'forced preparation failure'; END $$;
            CREATE TRIGGER reject_location_snapshot BEFORE INSERT ON match_location_choices
                FOR EACH ROW EXECUTE FUNCTION reject_location_snapshot();
            """);
        try { await Assert.ThrowsAnyAsync<Exception>(() => Process()); }
        finally { await fixture.Execute("DROP TRIGGER reject_location_snapshot ON match_location_choices; DROP FUNCTION reject_location_snapshot();"); }
        Assert.Equal(0, await fixture.Count("SELECT count(*) FROM matches"));
        Assert.Equal(0, await fixture.Count("SELECT count(*) FROM match_location_choices"));
        Assert.Equal(0, await fixture.Count("SELECT count(*) FROM match_players"));
        Assert.Equal(16, await fixture.Count("SELECT sum(cubes) FROM players"));
        Assert.Equal(2, await fixture.Count("SELECT count(*) FROM matchmaking_searches WHERE status='Searching'"));
        Assert.Equal(1, await Process());
    }

    [IntegrationFact]
    public async Task Full_hands_keep_the_next_card_for_humans_and_bots_instead_of_skipping_it()
    {
        var state = await Prepare(bot: true);
        using var client = Client(first);
        for (var turn = 2; turn <= 5; turn++) state = await ExpireTurn(client, state);
        Assert.Equal(7, state.Player.HandCards.Count);
        Assert.Equal(7, state.Opponent.HandCardCount);
        Assert.Equal(5, state.Player.RemainingDeckCards);
        Assert.Equal(5, state.Opponent.RemainingDeckCards);
        await using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PokeArenaDbContext>();
        var match = await db.Set<GameMatch>().AsNoTracking().SingleAsync();
        var player = await db.Set<MatchPlayer>().AsNoTracking().SingleAsync();
        var expectedOwnDraw = player.RemainingCardIds[0];
        var expectedBotDraw = match.BotRemainingCardIds[0];
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/player/matchmaking/{state.MatchId}/cards/discard",
            new { cardId = state.Player.HandCards[0].Id })).StatusCode);
        // Representa una acción previa del bot; su IA no forma parte del inicio de partida.
        await fixture.Execute($"UPDATE matches SET bot_cemetery_card_ids=ARRAY[bot_hand_card_ids[1]],bot_hand_card_ids=bot_hand_card_ids[2:7] WHERE id='{state.MatchId}'");
        state = await ExpireTurn(client, state);
        Assert.Equal(6, state.TurnNumber);
        Assert.Contains(state.Player.HandCards, card => card.Id == expectedOwnDraw);
        Assert.Equal(4, state.Player.RemainingDeckCards);
        Assert.Equal(4, state.Opponent.RemainingDeckCards);
        var persisted = await db.Set<GameMatch>().AsNoTracking().SingleAsync();
        Assert.Contains(expectedBotDraw, persisted.BotHandCardIds!);
        Assert.Equal(7, persisted.BotHandCardIds!.Length);
    }

    [IntegrationFact]
    public async Task Workers_advance_missed_deadlines_without_client_requests_or_duplicate_draws()
    {
        var initial = await Prepare();
        await fixture.Execute($"UPDATE matches SET turn_ends_at='{DateTime.UtcNow.AddSeconds(-31):O}'::timestamptz WHERE id='{initial.MatchId}'");
        await using var a = fixture.MatchmakingInstance();
        await using var b = fixture.MatchmakingInstance();
        using var hostA = a.CreateClient();
        using var hostB = b.CreateClient();
        await Eventually(async () => await fixture.Count("SELECT count(*) FROM matches WHERE turn_number=3") == 1);
        Assert.Equal(12, await fixture.Count("SELECT sum(cardinality(hand_card_ids)) FROM match_players"));
        Assert.Equal(12, await fixture.Count("SELECT sum(cardinality(remaining_card_ids)) FROM match_players"));
        Assert.Equal(10, await fixture.Count("SELECT sum(energy) FROM match_players"));
    }

    [IntegrationFact]
    public async Task Server_completion_releases_decks_and_settles_the_match_only_once()
    {
        var state = await Prepare();
        await fixture.Execute($"UPDATE matches SET turn_ends_at='{DateTime.UtcNow.AddSeconds(-151):O}'::timestamptz WHERE id='{state.MatchId}'");
        Assert.Equal(0, await Process());
        Assert.Equal(0, await Process());
        Assert.Equal(1, await fixture.Count("SELECT count(*) FROM matches WHERE status='Completed' AND turn_number=6 AND is_draw"));
        Assert.Equal(0, await fixture.Count("SELECT count(*) FROM match_players WHERE active"));
        Assert.Equal(16, await fixture.Count("SELECT sum(cubes) FROM players"));
        Assert.Equal("Searching", (await Start(first, FirstOtherDeck)).Status);
    }

    [IntegrationFact]
    public async Task Missing_locations_reports_the_cause_without_closing_the_bot_search()
    {
        await Seed();
        var search = await Start(first, FirstDeck);
        await OfferBot(first);
        await fixture.Execute("UPDATE locations SET max_cards=0");
        using var client = Client(first);
        var rejected = await AcceptBot(client, search.Id);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("locations_unavailable", await rejected.Content.ReadAsStringAsync());
        Assert.Equal(1, await fixture.Count("SELECT count(*) FROM matchmaking_searches WHERE status='Searching' AND end_reason IS NOT NULL"));
        Assert.Equal(0, await fixture.Count("SELECT count(*) FROM matches"));
        Assert.Equal(16, await fixture.Count("SELECT sum(cubes) FROM players"));
        await fixture.Execute("UPDATE locations SET max_cards=4");
        Assert.Equal(HttpStatusCode.OK, (await AcceptBot(client, search.Id)).StatusCode);
        Assert.Equal(0, await fixture.Count("SELECT count(*) FROM matchmaking_searches WHERE end_reason IS NOT NULL"));
    }

    [IntegrationFact]
    public async Task Client_cannot_choose_the_seed_locations_or_opening_hand()
    {
        await Seed();
        using var client = Client(first);
        var response = await client.PostAsJsonAsync("/api/player/matchmaking/ranked", new {
            deckId = FirstDeck, preparationSeed = 123, locationIds = new[] { -1, -2, -3 }, handCardIds = new[] { -1, -2, -3 }
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await Start(second, SecondDeck);
        Assert.Equal(1, await Process());
        await using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PokeArenaDbContext>();
        var match = await db.Set<GameMatch>().AsNoTracking().Include(x => x.Locations).SingleAsync();
        Assert.All(match.Locations, location => Assert.True(location.LocationId > 0));
        Assert.NotEqual(123, match.PreparationSeed);
        Assert.All(await db.Set<MatchPlayer>().AsNoTracking().ToListAsync(), player => Assert.All(player.HandCardIds, id => Assert.True(id > 0)));
    }

    [IntegrationFact]
    public async Task Upgrade_recovers_unprepared_legacy_matches_and_does_not_change_a_prepared_match()
    {
        await Seed();
        var search = await Start(first, FirstDeck);
        var oldMatch = Guid.NewGuid();
        await fixture.Execute($"""
            INSERT INTO matches(id,context) VALUES ('{oldMatch}','Ranked');
            INSERT INTO match_players(match_id,player_id,deck_id,card_ids,elo)
                SELECT '{oldMatch}',player_id,deck_id,card_ids,elo FROM matchmaking_searches WHERE id='{search.Id}';
            UPDATE matchmaking_searches SET status='Matched',match_id='{oldMatch}' WHERE id='{search.Id}';
            """);
        var migration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData/match_start_integration.sql"));
        await fixture.Execute(migration);
        await fixture.Execute(migration);
        Assert.Equal(1, await fixture.Count("SELECT count(*) FROM matches WHERE status='Cancelled'"));
        Assert.Equal(0, await fixture.Count("SELECT count(*) FROM match_players WHERE active"));
        Assert.Equal(1, await fixture.Count("SELECT count(*) FROM matchmaking_searches WHERE status='Searching' AND match_id IS NULL"));
        Assert.Equal(16, await fixture.Count("SELECT sum(cubes) FROM players"));
        await Start(second, SecondDeck);
        Assert.Equal(1, await Process());
        await fixture.Execute(migration);
        Assert.Equal(1, await fixture.Count("SELECT count(*) FROM matches WHERE status='Active'"));
        Assert.Equal(2, await fixture.Count("SELECT count(*) FROM match_players WHERE active"));
        Assert.Equal(8, await fixture.Count("SELECT sum(cubes) FROM players"));
    }
}
