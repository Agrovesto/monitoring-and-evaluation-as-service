using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.Infrastructure.Entities.Businesses;
using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;
using Microsoft.EntityFrameworkCore;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Persistence;

public sealed class MonevalDataContextModelTests
{
    [Theory]
    [InlineData(typeof(MandEActivityType), "MandEActivityTypes")]
    [InlineData(typeof(MandESubActivity), "MandESubActivities")]
    [InlineData(typeof(MandEFieldDefinition), "MandEFieldDefinitions")]
    [InlineData(typeof(MandEFarmActivity), "MandEFarmActivities")]
    [InlineData(typeof(MandEDataset), "MandEDatasets")]
    [InlineData(typeof(MandEDataFieldDefinition), "MandEDataFieldDefinitions")]
    [InlineData(typeof(MandERecord), "MandERecords")]
    [InlineData(typeof(MandEChartDefinition), "MandEChartDefinitions")]
    public void MandE_entities_map_to_the_dedicated_monitoring_schema(
        Type entityType,
        string expectedTable)
    {
        using var context = CreateContext();

        var entity = context.Model.FindEntityType(entityType);

        Assert.NotNull(entity);
        Assert.Equal(expectedTable, entity!.GetTableName());
        Assert.Equal("monitoring_evaluation", entity.GetSchema());
    }

    [Fact]
    public void Outbox_maps_to_dbo_with_the_source_backlog_index()
    {
        using var context = CreateContext();

        var entity = context.Model.FindEntityType(typeof(OutboxMessage));

        Assert.NotNull(entity);
        Assert.Equal("OutboxMessages", entity!.GetTableName());
        Assert.Equal("dbo", entity.GetSchema());
        Assert.Contains(
            entity.GetIndexes(),
            index => index.GetDatabaseName() == "IX_OutboxMessages_Source_IsProcessed_CreatedOn");
    }

    private static MonevalDataContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<MonevalDataContext>()
            .UseSqlServer(
                "Server=localhost;Database=MonevalModelOnly;User Id=unused;Password=unused;TrustServerCertificate=True;",
                sql => sql.MigrationsAssembly("Agrovesto.Backend.MonitoringEvaluation.API"))
            .Options;

        return new MonevalDataContext(options);
    }
}
