#!/bin/sh
# Sets the two tablegate roles' passwords from the environment, when the official postgres image
# first creates the database. compose.yaml passes made-up demo values; use your own anywhere else.
set -eu

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
    -v reader_password="$TABLEGATE_READER_PASSWORD" \
    -v app_password="$TABLEGATE_APP_PASSWORD" <<'SQL'
ALTER ROLE tablegate_reader PASSWORD :'reader_password';
ALTER ROLE tablegate_app PASSWORD :'app_password';
SQL
