using System.Data;
using Agrovesto.Backend.Infrastructure.DB;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

internal static class Program
{
    private const string BaselineMigration =
        "20261220100000_moneval_existing_m_and_e_baseline";
    private const string MoveAndOutboxMigration =
        "20261220101000_move_moneval_m_and_e_and_create_outbox";
    private const string ExpectedSharedDatabaseName = "nomaosdb";
    private const string ExpectedMonevalDatabaseName = "moneval";

    private static readonly string[] ExpectedMonevalMigrations =
    [
        BaselineMigration,
        MoveAndOutboxMigration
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

    private static readonly string[] RequiredOutboxColumns =
    [
        "Id",
        "EventType",
        "Payload",
        "CreatedOn",
        "ProcessedOn",
        "IsProcessed",
        "Attempts",
        "LastError",
        "Source"
    ];

    private static async Task<int> Main()
    {
        var sharedConnectionString =
            Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");
        var monevalConnectionString =
            Environment.GetEnvironmentVariable("ConnectionStrings__MonevalConnection");

        try
        {
            if (string.IsNullOrWhiteSpace(sharedConnectionString))
            {
                throw new InvalidOperationException(
                    "ConnectionStrings__DefaultConnection was not supplied. It must target the shared Nomaos database.");
            }

            if (string.IsNullOrWhiteSpace(monevalConnectionString))
            {
                throw new InvalidOperationException(
                    "ConnectionStrings__MonevalConnection was not supplied. It must target the dedicated Moneval database.");
            }

            Console.WriteLine("Checking the shared Nomaos database required by identity and tenant authorization.");
            var sharedDatabaseName = await ValidateSharedDatabaseAsync(sharedConnectionString);

            var options = new DbContextOptionsBuilder<MonevalDataContext>()
                .UseSqlServer(
                    monevalConnectionString,
                    sql =>
                    {
                        sql.MigrationsAssembly("Agrovesto.Backend.MonitoringEvaluation.API");
                        sql.EnableRetryOnFailure(
                            maxRetryCount: 5,
                            maxRetryDelay: TimeSpan.FromSeconds(10),
                            errorNumbersToAdd: null);
                        sql.CommandTimeout(300);
                    })
                .Options;

            await using var db = new MonevalDataContext(options);

            Console.WriteLine("Checking the dedicated Moneval SQL Server database.");
            if (!await db.Database.CanConnectAsync())
            {
                throw new InvalidOperationException(
                    "The migrator cannot connect to ConnectionStrings__MonevalConnection.");
            }

            var monevalDatabaseName = await ReadDatabaseNameAsync(db);

            if (!string.Equals(
                    sharedDatabaseName,
                    ExpectedSharedDatabaseName,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"ConnectionStrings__DefaultConnection must resolve to the staging shared database '{ExpectedSharedDatabaseName}', not '{sharedDatabaseName}'.");
            }

            if (!string.Equals(
                    monevalDatabaseName,
                    ExpectedMonevalDatabaseName,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"ConnectionStrings__MonevalConnection must resolve to the dedicated staging database '{ExpectedMonevalDatabaseName}', not '{monevalDatabaseName}'.");
            }

            if (string.Equals(sharedDatabaseName, monevalDatabaseName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The shared and Moneval connection strings resolve to the same database. " +
                    "DefaultConnection must target the shared Nomaos database; MonevalConnection must target the dedicated Moneval database.");
            }

            Console.WriteLine($"Shared dependency database: {sharedDatabaseName}");
            Console.WriteLine($"Dedicated Moneval database: {monevalDatabaseName}");

            var discoveredMigrations = db.Database.GetMigrations().ToArray();
            if (!discoveredMigrations.SequenceEqual(ExpectedMonevalMigrations, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    "Unexpected migrations were discovered for MonevalDataContext. " +
                    "The Moneval migration assembly must contain only its guarded baseline and dedicated schema migration.");
            }

            var applied = (await db.Database.GetAppliedMigrationsAsync())
                .ToHashSet(StringComparer.Ordinal);

            var unexpectedApplied = applied
                .Where(migration => !ExpectedMonevalMigrations.Contains(migration, StringComparer.Ordinal))
                .ToArray();

            if (unexpectedApplied.Length > 0)
            {
                throw new InvalidOperationException(
                    "The dedicated Moneval history contains unexpected migration IDs: " +
                    string.Join(", ", unexpectedApplied));
            }

            Console.WriteLine($"Applied Moneval migration count: {applied.Count}");
            var pending = ExpectedMonevalMigrations
                .Where(migration => !applied.Contains(migration))
                .ToArray();

            foreach (var migration in pending)
            {
                Console.WriteLine($"Pending Moneval migration: {migration}");
            }

            var currentLocations = await ReadTableLocationsAsync(db);

            if (!applied.Contains(BaselineMigration))
            {
                foreach (var table in MonitoringEvaluationTables)
                {
                    if (!currentLocations.Contains($"dbo.{table}") ||
                        currentLocations.Contains($"monitoring_evaluation.{table}"))
                    {
                        throw new InvalidOperationException(
                            $"Moneval baseline blocked: expected dbo.{table} to exist and the monitoring_evaluation copy not to exist. No schema changes were applied.");
                    }
                }

                if (currentLocations.Contains("dbo.OutboxMessages"))
                {
                    throw new InvalidOperationException(
                        "Moneval baseline blocked: dbo.OutboxMessages already exists without Moneval migration history. Manual reconciliation is required.");
                }
            }

            if (pending.Length > 0)
            {
                Console.WriteLine("Applying only the two Moneval-owned migrations.");
                await db.Database.MigrateAsync();
            }
            else
            {
                Console.WriteLine("Moneval migrations are already applied; validating the live schema.");
            }

            var appliedAfter = (await db.Database.GetAppliedMigrationsAsync())
                .ToHashSet(StringComparer.Ordinal);

            if (!ExpectedMonevalMigrations.All(appliedAfter.Contains))
            {
                throw new InvalidOperationException(
                    "Moneval EF history does not contain both the baseline and dedicated schema migration after migration.");
            }

            var finalLocations = await ReadTableLocationsAsync(db);
            foreach (var table in MonitoringEvaluationTables)
            {
                if (!finalLocations.Contains($"monitoring_evaluation.{table}") ||
                    finalLocations.Contains($"dbo.{table}"))
                {
                    throw new InvalidOperationException(
                        $"Post-migration verification failed for monitoring_evaluation.{table}.");
                }
            }

            if (!finalLocations.Contains("dbo.OutboxMessages"))
            {
                throw new InvalidOperationException(
                    "Post-migration verification failed: dbo.OutboxMessages is missing from the dedicated Moneval database.");
            }

            var outboxColumns = await ReadOutboxColumnsAsync(db);
            RequireValues(outboxColumns, RequiredOutboxColumns, "Moneval Outbox schema");

            var indexes = await ReadOutboxIndexesAsync(db);
            if (!indexes.Contains("IX_OutboxMessages_Source_IsProcessed_CreatedOn"))
            {
                throw new InvalidOperationException(
                    "Post-migration verification failed: IX_OutboxMessages_Source_IsProcessed_CreatedOn is missing.");
            }

            Console.WriteLine(
                "Moneval baseline, eight M&E tables, preserved schema placement, outbox columns and outbox index verified.");
            Console.WriteLine("Dedicated Moneval database migration completed successfully.");
            return 0;
        }
        catch (Exception exception)
        {
            var detail = exception.Message;

            if (!string.IsNullOrWhiteSpace(sharedConnectionString))
            {
                detail = detail.Replace(
                    sharedConnectionString,
                    "[redacted shared connection string]",
                    StringComparison.Ordinal);
            }

            if (!string.IsNullOrWhiteSpace(monevalConnectionString))
            {
                detail = detail.Replace(
                    monevalConnectionString,
                    "[redacted Moneval connection string]",
                    StringComparison.Ordinal);
            }

            Console.Error.WriteLine(
                $"Moneval database migration failed: {exception.GetType().Name}: {detail}");
            return 1;
        }
    }

    private static async Task<string> ValidateSharedDatabaseAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = """
            SELECT DB_NAME();

            SELECT expected.Name
            FROM (VALUES
                (N'AspNetUsers'),
                (N'AspNetRoles'),
                (N'AspNetRoleClaims'),
                (N'AspNetUserClaims'),
                (N'AspNetUserLogins'),
                (N'AspNetUserRoles'),
                (N'AspNetUserTokens'),
                (N'RevokedTokens'),
                (N'Businesses'),
                (N'BusinessWorkers'),
                (N'UserBusinesses'),
                (N'Organizations'),
                (N'OrganizationBusinesses'),
                (N'UserOrganizations'),
                (N'Farmers'),
                (N'FarmerOrganizations'),
                (N'FarmerCooperatives'),
                (N'FarmerImages'),
                (N'MemberShips')
            ) AS expected(Name)
            WHERE OBJECT_ID(QUOTENAME(N'dbo') + N'.' + QUOTENAME(expected.Name), N'U') IS NULL
            ORDER BY expected.Name;
            """;

        string? databaseName = null;
        var missingTables = new List<string>();

        await using var reader = await command.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            databaseName = reader.GetString(0);
        }

