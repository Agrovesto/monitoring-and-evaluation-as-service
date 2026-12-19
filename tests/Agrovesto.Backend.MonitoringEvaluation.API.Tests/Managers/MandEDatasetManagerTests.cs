using Agrovesto.Backend.Core.Models.Common.MandEService;
using Agrovesto.Backend.Infrastructure.Entities.Businesses;
using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Managers;

/// <summary>Dataset lifecycle: creation, duplicate protection and overview aggregation.</summary>
public sealed class MandEDatasetManagerTests
{
    [Fact]
    public async Task CreateDatasetAsync_RejectsUserWhoIsNotLinkedToBusiness()
    {
        var harness = new MandEManagerHarness();
        var query = MandEManagerHarness.Query();
        query.UserId = "different-user";

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            harness.Manager.CreateDatasetAsync(new CreateMandEDatasetDto { Name = "Not mine" }, query));

        Assert.Empty(harness.Repository.Datasets);
    }

    [Fact]
    public async Task CreateDatasetAsync_RejectsOrganizationOutsideBusiness()
    {
        var harness = new MandEManagerHarness();
        var query = MandEManagerHarness.Query(organizationCode: "ORG-OTHER");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            harness.Manager.CreateDatasetAsync(new CreateMandEDatasetDto { Name = "Wrong org" }, query));

        Assert.Empty(harness.Repository.Datasets);
    }

    [Fact]
    public async Task GetDatasetsAsync_AllowsActiveWorkerOnlyWithinAssignedOrganization()
    {
        var harness = new MandEManagerHarness();
        harness.Context.BusinessWorkers.Add(new BusinessWorker
        {
            UserId = "worker-1",
            BusinessId = 1,
            OrganizationCode = "ORG-1",
            IsActive = true
        });
        harness.Context.SaveChanges();

        harness.Repository.SeedDataset(new MandEDataset
        {
            Id = 41,
            Name = "Organization 1 dataset",
            BelongToBusinessCode = "BIZ-001",
            OrganizationCode = "ORG-1"
        });

        var query = MandEManagerHarness.Query(organizationCode: "ORG-1");
        query.UserId = "worker-1";
        var datasets = await harness.Manager.GetDatasetsAsync(query);

        Assert.Single(datasets);
    }

    [Fact]
    public async Task GetDatasetsAsync_RejectsWorkerFromDifferentOrganization()
    {
        var harness = new MandEManagerHarness();
        harness.Context.BusinessWorkers.Add(new BusinessWorker
        {
            UserId = "worker-1",
            BusinessId = 1,
            OrganizationCode = "ORG-1",
            IsActive = true
        });
        harness.Context.SaveChanges();

        var query = MandEManagerHarness.Query(organizationCode: "ORG-9");
        query.UserId = "worker-1";

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => harness.Manager.GetDatasetsAsync(query));
    }

    [Fact]
    public async Task GetDatasetsAsync_RejectsWorkerWithoutOrganizationAssignment()
    {
        var harness = new MandEManagerHarness();
        harness.Context.BusinessWorkers.Add(new BusinessWorker
        {
            UserId = "worker-1",
            BusinessId = 1,
            OrganizationCode = null,
            IsOwner = false,
            IsActive = true
        });
        harness.Context.SaveChanges();

        var query = MandEManagerHarness.Query();
        query.UserId = "worker-1";

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => harness.Manager.GetDatasetsAsync(query));
    }

    [Fact]
    public async Task CreateDatasetAsync_PersistsDatasetWithOwnerAndTenant()
    {
        var harness = new MandEManagerHarness();
        var query = MandEManagerHarness.Query(organizationCode: "ORG-9");

        var id = await harness.Manager.CreateDatasetAsync(new CreateMandEDatasetDto
        {
            Name = "Harvest Yields 2026",
            Description = "Quarterly yields",
            OwnerType = "Organization"
        }, query);

        var dataset = Assert.Single(harness.Repository.Datasets);
        Assert.Equal(id, dataset.Id);
        Assert.Equal("Harvest Yields 2026", dataset.Name);
        Assert.Equal("BIZ-001", dataset.BelongToBusinessCode);
        Assert.Equal("ORG-9", dataset.OrganizationCode);
        Assert.Equal("user-42", dataset.OwnerId);
        Assert.Equal(MandEOwnerType.Organization, dataset.MandEOwnerType);
        Assert.NotEqual(default, dataset.CreatedOn);
    }

    [Theory]
    [InlineData("Individual", MandEOwnerType.Individual)]
    [InlineData("Organization", MandEOwnerType.Organization)]
    [InlineData("Business", MandEOwnerType.Business)]
    [InlineData("External", MandEOwnerType.External)]
    [InlineData("anything-else", MandEOwnerType.Business)]
    public async Task CreateDatasetAsync_MapsOwnerType(string ownerType, MandEOwnerType expected)
    {
        var harness = new MandEManagerHarness();

        await harness.Manager.CreateDatasetAsync(new CreateMandEDatasetDto
        {
            Name = "Dataset",
            OwnerType = ownerType
        }, MandEManagerHarness.Query());

        Assert.Equal(expected, harness.Repository.Datasets.Single().MandEOwnerType);
    }

    [Fact]
    public async Task CreateDatasetAsync_ThrowsWhenBusinessDoesNotExist()
    {
        var harness = new MandEManagerHarness(businessExists: false);

        var exception = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            harness.Manager.CreateDatasetAsync(new CreateMandEDatasetDto { Name = "X" },
                MandEManagerHarness.Query()));

        Assert.Contains("business is unavailable", exception.Message);
        Assert.Empty(harness.Repository.Datasets);
    }

    [Fact]
    public async Task CreateDatasetAsync_RejectsDuplicateNameForSameOwnerType()
    {
        var harness = new MandEManagerHarness();
        await harness.Manager.CreateDatasetAsync(new CreateMandEDatasetDto
        {
            Name = "Input Sales",
            OwnerType = "Business"
        }, MandEManagerHarness.Query());

        var exception = await Assert.ThrowsAsync<Exception>(() =>
            harness.Manager.CreateDatasetAsync(new CreateMandEDatasetDto
            {
                Name = "Input Sales",
                OwnerType = "Business"
            }, MandEManagerHarness.Query()));

        Assert.Contains("same name", exception.Message);
        Assert.Single(harness.Repository.Datasets);
    }

    [Fact]
    public async Task CreateDatasetAsync_AllowsSameNameWithDifferentOwnerType()
    {
        var harness = new MandEManagerHarness();
        harness.Repository.SeedDataset(new MandEDataset
        {
            Name = "Input Sales",
            MandEOwnerType = MandEOwnerType.External,
            BelongToBusinessCode = "BIZ-001"
        });

        await harness.Manager.CreateDatasetAsync(new CreateMandEDatasetDto
        {
            Name = "Input Sales",
            OwnerType = "Business"
        }, MandEManagerHarness.Query());

        Assert.Equal(2, harness.Repository.Datasets.Count);
    }

    [Fact]
    public async Task GetDatasetsAsync_ProjectsCountsAndLockState()
    {
        var harness = new MandEManagerHarness();
        var dataset = MandEManagerHarness.Dataset(id: 7, name: "Yields");
        harness.Repository.SeedDataset(dataset);
        harness.Repository.SeedField(MandEManagerHarness.Field("qty", datasetId: 7));
        harness.Repository.SeedField(MandEManagerHarness.Field("price", datasetId: 7));
        harness.Repository.SeedRecord(new MandERecord { MandEDatasetId = 7, DataJson = "{}" });

        var result = (await harness.Manager.GetDatasetsAsync(MandEManagerHarness.Query())).ToList();

        var dto = Assert.Single(result);
        Assert.Equal(7, dto.Id);
        Assert.Equal("Yields", dto.Name);
        Assert.Equal(2, dto.FieldCount);
        Assert.Equal(1, dto.RecordCount);
        Assert.True(dto.IsLocked); // records exist -> dataset is locked
    }

    [Fact]
    public async Task GetDatasetsAsync_ThrowsWhenBusinessMissing()
    {
        var harness = new MandEManagerHarness(businessExists: false);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => harness.Manager.GetDatasetsAsync(MandEManagerHarness.Query()));
    }

    [Fact]
    public async Task GetDatasetOverviewAsync_CombinesRepositoryCounts()
    {
        var harness = new MandEManagerHarness();
        harness.Repository.SeedDataset(MandEManagerHarness.Dataset(id: 3, name: "Spray Log"));
        harness.Repository.SeedField(MandEManagerHarness.Field("chemical", datasetId: 3));
        harness.Repository.SeedRecord(new MandERecord { MandEDatasetId = 3, DataJson = "{}" });

        var query = MandEManagerHarness.Query();
        query.Id = 3;

        var overview = await harness.Manager.GetDatasetOverviewAsync(query);

        Assert.Equal(3, overview.Id);
        Assert.Equal("Spray Log", overview.Name);
        Assert.Equal(1, overview.FieldCount);
        Assert.Equal(1, overview.RecordCount);
        Assert.Single(overview.RecentRecords);
    }
}
