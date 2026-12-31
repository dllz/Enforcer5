using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;

namespace Enforcer5.Tests.Storage
{
    [TestClass]
    public class SchemaModelTests
    {
        private static EnforcerDbContext CreateContext() =>
            EnforcerDbContextFactory.Create("Host=localhost;Database=unused;Username=unused");

        [TestMethod]
        public void Model_HoldsOnlyTheTablesRolledOutSoFar()
        {
            using var context = CreateContext();
            var tables = context.Model.GetEntityTypes().Select(e => e.GetTableName()).OrderBy(t => t).ToArray();
            CollectionAssert.AreEqual(new[]
            {
                "account_profile_flags", "allowed_content", "banned_media", "batch_items", "batches", "bot_bans", "bot_events", "channel_profiles", "channel_reputation", "custom_commands", "custom_emoji", "detection_adjustments", "detection_near_misses", "detection_policies", "detections", "domain_reputation", "global_bots", "global_role_assignments", "global_sanctions", "group_account_links", "group_bots", "group_command_menus", "group_content_items", "group_elevation_blocks", "group_entitlements", "group_filters", "group_joins", "group_members", "group_mutes", "group_role_assignments", "group_settings",
                "group_stats", "group_user_preferences", "groups", "media_scores", "member_labels", "member_pointers", "member_signals", "member_trust_overrides", "message_fingerprints", "nsfw_emoji_sets",
                "profile_scans", "raid_events", "raid_incidents", "recovery_items", "recovery_offers", "report_actions", "report_admin_optouts", "report_copies", "reports", "sanctions",
                "storage_imports", "telegram_account_profiles", "telegram_accounts",
                "telegram_chat_profiles", "telegram_chats", "tempban_schedule", "user_identity_links", "users",
                "warning_balances", "warning_events"
            }, tables);
        }

        [TestMethod]
        public void Migrations_MatchTheModel()
        {
            // Fails when the model was changed without adding a migration for it.
            using var context = CreateContext();
            Assert.IsFalse(context.Database.HasPendingModelChanges(),
                "The model has changes no migration covers: run dotnet ef migrations add.");
        }

        [TestMethod]
        public void Sanctions_UseTheApprovedKindsAndStatuses()
        {
            using var context = CreateContext();
            var model = context.GetService<IDesignTimeModel>().Model;
            var sanctions = model.FindEntityType(typeof(SanctionEntity));
            var checks = sanctions.GetCheckConstraints().ToDictionary(c => c.Name, c => c.Sql);
            Assert.AreEqual("kind IN ('ban', 'kick', 'mute', 'tempban', 'tempmute')", checks["sanctions_kind_check"]);
            Assert.AreEqual("status IN ('active', 'due', 'revoked', 'completed')", checks["sanctions_status_check"]);
            Assert.AreEqual("sanction_id", sanctions.FindProperty(nameof(SanctionEntity.SanctionId)).GetColumnName());
        }

        [TestMethod]
        public void Warnings_UseTheApprovedTypesAndOperations()
        {
            using var context = CreateContext();
            var model = context.GetService<IDesignTimeModel>().Model;
            var events = model.FindEntityType(typeof(WarningEventEntity)).GetCheckConstraints().ToDictionary(c => c.Name, c => c.Sql);
            Assert.AreEqual("warning_type IN ('standard', 'prewarning', 'media')", events["warning_events_type_check"]);
            Assert.AreEqual("operation IN ('add', 'remove', 'reset', 'decay')", events["warning_events_operation_check"]);
            var balances = model.FindEntityType(typeof(WarningBalanceEntity)).GetCheckConstraints().ToDictionary(c => c.Name, c => c.Sql);
            Assert.AreEqual("active_quantity >= 0 AND lifetime_quantity >= 0", balances["warning_balances_quantity_check"]);
        }
    }

    /// <summary>
    /// Runs against a real PostgreSQL when ENFORCER_TEST_POSTGRES holds a connection string, each
    /// test in a schema of its own that is dropped afterwards. Without it the tests are skipped
    /// (inconclusive), which is what happens in the Docker build: no database there.
    /// </summary>
    internal static class TestPostgres
    {
        internal const string ConnectionVariable = "ENFORCER_TEST_POSTGRES";

