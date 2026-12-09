CREATE OR REPLACE FUNCTION storage.read_prepared_instance_mutation(
    _id UUID,
    _instance UUID)
    RETURNS TABLE (
        baseinstanceversion INT,
        baseprocessstateversion INT,
        preparedby TEXT,
        plan JSONB,
        expires TIMESTAMPTZ
    )
    LANGUAGE plpgsql
AS $BODY$
BEGIN
    RETURN QUERY
        SELECT
            prepared.base_instance_version,
            prepared.base_process_state_version,
            prepared.prepared_by,
            prepared.plan,
            prepared.expires
        FROM storage.instance_mutation_prepared prepared
        WHERE prepared.id = _id
            AND prepared.instance = _instance;
END;
$BODY$;
