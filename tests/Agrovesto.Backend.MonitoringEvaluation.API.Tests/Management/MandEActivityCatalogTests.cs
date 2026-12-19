using Agrovesto.Backend.Core.Models.Businesses.MandE;
using Agrovesto.Backend.Infrastructure.Entities.Businesses;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Managers;

/// <summary>Legacy v1 catalog: activity types, sub-activities and trackable fields.</summary>
public sealed class MandEActivityCatalogTests
{
    [Fact]
    public async Task CreateActivityTypes_PersistsWithTenantScope()
    {
        var harness = new MandEManagerHarness();

        var id = await harness.Manager.CreateActivityTypes(
            new CreateMandEActivityTypeModel { Name = "Planting", Description = "Land prep" },
            MandEManagerHarness.Query(organizationCode: "ORG-1"));

        var type = Assert.Single(harness.Catalog.ActivityTypes);
        Assert.Equal(id, type.Id);
        Assert.Equal("Planting", type.Name);
        Assert.Equal("BIZ-001", type.BelongToBusinessCode);
        Assert.Equal("ORG-1", type.OrganizationCode);
    }

    [Fact]
    public async Task CreateActivityTypes_RejectsDuplicateNameWithinBusiness()
    {
        var harness = new MandEManagerHarness();
        harness.Catalog.ActivityTypes.Add(new MandEActivityType
        {
            Id = 1,
            Name = "Planting",
            BelongToBusinessCode = "BIZ-001"
        });

        var exception = await Assert.ThrowsAsync<Exception>(() =>
            harness.Manager.CreateActivityTypes(new CreateMandEActivityTypeModel { Name = "Planting" },
                MandEManagerHarness.Query()));

        Assert.Contains("already exists", exception.Message);
    }

    [Fact]
    public async Task CreateActivityTypeSubActivities_RequiresExistingActivityType()
    {
        var harness = new MandEManagerHarness();

        var exception = await Assert.ThrowsAsync<Exception>(() =>
            harness.Manager.CreateActivityTypeSubActivities(
                new CreateMandESubActivityModel { Name = "Tilling" }, MandEManagerHarness.Query()));

        Assert.Contains("Activity Type", exception.Message);
    }

    [Fact]
    public async Task CreateActivityTypeSubActivities_PersistsUnderActivityTypeFromQueryId()
    {
        var harness = new MandEManagerHarness();
        harness.Catalog.ActivityTypes.Add(new MandEActivityType
        {
            Id = 55,
            Name = "Planting",
            BelongToBusinessCode = "BIZ-001"
        });

        var query = MandEManagerHarness.Query();
        query.Id = 55;

        var id = await harness.Manager.CreateActivityTypeSubActivities(
            new CreateMandESubActivityModel { Name = "Tilling", Description = "First pass" }, query);

        var sub = Assert.Single(harness.Catalog.SubActivities);
        Assert.Equal(id, sub.Id);
        Assert.Equal(55, sub.MandEActivityTypeId);
        Assert.Equal("Tilling", sub.Name);
        Assert.Equal("BIZ-001", sub.BelongToBusinessCode);
    }

    [Fact]
    public async Task CreateActivityTypeSubActivities_ThrowsWhenBusinessMissing()
    {
        var harness = new MandEManagerHarness(businessExists: false);

        var exception = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            harness.Manager.CreateActivityTypeSubActivities(
                new CreateMandESubActivityModel { Name = "Tilling" }, MandEManagerHarness.Query()));