        /// <summary>A database for this test process alone, by name (tools/test.sh and tools/chaos.sh set it).</summary>
        internal const string DatabaseVariable = "ENFORCER_TEST_DATABASE";

        private static readonly Lazy<Task<string>> Base = new(ResolveBaseAsync);

        private static Task<string> BaseAsync() => Base.Value;

        // The repositories' advisory locks hold for a whole database, whatever the schema, so test processes sharing one
        // wait for each other (2026-12-31: 1 to 2 connections at any moment). Where the process's own database exists
        // (tools/test-databases.sql) its schemas go there, else in the shared one.
        private static async Task<string> ResolveBaseAsync()
        {
            var shared = Environment.GetEnvironmentVariable(ConnectionVariable);
            var own = Environment.GetEnvironmentVariable(DatabaseVariable);
            if (string.IsNullOrWhiteSpace(shared) || string.IsNullOrWhiteSpace(own)) return shared;
            await using var connection = new NpgsqlConnection(Unpooled(shared));
            await connection.OpenAsync();
            var usable = await connection.ExecuteScalarAsync<bool>(
                "SELECT coalesce((SELECT has_database_privilege(oid, 'CREATE') FROM pg_database WHERE datname = @own), false)", new { own });
            // For the script's summary: which of its processes had one.
            if (Environment.GetEnvironmentVariable(DatabaseVariable + "_NOTE") is { Length: > 0 } note)
                await System.IO.File.WriteAllTextAsync(note, usable ? "own\n" : "shared\n");
            return usable ? new NpgsqlConnectionStringBuilder(shared) { Database = own }.ConnectionString : shared;
        }

        internal static async Task<string> CreateSchemaAsync()
        {
            var baseConnection = await BaseAsync();
            if (string.IsNullOrWhiteSpace(baseConnection))
                Assert.Inconclusive($"Set {ConnectionVariable} to run the PostgreSQL tests.");
            var schema = $"enforcer_test_{Guid.NewGuid():N}";
            await using var admin = new NpgsqlConnection(Unpooled(baseConnection));
            await admin.OpenAsync();
            await admin.ExecuteAsync($"CREATE SCHEMA \"{schema}\"");
            // synchronous_commit off: the test data is thrown away, and on subprod's disk waiting for
            // each commit to be flushed costs 250-800 ms (measured 2026-10-26), against 3 ms without.
            return new NpgsqlConnectionStringBuilder(Unpooled(baseConnection))
            {
                SearchPath = schema,
                Options = "-c synchronous_commit=off",
                IncludeErrorDetail = true
            }.ConnectionString;
        }

        // Each schema is its own connection string and so its own pool, and pooled connections stay
        // open after the test. Subprod caps the role's connections, so tests do not pool.
        private static string Unpooled(string connectionString) =>
            new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

        // Migrated schemas handed back by tests, emptied and ready for the next one. Migrating a
        // fresh schema for every test took most of each harness scenario's time.
        private static readonly System.Collections.Concurrent.ConcurrentBag<string> Migrated = new();
        private static readonly System.Collections.Concurrent.ConcurrentBag<string> AllMigrated = new();

        /// <summary>
        /// A schema with every migration applied and no rows, for a test to use and hand back with
        /// <see cref="ReleaseMigratedAsync"/>. Reused across tests; dropped when the run ends.
        /// Skips the test without a database, like <see cref="CreateSchemaAsync"/>.
        /// </summary>
        internal static async Task<string> MigratedSchemaAsync()
        {
            if (Migrated.TryTake(out var reused)) return reused;
            var connectionString = await CreateSchemaAsync();
            AllMigrated.Add(connectionString);
            await BuildAsync(connectionString);
            return connectionString;
        }

