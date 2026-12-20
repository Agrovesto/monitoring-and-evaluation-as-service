using Agrovesto.Backend.Infrastructure.DB;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agrovesto.Backend.MonitoringEvaluation.API.Migrations;

[DbContext(typeof(MonevalDataContext))]
[Migration("20261220101000_move_moneval_m_and_e_and_create_outbox")]
public sealed class MoveMonevalMandEAndCreateOutbox : Migration
{
    private const string MonitoringEvaluationSchema = "monitoring_evaluation";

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

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(MonitoringEvaluationSchema);

        foreach (var table in MonitoringEvaluationTables)
        {
            migrationBuilder.Sql(
                $"ALTER SCHEMA [{MonitoringEvaluationSchema}] TRANSFER [dbo].[{table}];");
        }

        migrationBuilder.CreateTable(
            name: "OutboxMessages",
            schema: "dbo",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                EventType = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Payload = table.Column<string>(type: "nvarchar(max)", nullable: false),
                CreatedOn = table.Column<DateTime>(type: "datetime2", nullable: false),
                ProcessedOn = table.Column<DateTime?>(type: "datetime2", nullable: true),
                IsProcessed = table.Column<bool>(type: "bit", nullable: false),
                Attempts = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                LastError = table.Column<string>(type: "nvarchar(max)", nullable: true),
                Source = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OutboxMessages", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_OutboxMessages_Source_IsProcessed_CreatedOn",
            schema: "dbo",
            table: "OutboxMessages",
            columns: new[] { "Source", "IsProcessed", "CreatedOn" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        throw new NotSupportedException(
            "Moneval schema migration is forward-only. Restoring a database backup is required for rollback.");
    }
}
