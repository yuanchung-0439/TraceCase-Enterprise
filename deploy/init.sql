-- Run once by the PostgreSQL administrator, before the first migration.
-- The owner changes the schema. The API signs in as tracecase_app and cannot rewrite the audit log.
\set ON_ERROR_STOP on
create role tracecase_owner login password :'owner_password';
create role tracecase_app login password :'app_password';
create database tracecase owner tracecase_owner;
\connect tracecase
create extension if not exists pg_trgm;
alter default privileges for role tracecase_owner in schema public
  grant select, insert, update, delete on tables to tracecase_app;
alter default privileges for role tracecase_owner in schema public
  grant usage, select on sequences to tracecase_app;
