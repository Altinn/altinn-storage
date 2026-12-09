CREATE OR REPLACE FUNCTION storage.insert_prepared_instance_mutation(
    _id UUID,
    _instance UUID,
    _baseinstanceversion INT,
    _baseprocessstateversion INT,
    _preparedby TEXT,
    _planformat INT,
    _plan JSONB,
    _expires TIMESTAMPTZ)
    RETURNS void
    LANGUAGE plpgsql
AS $BODY$
BEGIN
    -- _planformat names the shape of _plan, which holds storage.applyinstancemutation_v3's element
    -- input. A Storage that stores another shape uses another format, and a commit treats a plan in a
    -- format it does not know as gone.
    INSERT INTO storage.instance_mutation_prepared
        (id, instance, base_instance_version, base_process_state_version, prepared_by, plan_format, plan, expires)
    VALUES
        (_id, _instance, _baseinstanceversion, _baseprocessstateversion, _preparedby, _planformat, _plan, _expires);
END;
$BODY$;
