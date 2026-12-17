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
    public DataContext Context { get; }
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
        Context = new DataContext(new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase($"moneval-tests-{Guid.NewGuid():N}")
            .Options);

        if (businessExists)
        {
        Context.Businesses.Add(new Business
        {
            BusinessId = 1,
            BusinessCode = "BIZ-001",
            BusinessCodeSignage = "TEST",
            BusinessCodeSignageSalt = "TEST-SALT",
            UserId = "user-42",
            BusinessName = "Test Cooperative",
            ContactEmail = "test@example.com",
            BusinessEmail = "test@example.com",
            PhoneNumber = "08000000000",
            Address = "Test Address",
            BusinessStatus = "Active",
            Category = "Test",
            KycCategory = "Test",
            BusinessLogo = string.Empty,
            IsActive = true,
            IsSuspended = false
        });

        Context.Organizations.AddRange(
            new Organization
            {
                UserId = "user-42",
                BusinessCode = "BIZ-001",
                OrganizationCode = "ORG-1",
                CompanyName = "Test Organization 1",
                IsActive = true
            },
            new Organization
            {
                UserId = "user-42",
                BusinessCode = "BIZ-001",
                OrganizationCode = "ORG-7",
                CompanyName = "Test Organization 7",
                IsActive = true
            },
            new Organization
            {
                UserId = "user-42",
                BusinessCode = "BIZ-001",
                OrganizationCode = "ORG-9",
                CompanyName = "Test Organization 9",
                IsActive = true
            });
        }

        Context.SaveChanges();

        Manager = new MandEActivityManager(
            NullLogger<MandEActivityManager>.Instance,
            Mock.Of<IFarmerRepository>(),
            BusinessRepository.Object,
            Catalog,
            Entries,
            Context,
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
            PageSize = 10,
            Id = 1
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
