using Npgsql;

namespace PokeArena.Tests.Integration;

// Cada escenario usa otra base temporal del contenedor, sin tocar el esquema compartido de las pruebas.
[Collection("catalog-integration")]
[Trait("Category", "Integration")]
public sealed class DeckCompatibilityTests(CatalogFixture fixture)
{
    private async Task InLegacyDatabase(Func<NpgsqlDataSource, Guid, Task> test, string deckName = "Mazo anterior")
    {
        var name = "deck_compatibility_" + Guid.NewGuid().ToString("N");
        await fixture.Execute($"CREATE DATABASE {name}");
        try
        {
            await using var database = fixture.DatabaseFor(name);
            var deck = Guid.NewGuid();
            await Execute(database, $"""
                CREATE TABLE players(id UUID PRIMARY KEY);
                CREATE TABLE cards(id BIGINT PRIMARY KEY);
                CREATE TABLE matchmaking_searches(deck_id TEXT);
                CREATE TABLE match_players(deck_id TEXT);
                CREATE TABLE player_decks(id VARCHAR(100) PRIMARY KEY,player_id UUID REFERENCES players(id),
                    name VARCHAR(80) NOT NULL,card_ids BIGINT[] NOT NULL,created_at TIMESTAMPTZ NOT NULL DEFAULT NOW());
                CREATE VIEW matchmaking_deck_source AS
                    SELECT deck.id AS deck_id,deck.player_id,deck.name,card.card_id FROM player_decks deck
                    CROSS JOIN LATERAL unnest(deck.card_ids) card(card_id);
                INSERT INTO players VALUES ('{deck}');
                INSERT INTO cards SELECT generate_series(1,12);
                INSERT INTO player_decks(id,player_id,name,card_ids)
                    VALUES ('{deck:N}','{deck}','{deckName}',ARRAY(SELECT id FROM cards ORDER BY id));
                INSERT INTO matchmaking_searches VALUES ('{deck:N}');
                INSERT INTO match_players VALUES ('{deck:N}');
                """);
            await test(database, deck);
        }
        finally { await fixture.Execute($"DROP DATABASE {name} WITH (FORCE)"); }
    }

    private static async Task Execute(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> Count(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    [IntegrationFact]
    public async Task Legacy_array_decks_are_migrated_without_losing_their_ids_cards_or_searches()
    {
        var migration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData/deck_compatibility.sql"));
        await InLegacyDatabase(async (database, deck) =>
        {
            await Execute(database, migration);
            await Execute(database, migration);
            Assert.Equal(1, await Count(database, $"SELECT count(*) FROM player_decks WHERE id='{deck}' AND name_key='MAZO ANTERIOR'"));
            Assert.Equal(12, await Count(database, "SELECT count(*) FROM player_deck_cards"));
            Assert.Equal(12, await Count(database, "SELECT count(*) FROM matchmaking_deck_source"));
            Assert.Equal(1, await Count(database, "SELECT count(*) FROM player_decks_legacy"));
            Assert.Equal(1, await Count(database, $"SELECT count(*) FROM matchmaking_searches WHERE deck_id='{deck}'"));
            Assert.Equal(1, await Count(database, $"SELECT count(*) FROM match_players WHERE deck_id='{deck}'"));
        });
    }

    [IntegrationFact]
    public async Task Incompatible_legacy_names_fail_without_truncating_or_deleting_the_original_deck()
    {
        var migration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData/deck_compatibility.sql"));
        await InLegacyDatabase(async (database, deck) =>
        {
            await Assert.ThrowsAsync<PostgresException>(() => Execute(database, migration));
            Assert.Equal(1, await Count(database, $"SELECT count(*) FROM player_decks WHERE id='{deck:N}' AND cardinality(card_ids)=12"));
            Assert.Equal(0, await Count(database, "SELECT count(*) FROM information_schema.tables WHERE table_name='player_decks_legacy'"));
        }, new string('A', 50));
    }
}
