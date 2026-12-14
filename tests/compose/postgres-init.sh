#!/bin/sh
# Runs once, when the container's data folder is created: the role and database the integration tests log in as.
# CREATEROLE because the tests make and drop a SELECT-only role of their own.
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname postgres -v pw="$DBMCP_TEST_PASSWORD" <<'SQL'
CREATE ROLE dbmcp_test LOGIN CREATEROLE PASSWORD :'pw';
CREATE DATABASE dbmcp_test OWNER dbmcp_test;
SQL