        Assert.Contains("business is unavailable", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetMandELogsAsync_DeserialisesFieldData()
    {
        var harness = new MandEManagerHarness();
        harness.Entries.Entries.Add(new MandEFarmActivity
        {
            Id = 1,
            FarmerUserId = "farmer-1",
            FarmPlotId = 9,
            MandEActivityTypeId = 3,
            MandESubActivityId = 4,
            ActivityDate = new DateTimeOffset(2026, 5, 1, 13, 0, 0, TimeSpan.Zero),
            DataJson = "{\"soil_type\":\"loam\",\"depth\":12}",
            BelongToBusinessCode = "BIZ-001",
            Notes = "first pass"
        });

        var log = Assert.Single(await harness.Manager.GetMandELogsAsync(MandEManagerHarness.Query()));

        Assert.Equal("farmer-1", log.FarmerUserId);
        Assert.Equal(9, log.FarmPlotId);
        Assert.Equal(3, log.ActivityTypeId);
        Assert.Equal(4, log.SubActivityId);
        Assert.Equal("loam", log.FieldData["soil_type"].ToString());
        Assert.Equal(new DateTime(2026, 5, 1), log.ActivityDate);
    }

    [Fact]
    public async Task GetMandELogsAsync_ToleratesEmptyDataJson()
    {
        var harness = new MandEManagerHarness();
        harness.Entries.Entries.Add(new MandEFarmActivity
        {
            Id = 1,
            BelongToBusinessCode = "BIZ-001",
            DataJson = ""
        });

        var log = Assert.Single(await harness.Manager.GetMandELogsAsync(MandEManagerHarness.Query()));

        Assert.Empty(log.FieldData);
    }

    [Fact]
    public async Task GetSubActivitiesAsync_ProjectsModels()
    {
        var harness = new MandEManagerHarness();
        harness.Catalog.ActivityTypes.Add(new MandEActivityType
        {
            Id = 55,
            Name = "Planting",
            BelongToBusinessCode = "BIZ-001",
            OrganizationCode = "ORG-1"
        });
        harness.Catalog.SubActivities.Add(new MandESubActivity
        {
            Id = 1,
            Name = "Tilling",
            MandEActivityTypeId = 55,
            BelongToBusinessCode = "BIZ-001",
            OrganizationCode = "ORG-1"
        });

        var result = (await harness.Manager.GetSubActivitiesAsync(
            55, MandEManagerHarness.Query(organizationCode: "ORG-1"))).ToList();

        var model = Assert.Single(result);
        Assert.Equal(1, model.Id);
        Assert.Equal(55, model.ActivityTypeId);
        Assert.Equal("Tilling", model.Name);
        Assert.Equal("ORG-1", model.OrganizationCode);
    }

    [Fact]
    public async Task GetFieldsAsync_DeserialisesOptionsJson()
    {
        var harness = new MandEManagerHarness();
        harness.Catalog.SubActivities.Add(new MandESubActivity
        {
            Id = 1,
            Name = "Tilling",
            MandEActivityTypeId = 55,
            BelongToBusinessCode = "BIZ-001",
            OrganizationCode = "ORG-1"
        });
        harness.Catalog.FieldDefinitions.Add(new MandEFieldDefinition
        {
            Id = 1,
            MandESubActivityId = 1,
            Label = "Soil type",
            Key = "soil_type",
            Type = "select",
            OptionsJson = """["clay","loam","sand"]""",
            IsRequired = true,
            BelongToBusinessCode = "BIZ-001",
            OrganizationCode = "ORG-1"
        });

        var field = Assert.Single((await harness.Manager.GetFieldsAsync(
            1, MandEManagerHarness.Query(organizationCode: "ORG-1"))).ToList());

        Assert.Equal("soil_type", field.Key);
        Assert.Equal("select", field.FieldType);
        Assert.True(field.IsRequired);
        Assert.Equal(["clay", "loam", "sand"], field.Options!);
    }

    [Fact]
    public async Task GetFieldsAsync_ReturnsNullOptionsWhenJsonMissing()
    {
        var harness = new MandEManagerHarness();
        harness.Catalog.SubActivities.Add(new MandESubActivity
        {
            Id = 1,
            Name = "Tilling",
            MandEActivityTypeId = 55,
            BelongToBusinessCode = "BIZ-001",
            OrganizationCode = "ORG-1"
        });
        harness.Catalog.FieldDefinitions.Add(new MandEFieldDefinition
        {
            Id = 1,
            MandESubActivityId = 1,
            Label = "Notes",
            Key = "notes",
            Type = "text",
            OptionsJson = null,
            BelongToBusinessCode = "BIZ-001",
            OrganizationCode = "ORG-1"
        });

        var field = Assert.Single((await harness.Manager.GetFieldsAsync(
            1, MandEManagerHarness.Query(organizationCode: "ORG-1"))).ToList());

        Assert.Null(field.Options);
    }
}
