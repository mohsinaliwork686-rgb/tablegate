-- tablegate's two roles and its own records.
--
-- tablegate_reader runs the assistant's queries. It can SELECT the assistant views and nothing
-- else: no write privilege anywhere, no access to the shop schema, nothing it can create. That is
-- the boundary. The settings below (read-only by default, a statement timeout) are seatbelts: the
-- role could change them for itself with SET, which is why tablegate's own check refuses SET.
--
-- tablegate_app writes the audit log and proposals. It can insert and read them, never change or
-- delete them, and it can't see the shop's data at all.
--
-- Passwords are set separately (05-passwords.sh in Docker, the test fixture in tests).

CREATE ROLE tablegate_reader LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS
    CONNECTION LIMIT 20;
CREATE ROLE tablegate_app LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS
    CONNECTION LIMIT 10;

ALTER ROLE tablegate_reader SET default_transaction_read_only = on;
ALTER ROLE tablegate_reader SET statement_timeout = '3s';
ALTER ROLE tablegate_reader SET idle_in_transaction_session_timeout = '10s';
ALTER ROLE tablegate_reader SET search_path = assistant;
ALTER ROLE tablegate_reader SET temp_file_limit = '64MB';
ALTER ROLE tablegate_reader SET work_mem = '8MB';

-- By default every role may connect and create temporary tables. Take that away and give CONNECT
-- back to the two roles that need it.
DO $$
BEGIN
    EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC', current_database());
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO tablegate_reader, tablegate_app', current_database());
END
$$;

REVOKE ALL ON SCHEMA public FROM PUBLIC;

GRANT USAGE ON SCHEMA assistant TO tablegate_reader;
GRANT SELECT ON ALL TABLES IN SCHEMA assistant TO tablegate_reader;

-- Built-in functions every role may call by default that an assistant has no business with: sleeping,
-- signalling other sessions, changing settings mid-query, notifying listeners, running SQL written
-- inside a string, and taking session-level advisory locks (which outlive the query on a pooled
-- connection). On a shared database, check nothing else relies on PUBLIC for these.
REVOKE EXECUTE ON FUNCTION
    pg_advisory_lock(bigint),
    pg_advisory_lock(integer, integer),
    pg_advisory_lock_shared(bigint),
    pg_advisory_lock_shared(integer, integer),
    pg_try_advisory_lock(bigint),
    pg_try_advisory_lock(integer, integer),
    pg_try_advisory_lock_shared(bigint),
    pg_try_advisory_lock_shared(integer, integer),
    pg_sleep(double precision),
    pg_sleep_for(interval),
    pg_sleep_until(timestamp with time zone),
    pg_cancel_backend(integer),
    pg_terminate_backend(integer, bigint),
    set_config(text, text, boolean),
    pg_notify(text, text),
    query_to_xml(text, boolean, boolean, text),
    query_to_xmlschema(text, boolean, boolean, text),
    query_to_xml_and_xmlschema(text, boolean, boolean, text)
FROM PUBLIC;

CREATE SCHEMA tablegate AUTHORIZATION quillbrook_owner;

SET ROLE quillbrook_owner;

CREATE TABLE tablegate.audit_log (
    audit_id    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    at          timestamptz    NOT NULL DEFAULT clock_timestamp(),
    transport   text           NOT NULL,
    client      text,
    tool        text           NOT NULL,
    arguments   jsonb,
    outcome     text           NOT NULL CHECK (outcome IN ('ok', 'blocked', 'error')),
    layer       text,
    rule        text,
    message     text,
    row_count   integer,
    truncated   boolean,
    duration_ms numeric(10, 2) NOT NULL
);

CREATE TABLE tablegate.proposals (
    proposal_id    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    at             timestamptz NOT NULL DEFAULT clock_timestamp(),
    summary        text        NOT NULL,
    sql            text,
    statement_kind text,
    transport      text        NOT NULL,
    client         text
);

CREATE TABLE tablegate.proposal_decisions (
    proposal_id bigint      PRIMARY KEY REFERENCES tablegate.proposals,
    at          timestamptz NOT NULL DEFAULT clock_timestamp(),
    decision    text        NOT NULL CHECK (decision IN ('approved', 'rejected')),
    decided_by  text        NOT NULL,
    note        text
);

-- Append-only for everyone short of a superuser who drops the trigger.
CREATE FUNCTION tablegate.refuse_change() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    RAISE EXCEPTION 'tablegate.% is append-only: % refused', TG_TABLE_NAME, TG_OP
        USING ERRCODE = 'insufficient_privilege';
END
$$;

-- Statement-level, so they refuse every UPDATE, DELETE and TRUNCATE, even one that matches no rows.
CREATE TRIGGER append_only BEFORE UPDATE OR DELETE OR TRUNCATE ON tablegate.audit_log
    FOR EACH STATEMENT EXECUTE FUNCTION tablegate.refuse_change();
CREATE TRIGGER append_only BEFORE UPDATE OR DELETE OR TRUNCATE ON tablegate.proposals
    FOR EACH STATEMENT EXECUTE FUNCTION tablegate.refuse_change();
CREATE TRIGGER append_only BEFORE UPDATE OR DELETE OR TRUNCATE ON tablegate.proposal_decisions
    FOR EACH STATEMENT EXECUTE FUNCTION tablegate.refuse_change();

GRANT USAGE ON SCHEMA tablegate TO tablegate_app;
GRANT SELECT, INSERT ON tablegate.audit_log, tablegate.proposals, tablegate.proposal_decisions TO tablegate_app;

RESET ROLE;
