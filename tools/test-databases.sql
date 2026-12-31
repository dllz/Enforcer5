-- A database for each test process (tools/test.sh, tools/chaos.sh), so they do not wait for each other's advisory
-- locks, which hold for a whole database. Run once with psql as a superuser on the subprod server; running it again
-- changes nothing. Test data only. The owner is the role the tests connect as.
\set ON_ERROR_STOP on

SELECT 'CREATE DATABASE enforcer_test_1 OWNER enforcer_subprod' WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'enforcer_test_1') \gexec
\connect enforcer_test_1
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS pg_trgm;

SELECT 'CREATE DATABASE enforcer_test_2 OWNER enforcer_subprod' WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'enforcer_test_2') \gexec
\connect enforcer_test_2
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS pg_trgm;

SELECT 'CREATE DATABASE enforcer_test_3 OWNER enforcer_subprod' WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'enforcer_test_3') \gexec
\connect enforcer_test_3
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS pg_trgm;

SELECT 'CREATE DATABASE enforcer_test_4 OWNER enforcer_subprod' WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'enforcer_test_4') \gexec
\connect enforcer_test_4
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS pg_trgm;

SELECT 'CREATE DATABASE enforcer_test_5 OWNER enforcer_subprod' WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'enforcer_test_5') \gexec
\connect enforcer_test_5
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS pg_trgm;

SELECT 'CREATE DATABASE enforcer_test_6 OWNER enforcer_subprod' WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'enforcer_test_6') \gexec
\connect enforcer_test_6
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS pg_trgm;
