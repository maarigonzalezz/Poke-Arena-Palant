-- Completa el estado privado del bot y recupera partidas antiguas sin preparación.
BEGIN;

ALTER TABLE matches ADD COLUMN IF NOT EXISTS bot_remaining_card_ids BIGINT[];
UPDATE matches SET bot_remaining_card_ids=CASE WHEN is_bot THEN ARRAY(
    SELECT card FROM unnest(COALESCE(bot_card_ids,ARRAY[]::BIGINT[])) WITH ORDINALITY AS deck(card,position)
    WHERE NOT (card=ANY(COALESCE(bot_hand_card_ids,ARRAY[]::BIGINT[]) || bot_cemetery_card_ids))
    ORDER BY position
) ELSE ARRAY[]::BIGINT[] END WHERE bot_remaining_card_ids IS NULL;
ALTER TABLE matches ALTER COLUMN bot_remaining_card_ids SET DEFAULT ARRAY[]::BIGINT[];
ALTER TABLE matches ALTER COLUMN bot_remaining_card_ids SET NOT NULL;
UPDATE matches SET preparation_seed=0 WHERE preparation_seed IS NULL;
ALTER TABLE matches ALTER COLUMN preparation_seed SET DEFAULT 0;
ALTER TABLE matches ALTER COLUMN preparation_seed SET NOT NULL;

CREATE TEMP TABLE match_start_recovery ON COMMIT DROP AS
    SELECT match.id,match.wager_cubes FROM matches match
    WHERE match.status='Active' AND (match.turn_started_at IS NULL OR
        (SELECT count(*) FROM match_location_choices choice WHERE choice.match_id=match.id)<>3 OR
        (SELECT count(*) FROM match_players participant WHERE participant.match_id=match.id)
            <>CASE WHEN match.is_bot THEN 1 ELSE 2 END);

-- Solo se devuelve una apuesta anterior si la partida incompleta todavía estaba activa.
UPDATE players player SET cubes=player.cubes+refund.amount FROM (
    SELECT participant.player_id,sum(recovery.wager_cubes)::integer AS amount
    FROM match_start_recovery recovery JOIN match_players participant ON participant.match_id=recovery.id
    GROUP BY participant.player_id
) refund WHERE player.id=refund.player_id;
UPDATE matchmaking_searches search SET status='Searching',match_id=NULL,
    end_reason='Se reanudó la búsqueda porque la partida anterior no tenía una preparación completa.'
    FROM match_start_recovery recovery WHERE search.match_id=recovery.id AND search.status='Matched';
UPDATE match_players participant SET active=FALSE
    FROM match_start_recovery recovery WHERE participant.match_id=recovery.id;
UPDATE matches match SET status='Cancelled',turn_ends_at=NULL
    FROM match_start_recovery recovery WHERE match.id=recovery.id;

CREATE INDEX IF NOT EXISTS idx_matches_due_turns ON matches(turn_ends_at,id) WHERE status='Active';

COMMIT;
