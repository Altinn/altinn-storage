CREATE OR REPLACE FUNCTION storage.insert_prepared_instance_mutation(
    _id UUID,
    _instance UUID,
    _baseinstanceversion INT,
    _baseprocessstateversion INT,
    _preparedby TEXT,
    _plan JSONB,
    _expires TIMESTAMPTZ)
    RETURNS void
    LANGUAGE plpgsql
AS $BODY$
BEGIN
    INSERT INTO storage.instance_mutation_prepared
        (id, instance, base_instance_version, base_process_state_version, prepared_by, plan, expires)
    VALUES
        (_id, _instance, _baseinstanceversion, _baseprocessstateversion, _preparedby, _plan, _expires);

    -- Expired prepared mutations are swept a batch at a time as new ones are prepared; their staged
    -- blobs stay detached and go with orphan blob cleanup.
    DELETE FROM storage.instance_mutation_prepared expired
    WHERE expired.id IN (
        SELECT candidate.id
        FROM storage.instance_mutation_prepared candidate
        WHERE candidate.expires < clock_timestamp()
        ORDER BY candidate.expires
        LIMIT 100
        FOR UPDATE SKIP LOCKED);
END;
$BODY$;
