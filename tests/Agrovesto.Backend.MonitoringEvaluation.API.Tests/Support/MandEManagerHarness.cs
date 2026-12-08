using Agrovesto.Backend.Core.Interfaces.Repositories;
using Agrovesto.Backend.Core.Models.Businesses;
using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.Infrastructure.Entities.Businesses;
using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;
using Agrovesto.Backend.Infrastructure.Logic.Managers;
using Agrovesto.Backend.Infrastructure.Logic.Repositories.MandEService;
using Agrovesto.Backend.Infrastructure.Logic.Services.MandE;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Support;

/// <summary>Assembles a <see cref="MandEActivityManager"/> wired to in-memory fakes.</summary>
internal sealed class MandEManagerHarness
{
    public FakeMandEServiceRepository Repository { get; } = new();
    public FakeMandECatalogRepository Catalog { get; } = new();
    public FakeActivityEntryRepository Entries { get; } = new();
    public Mock<IBusinessRepository> BusinessRepository { get; } = new();
    public IMandEFormulaEngine FormulaEngine { get; } = new MandEFormulaEngine();
    public MandEActivityManager Manager { get; }

    public MandEManagerHarness(bool businessExists = true)
    {
        BusinessRepository
            .Setup(repository => repository.GetBusinessByCodeAsync(It.IsAny<string>()))
            .ReturnsAsync((string code) => businessExists
                ? new BusinessModel { BusinessCode = code, BusinessName = "Test Cooperative" }
                : null!);

        // DataContext is only used by SubmitEntryAsync in this manager; an empty in-memory
        // context is enough for the tests that reach it.
        var context = new DataContext(new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase($"moneval-tests-{Guid.NewGuid():N}")
            .Options);

        Manager = new MandEActivityManager(
            NullLogger<MandEActivityManager>.Instance,
            Mock.Of<IFarmerRepository>(),
            BusinessRepository.Object,
            Catalog,
            Entries,
            context,
            Repository,
            FormulaEngine);
    }

    public static ListQueryParams Query(string businessCode = "BIZ-001", string? organizationCode = null)
        => new()
        {
            businessCode = businessCode,
            organizationCode = organizationCode,
            UserId = "user-42",
            PageNumber = 1,
            PageSize = 10
        };

    public static MandEDataFieldDefinition Field(string key, string type = "text", bool required = false,
        bool computed = false, string? formula = null, long datasetId = 1)
        => new()
        {
            Key = key,
            Name = key,
            Label = key,
            Type = type,
            IsRequired = required,
            IsComputed = computed,
            Formula = formula,
            MandEDatasetId = datasetId,
            BelongToBusinessCode = "BIZ-001"
        };

    public static MandEDataset Dataset(long id = 1, string name = "Input Sales Tracking")
        => new()
        {
            Id = id,
            Name = name,
            BelongToBusinessCode = "BIZ-001",
            MandEOwnerType = MandEOwnerType.Business,
            CreatedOn = DateTimeOffset.UtcNow
        };
}
