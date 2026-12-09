-- Mutations that a caller prepared and the app that owns the instance commits later.
CREATE TABLE IF NOT EXISTS storage.instance_mutation_prepared
(
    id UUID PRIMARY KEY,
    instance UUID NOT NULL,
    base_instance_version INT NOT NULL,
    base_process_state_version INT NOT NULL,
    prepared_by TEXT NOT NULL,
    plan_format INT NOT NULL,
    plan JSONB NOT NULL,
    created TIMESTAMPTZ NOT NULL DEFAULT now(),
    expires TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS instance_mutation_prepared_expires
    ON storage.instance_mutation_prepared(expires);

GRANT SELECT,INSERT,UPDATE,REFERENCES,DELETE,TRUNCATE,TRIGGER ON ALL TABLES IN SCHEMA storage TO platform_storage;
GRANT SELECT,INSERT,UPDATE,REFERENCES,DELETE,TRUNCATE,TRIGGER ON ALL TABLES IN SCHEMA storage TO platform_storage_admin;
