-- Conserva los mazos de la variante antigua y unifica la lectura con el módulo de mazos.
BEGIN;

DO $$
DECLARE migrate_legacy BOOLEAN := FALSE;
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.columns
        WHERE table_schema='public' AND table_name='player_decks' AND column_name='card_ids') THEN
        IF to_regclass('public.player_decks_legacy') IS NOT NULL THEN
            RAISE EXCEPTION 'Ya existe player_decks_legacy; revise la copia anterior antes de migrar.';
        END IF;
        DROP VIEW IF EXISTS public.matchmaking_deck_source;
        ALTER TABLE public.player_decks RENAME TO player_decks_legacy;
        migrate_legacy := TRUE;
    END IF;

    CREATE TABLE IF NOT EXISTS player_decks (
        id UUID PRIMARY KEY,
        player_id UUID NOT NULL REFERENCES players(id) ON DELETE CASCADE,
        name VARCHAR(40) NOT NULL CHECK (name <> '' AND name=btrim(name)),
        name_key TEXT NOT NULL CHECK (name_key <> ''),
        created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
    );
    CREATE UNIQUE INDEX IF NOT EXISTS uq_player_decks_name ON player_decks(player_id,name_key);
    CREATE TABLE IF NOT EXISTS player_deck_cards (
        deck_id UUID NOT NULL REFERENCES player_decks(id) ON DELETE CASCADE,
        card_id BIGINT NOT NULL REFERENCES cards(id) ON DELETE RESTRICT,
        PRIMARY KEY(deck_id,card_id)
    );

    IF migrate_legacy THEN
        -- Los originales quedan respaldados; cualquier incompatibilidad revierte toda la migración.
        INSERT INTO player_decks(id,player_id,name,name_key,created_at)
            SELECT id::uuid,player_id,btrim(name),upper(normalize(btrim(name),NFC)),created_at
            FROM player_decks_legacy;
        INSERT INTO player_deck_cards(deck_id,card_id)
            SELECT deck.id::uuid,card.card_id FROM player_decks_legacy deck
            CROSS JOIN LATERAL unnest(deck.card_ids) card(card_id);
        UPDATE matchmaking_searches search SET deck_id=deck.id::uuid::text
            FROM player_decks_legacy deck WHERE search.deck_id=deck.id;
        UPDATE match_players participant SET deck_id=deck.id::uuid::text
            FROM player_decks_legacy deck WHERE participant.deck_id=deck.id;
    END IF;
END $$;

CREATE OR REPLACE VIEW public.matchmaking_deck_source AS
    SELECT deck.id::text AS deck_id,deck.player_id,deck.name::text AS name,entry.card_id
    FROM player_decks deck LEFT JOIN player_deck_cards entry ON entry.deck_id=deck.id;

COMMIT;
