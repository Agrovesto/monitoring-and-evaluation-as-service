using System.Data;
using Agrovesto.Backend.Infrastructure.DB;
using Microsoft.EntityFrameworkCore;

internal static class Program
{
    private const string CreateOutboxMigration = "20260601140935_added outbox message";
    private const string CreateServiceSchemasMigration = "20261006141000_create_service_schemas";
    private const string AddOutboxMetadataMigration =
        "20261006142000_move_monitoring_evaluation_and_add_outbox_metadata";

    private static readonly HashSet<string> AllowedPendingMigrations =
    [
        CreateOutboxMigration,
        CreateServiceSchemasMigration,
        AddOutboxMetadataMigration
    ];

    private static readonly string[] MonitoringEvaluationTables =
    [
        "MandEActivityTypes",
        "MandESubActivities",
        "MandEFieldDefinitions",
        "MandEFarmActivities",
        "MandEDatasets",
        "MandEDataFieldDefinitions",
        "MandERecords",
        "MandEChartDefinitions"
    ];

    private static readonly string[] BaseOutboxColumns =
    [
        "Id",
        "EventType",
        "Payload",
        "CreatedOn",
        "ProcessedOn",
        "IsProcessed"
    ];

    private static readonly string[] MetadataOutboxColumns =
    [
        "Attempts",
        "LastError",
        "Source"
    ];

    private static async Task<int> Main()
    {
        string? connectionString = null;

        try
        {
            connectionString =
                Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");

            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "ConnectionStrings__DefaultConnection was not supplied to the migration container.");
            }

            var options = new DbContextOptionsBuilder<DataContext>()
                .UseSqlServer(
                    connectionString,
                    sql =>
                    {
                        sql.MigrationsAssembly("Agrovesto.Backend.API");
                        sql.UseNetTopologySuite();
                        sql.EnableRetryOnFailure(
                            maxRetryCount: 5,
                            maxRetryDelay: TimeSpan.FromSeconds(10),
                            errorNumbersToAdd: null);
                        sql.CommandTimeout(300);
                    })
                .Options;

            await using var db = new DataContext(options);

            Console.WriteLine("Checking SQL Server connectivity.");
            if (!await db.Database.CanConnectAsync())
            {
                throw new InvalidOperationException("The migration container cannot connect to the configured SQL Server database.");
            }

            var tableLocations = await ReadTableLocationsAsync(db);
            if (!tableLocations.Contains("dbo.__EFMigrationsHistory"))
            {
                throw new InvalidOperationException(
                    "dbo.__EFMigrationsHistory is missing; automatic migration was blocked for manual database review.");
            }

            var applied = (await db.Database.GetAppliedMigrationsAsync())
                .ToHashSet(StringComparer.Ordinal);
            var pending = (await db.Database.GetPendingMigrationsAsync()).ToArray();

            Console.WriteLine($"Applied EF migration count: {applied.Count}");
            Console.WriteLine($"Pending EF migration count: {pending.Length}");

            if (pending.Length > 0)
            {
                foreach (var migration in pending)
                {
                    Console.WriteLine($"Pending: {migration}");
                }
            }

            // Only migrate through the Outbox metadata migration. Later shared-context
            // migrations move tables owned by other services and must be left to those
            // services' own deployment process.
            var pendingThroughOutboxTarget = pending
                .Where(migration =>
                    StringComparer.Ordinal.Compare(migration, AddOutboxMetadataMigration) <= 0)
                .ToArray();

            var deferredForOtherServices = pending
                .Where(migration =>
                    StringComparer.Ordinal.Compare(migration, AddOutboxMetadataMigration) > 0)
                .ToArray();

            if (deferredForOtherServices.Length > 0)
            {
                Console.WriteLine(
                    $"Deferring {deferredForOtherServices.Length} later shared-context migration(s) to their owning services.");
                foreach (var migration in deferredForOtherServices)
                {
                    Console.WriteLine($"Deferred: {migration}");
                }
            }

