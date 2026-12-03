CREATE OR REPLACE FUNCTION storage.tryreplayinstancemutation_v3(
    IN _idempotencykey UUID,
    IN _instanceguid UUID,
    IN _previousinstanceversion INT,
    IN _currentinstanceversion INT,
    IN _currentprocessstateversion INT)
    RETURNS TABLE (
        createddataelementids TEXT[],
        callerresult TEXT)
    LANGUAGE plpgsql
AS $BODY$
DECLARE
    _producedinstanceversion INT;
    _storedinstanceguid UUID;
    _storedpreviousinstanceversion INT;
BEGIN
    SELECT
        i.instance,
        i.previous_instance_version,
        i.produced_instance_version,
        i.created_data_element_ids,
        i.caller_result
        INTO
            _storedinstanceguid,
            _storedpreviousinstanceversion,
            _producedinstanceversion,
            createddataelementids,
            callerresult
        FROM storage.instance_mutation_idempotency i
        WHERE i.idempotency_key = _idempotencykey;

    IF NOT FOUND
    THEN
        RETURN;
    END IF;

    IF _storedinstanceguid IS DISTINCT FROM _instanceguid
    THEN
        CALL storage.raiseinstancemutationerror(
            'idempotency_key_instance_mismatch',
            _currentinstanceversion,
            _currentprocessstateversion);
    END IF;

    IF _storedpreviousinstanceversion IS DISTINCT FROM _previousinstanceversion
    THEN
        CALL storage.raiseinstancemutationerror(
            'instance_version_mismatch',
            _currentinstanceversion,
            _currentprocessstateversion);
    END IF;

    IF _currentinstanceversion > _producedinstanceversion
    THEN
        CALL storage.raiseinstancemutationerror(
            'instance_already_advanced',
            _currentinstanceversion,
            _currentprocessstateversion);
    END IF;

    RETURN NEXT;
END;
$BODY$;