        /// <summary>
        /// Runs every migration as one script in one transaction. <see cref="SchemaMigrationRunner"/> takes a lock on the
        /// whole database, so the test processes, each with a schema of its own, waited for one another: up to 20 s at
        /// the start of a run. SchemaMigrationTests runs the real thing and checks that both give the same schema.
        /// </summary>
        internal static async Task BuildAsync(string connectionString)
        {
            await using var context = EnforcerDbContextFactory.Create(connectionString);
            var script = context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>()
                .GenerateScript(options: Microsoft.EntityFrameworkCore.Migrations.MigrationsSqlGenerationOptions.NoTransactions);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync(script, transaction: transaction, commandTimeout: 120);
            await transaction.CommitAsync();
        }

        /// <summary>
        /// Empties a schema from <see cref="MigratedSchemaAsync"/> and keeps it for the next test: deletes the rows
        /// of the tables that hold any, those referring to others first, and restarts the sequences that were
        /// used. TRUNCATE of every table took 0.55 to 0.7 s a test on subprod (2026-11-04, about 45 tables;
        /// TRUNCATE ... CASCADE of only the filled ones as long, since nearly every table refers to the account
        /// tables), most of each harness scenario's time; deleting the few rows a test writes takes milliseconds.
        /// </summary>
        internal static async Task ReleaseMigratedAsync(string connectionString)
        {
            var schema = new NpgsqlConnectionStringBuilder(connectionString).SearchPath;
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                var tables = _tables ??= await TablesInDeleteOrderAsync(connection, schema);
                if (tables.Count > 0)
                {
                    var filled = (await connection.QueryAsync<string>(string.Join(" UNION ALL ",
                        tables.Select(t => $"SELECT '{t.Replace("'", "''")}' WHERE EXISTS (SELECT 1 FROM {t})")))).ToHashSet();
                    var used = (await connection.QueryAsync<string>(
                        "SELECT quote_ident(sequencename) FROM pg_sequences WHERE schemaname = @schema AND last_value IS NOT NULL",
                        new { schema })).ToList();
                    var reset = tables.Where(filled.Contains).Select(t => $"DELETE FROM {t}")
                        .Concat(used.Select(q => $"ALTER SEQUENCE {q} RESTART")).ToList();
                    if (reset.Count > 0) await connection.ExecuteAsync(string.Join("; ", reset));
                }
            }
            Migrated.Add(connectionString);
        }

        // Every migrated schema has the same tables: read once, those referring to others before them.
        private static List<string> _tables;

        private static async Task<List<string>> TablesInDeleteOrderAsync(NpgsqlConnection connection, string schema)
        {
            var tables = (await connection.QueryAsync<string>(
                "SELECT table_name FROM information_schema.tables " +
                "WHERE table_schema = @schema AND table_type = 'BASE TABLE' AND table_name <> '__EFMigrationsHistory'",
                new { schema })).ToList();
            var refers = (await connection.QueryAsync<(string From, string To)>(
                "SELECT c.conrelid::regclass::text, c.confrelid::regclass::text FROM pg_constraint c " +
                "JOIN pg_namespace n ON n.oid = c.connamespace WHERE c.contype = 'f' AND n.nspname = @schema",
                new { schema }))
                .Select(r => (From: Bare(r.From), To: Bare(r.To))).Where(r => r.From != r.To).ToList();
            // Depth-first: a table goes after every table that refers to it.
            var ordered = new List<string>();
            var seen = new HashSet<string>();
            void Visit(string table)
            {
                if (!seen.Add(table)) return;
                foreach (var from in refers.Where(r => r.To == table).Select(r => r.From)) Visit(from);
                ordered.Add(table);
            }
            foreach (var table in tables) Visit(table);
            return ordered.Where(tables.Contains).Select(t => "\"" + t.Replace("\"", "\"\"") + "\"").ToList();
        }

        // regclass text is schema-qualified (and quoted) only when off the search path; ours is on it.
        private static string Bare(string regclass) => regclass.Split('.').Last().Trim('"');

        /// <summary>Drops every reused schema. Called once the test run is over.</summary>
        internal static async Task DropMigratedAsync()
        {
            while (AllMigrated.TryTake(out var connectionString))
            {
                try { await DropSchemaAsync(connectionString); } catch { /* the run is over either way */ }
            }
        }

        internal static async Task DropSchemaAsync(string connectionString)
        {
            var schema = new NpgsqlConnectionStringBuilder(connectionString).SearchPath;
            await using var admin = new NpgsqlConnection(Unpooled(await BaseAsync()));
            await admin.OpenAsync();
            await admin.ExecuteAsync($"DROP SCHEMA \"{schema}\" CASCADE");
        }
    }

    [TestClass]
    public class SchemaMigrationTests
    {
        [TestMethod]
        public async Task Apply_CreatesTheSchema_AndIsIdempotent()
        {
            var connectionString = await TestPostgres.CreateSchemaAsync();
            try
            {
                await SchemaMigrationRunner.ApplyAsync(connectionString);
                await SchemaMigrationRunner.ApplyAsync(connectionString);

                await using var database = new PostgresDatabase(connectionString);
                await using var connection = await database.OpenConnectionAsync();
                var schema = new NpgsqlConnectionStringBuilder(connectionString).SearchPath;
                var tables = (await connection.QueryAsync<string>(
                    "SELECT table_name FROM information_schema.tables WHERE table_schema = @schema",
                    new { schema })).ToHashSet();
                Assert.IsTrue(tables.Contains("sanctions"));
                Assert.IsTrue(tables.Contains("telegram_accounts"));

                await using var context = EnforcerDbContextFactory.Create(connectionString);
                var applied = (await connection.QueryAsync<string>(
                    "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\"")).ToHashSet();
                Assert.IsTrue(context.Database.GetMigrations().ToHashSet().SetEquals(applied));
            }
            finally
            {
                await TestPostgres.DropSchemaAsync(connectionString);
            }
        }

        [TestMethod]
        public async Task TheSchemaTestsUse_IsTheOneMigrationsMake()
        {
            var migrated = await TestPostgres.CreateSchemaAsync();
            var built = await TestPostgres.CreateSchemaAsync();
            try
            {
                await SchemaMigrationRunner.ApplyAsync(migrated);
                await TestPostgres.BuildAsync(built);
                var expected = await DescribeAsync(migrated);
                Assert.IsTrue(expected.Count > 500, "The schema was not read.");
                CollectionAssert.AreEqual(expected, await DescribeAsync(built));
            }
            finally
            {
                await TestPostgres.DropSchemaAsync(migrated);
                await TestPostgres.DropSchemaAsync(built);
            }
        }

        // Every column, constraint, index, sequence and applied migration, without the schema's own name.
        private static async Task<List<string>> DescribeAsync(string connectionString)
        {
            var schema = new NpgsqlConnectionStringBuilder(connectionString).SearchPath;
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            return (await connection.QueryAsync<string>(@"
SELECT line FROM (
    SELECT concat_ws(' ', 'column', table_name, ordinal_position, column_name, udt_name, is_nullable, column_default, is_identity,
        character_maximum_length, generation_expression) AS line FROM information_schema.columns WHERE table_schema = @schema
    UNION ALL
    SELECT concat_ws(' ', 'constraint', conrelid::regclass, conname, pg_get_constraintdef(oid)) FROM pg_constraint
        WHERE connamespace = @schema::regnamespace
    UNION ALL SELECT concat_ws(' ', 'index', indexdef) FROM pg_indexes WHERE schemaname = @schema
    UNION ALL SELECT concat_ws(' ', 'sequence', sequencename, start_value, increment_by) FROM pg_sequences WHERE schemaname = @schema
    UNION ALL SELECT concat_ws(' ', 'migration', ""MigrationId"") FROM ""__EFMigrationsHistory""
) all_lines ORDER BY line COLLATE ""C""", new { schema })).Select(l => l.Replace(schema, "schema")).ToList();
        }

        [TestMethod]
        public async Task Apply_RefusesTablesWithoutMigrationHistory()
        {
            var connectionString = await TestPostgres.CreateSchemaAsync();
            try
            {
                await using (var database = new PostgresDatabase(connectionString))
                await using (var connection = await database.OpenConnectionAsync())
                    await connection.ExecuteAsync("CREATE TABLE sanctions (id int)");

                await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                    () => SchemaMigrationRunner.ApplyAsync(connectionString));
            }
            finally
            {
                await TestPostgres.DropSchemaAsync(connectionString);
            }
        }
    }
}