            var unrelated = pendingThroughOutboxTarget
                .Where(migration => !AllowedPendingMigrations.Contains(migration))
                .ToArray();

            if (unrelated.Length > 0)
            {
                Console.Error.WriteLine(
                    "Migration blocked: an unapproved migration before the Outbox target is pending. No schema changes were applied.");
                foreach (var migration in unrelated)
                {
                    Console.Error.WriteLine($"Blocked pending migration: {migration}");
                }

                return 20;
            }

            if (applied.Contains(AddOutboxMetadataMigration) &&
                pendingThroughOutboxTarget.Length > 0)
            {
                throw new InvalidOperationException(
                    "EF history is inconsistent: an earlier migration is pending even though the Outbox target migration is recorded.");
            }

            if (applied.Contains(AddOutboxMetadataMigration) &&
                !applied.Contains(CreateOutboxMigration))
            {
                throw new InvalidOperationException(
                    "EF history is inconsistent: the Outbox metadata migration is recorded without the Outbox creation migration.");
            }

            var outboxExists = tableLocations.Contains("dbo.OutboxMessages");

            if (pending.Contains(CreateOutboxMigration, StringComparer.Ordinal) && outboxExists)
            {
                throw new InvalidOperationException(
                    "dbo.OutboxMessages exists but its EF creation migration is not recorded. Manual schema reconciliation is required; the migration was not run.");
            }

            if (applied.Contains(CreateOutboxMigration) && !outboxExists)
            {
                throw new InvalidOperationException(
                    "EF history records the Outbox creation migration, but dbo.OutboxMessages is missing.");
            }