        if (await reader.NextResultAsync())
        {
            while (await reader.ReadAsync())
            {
                missingTables.Add(reader.GetString(0));
            }
        }

        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new InvalidOperationException(
                "Could not identify the shared database configured by ConnectionStrings__DefaultConnection.");
        }

        if (missingTables.Count > 0)
        {
            throw new InvalidOperationException(
                "The shared database is missing tables required by Moneval identity/business authorization: " +
                string.Join(", ", missingTables));
        }

        return databaseName;
    }

    private static async Task<string> ReadDatabaseNameAsync(MonevalDataContext db)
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
            command.CommandText = "SELECT DB_NAME();";
            var value = await command.ExecuteScalarAsync();
            return value?.ToString() ?? throw new InvalidOperationException(
                "Could not identify the dedicated Moneval database.");
        }
        finally
        {
            if (openedHere)
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    private static Task<HashSet<string>> ReadTableLocationsAsync(MonevalDataContext db) =>
        QueryStringSetAsync(
            db,
            """
            SELECT s.name + N'.' + t.name
            FROM sys.tables AS t
            INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id;
            """);

    private static Task<HashSet<string>> ReadOutboxColumnsAsync(MonevalDataContext db) =>
        QueryStringSetAsync(
            db,
            """
            SELECT c.name
            FROM sys.columns AS c
            INNER JOIN sys.tables AS t ON t.object_id = c.object_id
            INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            WHERE s.name = N'dbo' AND t.name = N'OutboxMessages';
            """);

    private static Task<HashSet<string>> ReadOutboxIndexesAsync(MonevalDataContext db) =>
        QueryStringSetAsync(
            db,
            """
            SELECT i.name
            FROM sys.indexes AS i
            INNER JOIN sys.tables AS t ON t.object_id = i.object_id
            INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            WHERE s.name = N'dbo'
              AND t.name = N'OutboxMessages'
              AND i.name IS NOT NULL;
            """);

    private static async Task<HashSet<string>> QueryStringSetAsync(
        MonevalDataContext db,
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

    private static void RequireValues(
        HashSet<string> actual,
        IEnumerable<string> required,
        string schemaDescription)
    {
        var missing = required.Where(value => !actual.Contains(value)).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"The {schemaDescription} is incomplete. Missing: {string.Join(", ", missing)}.");
        }
    }
}
