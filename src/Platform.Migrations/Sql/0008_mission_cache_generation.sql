CREATE TABLE operations.mission_cache_generation (
    singleton BOOLEAN PRIMARY KEY DEFAULT TRUE CHECK (singleton),
    generation BIGINT NOT NULL CHECK (generation >= 0)
);

INSERT INTO operations.mission_cache_generation (singleton, generation) VALUES (TRUE, 0);

CREATE FUNCTION operations.advance_mission_cache_generation() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
    next_generation BIGINT;
BEGIN
    UPDATE operations.mission_cache_generation
    SET generation = generation + 1
    WHERE singleton
    RETURNING generation INTO STRICT next_generation;

    PERFORM pg_notify('ewewatch_missions_changed', next_generation::text);
    RETURN NULL;
END;
$$;

CREATE TRIGGER missions_cache_generation_changed
AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON operations.missions
FOR EACH STATEMENT EXECUTE FUNCTION operations.advance_mission_cache_generation();