            if (pending.Contains(AddOutboxMetadataMigration, StringComparer.Ordinal))
            {
                if (!applied.Contains(CreateOutboxMigration) &&
                    !pending.Contains(CreateOutboxMigration, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException(
                        "The Outbox metadata migration is pending without its prerequisite creation migration.");
                }

                if (applied.Contains(CreateOutboxMigration))
                {
                    var columns = await ReadOutboxColumnsAsync(db);
                    RequireColumns(columns, BaseOutboxColumns, "base Outbox schema");

                    var alreadyAdded = MetadataOutboxColumns
                        .Where(columns.Contains)
                        .ToArray();

                    if (alreadyAdded.Length > 0)
                    {
                        throw new InvalidOperationException(
                            "Outbox metadata columns already exist but the metadata migration is not recorded: " +
                            string.Join(", ", alreadyAdded));
                    }
                }

                foreach (var table in MonitoringEvaluationTables)
                {
                    if (!tableLocations.Contains($"dbo.{table}") ||
                        tableLocations.Contains($"monitoring_evaluation.{table}"))
                    {
                        throw new InvalidOperationException(
                            $"Cannot safely apply the M&E schema migration: expected dbo.{table} to exist and monitoring_evaluation.{table} not to exist.");
                    }
                }
            }

            if (applied.Contains(AddOutboxMetadataMigration))
            {
                await VerifyOutboxSchemaAsync(db, tableLocations);
            }

            if (pendingThroughOutboxTarget.Length == 0)
            {
                Console.WriteLine("No pending migrations through the Outbox target. Validating the live schema.");
            }
            else
            {
                Console.WriteLine(
                    $"Applying only the pending migrations through {AddOutboxMetadataMigration}.");
                await db.Database.MigrateAsync(AddOutboxMetadataMigration);
            }

            var appliedAfter = (await db.Database.GetAppliedMigrationsAsync())
                .ToHashSet(StringComparer.Ordinal);

            if (!appliedAfter.Contains(CreateOutboxMigration) ||
                !appliedAfter.Contains(CreateServiceSchemasMigration) ||
                !appliedAfter.Contains(AddOutboxMetadataMigration))
            {
                throw new InvalidOperationException(
                    "The expected Outbox migration IDs are not both recorded after migration.");
            }

            var finalLocations = await ReadTableLocationsAsync(db);
            await VerifyOutboxSchemaAsync(db, finalLocations);

            foreach (var table in MonitoringEvaluationTables)
            {
                if (!finalLocations.Contains($"monitoring_evaluation.{table}"))
                {
                    throw new InvalidOperationException(
                        $"Post-migration verification failed: monitoring_evaluation.{table} is missing.");
                }
            }

            Console.WriteLine(
                "Outbox table, metadata columns, index, M&E table schema, schema prerequisite, and EF history verified.");
            Console.WriteLine("Database migration step completed successfully.");
            return 0;
        }
        catch (Exception exception)
        {
            var detail = exception.Message;
            if (!string.IsNullOrEmpty(connectionString))
            {
                detail = detail.Replace(
                    connectionString,
                    "[redacted connection string]",
                    StringComparison.Ordinal);
            }

            Console.Error.WriteLine(
                $"Moneval database migration failed: {exception.GetType().Name}: {detail}");
            return 1;
        }
    }

    private static async Task<HashSet<string>> ReadTableLocationsAsync(DataContext db)
    {
        const string sql = """
            SELECT s.name + N'.' + t.name
            FROM sys.tables AS t
            INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id;
            """;

        return await QueryStringSetAsync(db, sql);
    }

    private static async Task<HashSet<string>> ReadOutboxColumnsAsync(DataContext db)
    {
        const string sql = """
            SELECT c.name
            FROM sys.columns AS c
            INNER JOIN sys.tables AS t ON t.object_id = c.object_id
            INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            WHERE s.name = N'dbo' AND t.name = N'OutboxMessages';
            """;

        return await QueryStringSetAsync(db, sql);
    }

    private static async Task<HashSet<string>> ReadOutboxIndexesAsync(DataContext db)
    {
        const string sql = """
            SELECT i.name
            FROM sys.indexes AS i
            INNER JOIN sys.tables AS t ON t.object_id = i.object_id
            INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            WHERE s.name = N'dbo'
              AND t.name = N'OutboxMessages'
              AND i.name IS NOT NULL;
            """;

        return await QueryStringSetAsync(db, sql);
    }

    private static async Task<HashSet<string>> QueryStringSetAsync(
        DataContext db,
        string sql)
    {
        var connection = db.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;

        if (openedHere)
        {
            await db.Database.OpenConnectionAsync();
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = 60;

            await using var reader = await command.ExecuteReaderAsync();
            var values = new HashSet<string>(StringComparer.Ordinal);

            while (await reader.ReadAsync())
            {
                if (!reader.IsDBNull(0))
                {
                    values.Add(reader.GetString(0));
                }
            }

            return values;
        }
        finally
        {
            if (openedHere)
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    private static async Task VerifyOutboxSchemaAsync(
        DataContext db,
        HashSet<string> tableLocations)
    {
        if (!tableLocations.Contains("dbo.OutboxMessages"))
        {
            throw new InvalidOperationException("Post-migration verification failed: dbo.OutboxMessages is missing.");
        }

        var columns = await ReadOutboxColumnsAsync(db);
        RequireColumns(columns, BaseOutboxColumns, "Outbox schema");
        RequireColumns(columns, MetadataOutboxColumns, "Outbox metadata schema");

        var indexes = await ReadOutboxIndexesAsync(db);
        if (!indexes.Contains("IX_OutboxMessages_Source_IsProcessed_CreatedOn"))
        {
            throw new InvalidOperationException(
                "Post-migration verification failed: IX_OutboxMessages_Source_IsProcessed_CreatedOn is missing.");
        }
    }

    private static void RequireColumns(
        HashSet<string> actual,
        IEnumerable<string> required,
        string schemaDescription)
    {
        var missing = required.Where(column => !actual.Contains(column)).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"The {schemaDescription} is incomplete. Missing columns: {string.Join(", ", missing)}.");
        }
    }
}
