using Agrovesto.Backend.Core.Models.Common.MandEService;
using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Managers;

/// <summary>Field-definition rules: type constraints, uniqueness, formulas and defaults.</summary>
public sealed class MandEFieldManagerTests
{
    private static CreateMandEFieldDto Dto(string key = "total", string type = "number",
        bool computed = false, string? formula = null, string[]? options = null,
        long? referenceDatasetId = null, int order = 0)
        => new()
        {
            Name = key,
            Label = key,
            Key = key,
            Type = type,
            IsComputed = computed,
            Formula = formula,
            Options = options,
            ReferenceDatasetId = referenceDatasetId,
            Order = order
        };

    private static void SeedDataset(MandEManagerHarness harness, long id = 1, string? organizationCode = null)
        => harness.Repository.SeedDataset(new MandEDataset
        {
            Id = id,
            Name = $"Dataset {id}",
            BelongToBusinessCode = "BIZ-001",
            OrganizationCode = organizationCode,
            MandEOwnerType = MandEOwnerType.Business,
            CreatedOn = DateTimeOffset.UtcNow
        });

    [Fact]
    public async Task CreateDataSetFieldAsync_PersistsFieldWithTenantAndOrder()
    {
        var harness = new MandEManagerHarness();
        var query = MandEManagerHarness.Query(organizationCode: "ORG-1");
        query.Id = 11;
        SeedDataset(harness, 11, "ORG-1");

        var id = await harness.Manager.CreateDataSetFieldAsync(Dto("unit_price", order: 3), query);

        var field = Assert.Single(harness.Repository.Fields);
        Assert.Equal(id, field.Id);
        Assert.Equal(11, field.MandEDatasetId);
        Assert.Equal(3, field.Order);
        Assert.Equal("BIZ-001", field.BelongToBusinessCode);
        Assert.Equal("ORG-1", field.OrganizationCode);
    }

    [Fact]
    public async Task CreateDataSetFieldAsync_DefaultsOrderToOne()
    {
        var harness = new MandEManagerHarness();
        SeedDataset(harness);
        var query = MandEManagerHarness.Query();
        query.Id = 1;

        await harness.Manager.CreateDataSetFieldAsync(Dto(order: 0), query);

        Assert.Equal(1, harness.Repository.Fields.Single().Order);
    }

    [Fact]
    public async Task CreateDataSetFieldAsync_RejectsDuplicateKeyIgnoringCase()
    {
        var harness = new MandEManagerHarness();
        SeedDataset(harness);
        harness.Repository.SeedField(MandEManagerHarness.Field("Total", datasetId: 1));

        var query = MandEManagerHarness.Query();
        query.Id = 1;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Manager.CreateDataSetFieldAsync(Dto("total"), query));

        Assert.Contains("already exists", exception.Message);
    }

    [Fact]
    public async Task CreateDataSetFieldAsync_AllowsSameKeyInDifferentDataset()
    {
        var harness = new MandEManagerHarness();
        SeedDataset(harness, 1);
        SeedDataset(harness, 2);
        harness.Repository.SeedField(MandEManagerHarness.Field("total", datasetId: 1));

        var query = MandEManagerHarness.Query();
        query.Id = 2;

        await harness.Manager.CreateDataSetFieldAsync(Dto("total"), query);

        Assert.Equal(2, harness.Repository.Fields.Count);
    }

    [Fact]
    public async Task CreateDataSetFieldAsync_RequiresFormulaWhenComputed()
    {
        var harness = new MandEManagerHarness();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Manager.CreateDataSetFieldAsync(
                Dto(computed: true, formula: null), MandEManagerHarness.Query()));

        Assert.Contains("formula", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateDataSetFieldAsync_ComputedMustBeNumeric()
    {
        var harness = new MandEManagerHarness();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Manager.CreateDataSetFieldAsync(
                Dto(type: "text", computed: true, formula: "a + b"), MandEManagerHarness.Query()));

        Assert.Contains("number", exception.Message);
    }

    [Fact]
    public async Task CreateDataSetFieldAsync_ComputedFormulaIsValidatedAgainstExistingFields()
    {
        var harness = new MandEManagerHarness();
        SeedDataset(harness);
        harness.Repository.SeedField(MandEManagerHarness.Field("price", datasetId: 1));
        var query = MandEManagerHarness.Query();
        query.Id = 1;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Manager.CreateDataSetFieldAsync(
                Dto("total", computed: true, formula: "price * ghost"), query));

        Assert.Contains("ghost", exception.Message);
    }

    [Fact]
    public async Task CreateDataSetFieldAsync_AcceptsValidComputedFormula()
    {
        var harness = new MandEManagerHarness();
        SeedDataset(harness);
        harness.Repository.SeedField(MandEManagerHarness.Field("price", datasetId: 1));
        harness.Repository.SeedField(MandEManagerHarness.Field("qty", datasetId: 1));
        var query = MandEManagerHarness.Query();
        query.Id = 1;

        await harness.Manager.CreateDataSetFieldAsync(
            Dto("total", computed: true, formula: "price * qty"), query);

        var field = harness.Repository.Fields.Single(candidate => candidate.Key == "total");
        Assert.True(field.IsComputed);
        Assert.Equal("price * qty", field.Formula);
    }

    [Fact]
    public async Task CreateDataSetFieldAsync_SelectRequiresOptions()
    {
        var harness = new MandEManagerHarness();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Manager.CreateDataSetFieldAsync(Dto(type: "select"), MandEManagerHarness.Query()));

        Assert.Contains("options", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateDataSetFieldAsync_SelectWithOptionsIsAccepted()
    {
        var harness = new MandEManagerHarness();

        SeedDataset(harness);
        var query = MandEManagerHarness.Query();
        query.Id = 1;
        await harness.Manager.CreateDataSetFieldAsync(
            Dto(type: "select", options: ["Low", "Medium", "High"]), query);

        Assert.Equal(3, harness.Repository.Fields.Single().Options!.Length);
    }

    [Fact]
    public async Task CreateDataSetFieldAsync_ReferenceRequiresDatasetId()
    {
        var harness = new MandEManagerHarness();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Manager.CreateDataSetFieldAsync(Dto(type: "reference"), MandEManagerHarness.Query()));

        Assert.Contains("dataset", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetDataSetFieldsAsync_OrdersByPositionAndProjectsDatasetName()
    {
        var harness = new MandEManagerHarness();
        harness.Repository.SeedDataset(MandEManagerHarness.Dataset(id: 1, name: "Yields"));
        harness.Repository.SeedField(new MandEDataFieldDefinition
        {
            Id = 1, Key = "b", Name = "b", Label = "b", Type = "text", Order = 2, MandEDatasetId = 1
        });
        harness.Repository.SeedField(new MandEDataFieldDefinition
        {
            Id = 2, Key = "a", Name = "a", Label = "a", Type = "text", Order = 1, MandEDatasetId = 1
        });

        var fields = (await harness.Manager.GetDataSetFieldsAsync(1, MandEManagerHarness.Query())).ToList();

        Assert.Equal(["a", "b"], fields.Select(field => field.Key));
        Assert.All(fields, field => Assert.Equal("Yields", field.DatasetName));
    }
}
