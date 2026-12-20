using Agrovesto.Backend.Infrastructure.DB;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agrovesto.Backend.MonitoringEvaluation.API.Migrations;

/// <summary>
/// Records the extracted M&amp;E tables as the starting point for the dedicated Moneval
/// context. This deliberately does not import the monolith's migration history: Moneval
/// owns only these eight existing tables and its own subsequent migrations.
/// </summary>
[DbContext(typeof(MonevalDataContext))]
[Migration("20261220100000_moneval_existing_m_and_e_baseline")]
public sealed class MonevalExistingMandEBaseline : Migration
{
    private static readonly string[] ExistingTables =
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

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DECLARE @RequiredTables TABLE (Name sysname NOT NULL PRIMARY KEY);
            INSERT INTO @RequiredTables (Name)
            VALUES
                (N'MandEActivityTypes'),
                (N'MandESubActivities'),
                (N'MandEFieldDefinitions'),
                (N'MandEFarmActivities'),
                (N'MandEDatasets'),
                (N'MandEDataFieldDefinitions'),
                (N'MandERecords'),
                (N'MandEChartDefinitions');

            DECLARE @MissingTables nvarchar(max);
            SELECT @MissingTables = STRING_AGG(Name, N', ')
            FROM @RequiredTables
            WHERE OBJECT_ID(QUOTENAME(N'dbo') + N'.' + QUOTENAME(Name), N'U') IS NULL;

            IF @MissingTables IS NOT NULL
            BEGIN
                DECLARE @MissingMessage nvarchar(2048) =
                    N'Moneval baseline blocked. Existing dbo M&E tables are missing: ' + @MissingTables;
                THROW 51000, @MissingMessage, 1;
            END;

            IF EXISTS (
                SELECT 1
                FROM sys.tables AS t
                INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
                WHERE s.name = N'monitoring_evaluation'
                  AND t.name IN (
                    N'MandEActivityTypes',
                    N'MandESubActivities',
                    N'MandEFieldDefinitions',
                    N'MandEFarmActivities',
                    N'MandEDatasets',
                    N'MandEDataFieldDefinitions',
                    N'MandERecords',
                    N'MandEChartDefinitions'
                  )
            )
            BEGIN
                THROW 51001, N'Moneval baseline blocked. One or more M&E tables already exist in monitoring_evaluation; manual reconciliation is required.', 1;
            END;

            IF OBJECT_ID(N'dbo.OutboxMessages', N'U') IS NOT NULL
            BEGIN
                THROW 51002, N'Moneval baseline blocked. dbo.OutboxMessages already exists without this Moneval migration history; manual reconciliation is required.', 1;
            END;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The baseline only records ownership of pre-existing data. It has no schema
        // changes to reverse.
    }
}
