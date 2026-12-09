CREATE OR REPLACE FUNCTION storage.delete_prepared_instance_mutation(
    _id UUID,
    _instance UUID)
    RETURNS BOOLEAN
    LANGUAGE plpgsql
AS $BODY$
BEGIN
    DELETE FROM storage.instance_mutation_prepared prepared
    WHERE prepared.id = _id
        AND prepared.instance = _instance;

    RETURN FOUND;
END;
$BODY$;
