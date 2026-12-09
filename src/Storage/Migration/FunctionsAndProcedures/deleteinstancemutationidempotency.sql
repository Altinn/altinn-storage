CREATE OR REPLACE FUNCTION storage.deleteinstancemutationidempotency(_createdbefore TIMESTAMPTZ, _batchsize INT)
    RETURNS INT
    LANGUAGE 'plpgsql'
AS $BODY$
DECLARE
    _deleteCount INTEGER;
    _preparedDeleteCount INTEGER;
BEGIN
    DELETE FROM storage.instance_mutation_idempotency
        WHERE ctid IN (
            SELECT ctid
            FROM storage.instance_mutation_idempotency
            WHERE created < _createdbefore
            LIMIT _batchsize
        );
    GET DIAGNOSTICS _deleteCount = ROW_COUNT;

    -- An expired prepared mutation can no longer be committed. Its staged blobs stay detached and
    -- go with orphan blob cleanup.
    DELETE FROM storage.instance_mutation_prepared
        WHERE ctid IN (
            SELECT ctid
            FROM storage.instance_mutation_prepared
            WHERE expires < clock_timestamp()
            LIMIT _batchsize
        );
    GET DIAGNOSTICS _preparedDeleteCount = ROW_COUNT;

    RETURN _deleteCount + _preparedDeleteCount;
END;
$BODY$;
