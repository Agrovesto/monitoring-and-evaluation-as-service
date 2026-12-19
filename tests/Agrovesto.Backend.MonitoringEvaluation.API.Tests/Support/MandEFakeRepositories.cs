using Agrovesto.Backend.Core.Interfaces.Repositories;
using Agrovesto.Backend.Core.Models.Businesses;
using Agrovesto.Backend.Core.Models.Common.MandEService;
using Agrovesto.Backend.Infrastructure.Entities.Businesses;
using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;
using Agrovesto.Backend.Infrastructure.Logic.Repositories;
using Agrovesto.Backend.Infrastructure.Logic.Repositories.MandEService;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Support;

/// <summary>
/// In-memory doubles for the repositories <c>MandEActivityManager</c> depends on.
/// Deliberately hand-written rather than Moq: the interfaces are wide and the assertions
/// read much better against real collections.
/// </summary>
internal sealed class FakeMandEServiceRepository : IMandEServiceRepository
{
    public List<MandEDataset> Datasets { get; } = [];
    public List<MandEDataFieldDefinition> Fields { get; } = [];
    public List<MandERecord> Records { get; } = [];
    public List<MandEChartDefinition> Charts { get; } = [];

    private long _datasetId;
    private long _fieldId;
    private long _recordId;
    private long _chartId;
    private long _overviewDatasetId = 1;

    public void SeedDataset(MandEDataset dataset) => Datasets.Add(dataset);

    public void SeedField(MandEDataFieldDefinition field) => Fields.Add(field);

    public void SeedRecord(MandERecord record) => Records.Add(record);

    public void SetOverviewDatasetId(long datasetId) => _overviewDatasetId = datasetId;

    public Task AddRecordAsync(MandERecord record)
    {
        record.Id = ++_recordId;
        Records.Add(record);
        return Task.CompletedTask;
    }

    public Task UpdateRecordAsync(MandERecord record) => Task.CompletedTask;

    public Task<List<MandERecord>> GetRecordByDatasetAsync(long datasetId, ListQueryParams query)
        => Task.FromResult(Records.Where(record =>
            record.MandEDatasetId == datasetId &&
            record.BelongToBusinessCode == query.businessCode &&
            (string.IsNullOrWhiteSpace(query.organizationCode) ||
             record.OrganizationCode == query.organizationCode)).ToList());

    public Task<List<MandEDataFieldDefinition>> GetFieldByDatasetAsync(long datasetId)
        => Task.FromResult(Fields.Where(field => field.MandEDatasetId == datasetId).ToList());

    public Task AddFieldAsync(MandEDataFieldDefinition field)
    {
        field.Id = ++_fieldId;
        Fields.Add(field);
        return Task.CompletedTask;
    }

    public Task AddDataSetAsync(MandEDataset dataset)
    {
        dataset.Id = ++_datasetId;
        Datasets.Add(dataset);
        return Task.CompletedTask;
    }

    public Task<IEnumerable<MandEDataset>> GetDataSetAsync(ListQueryParams query)
    {
        var datasets = Datasets.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(query.businessCode))
            datasets = datasets.Where(dataset => dataset.BelongToBusinessCode == query.businessCode);

        if (!string.IsNullOrWhiteSpace(query.organizationCode))
            datasets = datasets.Where(dataset => dataset.OrganizationCode == query.organizationCode);

        if (query.Id > 0)
            datasets = datasets.Where(dataset => dataset.Id == query.Id);

        return Task.FromResult<IEnumerable<MandEDataset>>(datasets.ToList());
    }

    public Task<IEnumerable<MandEDataFieldDefinition>> AddBulkFieldDefinitionAsync(
        IEnumerable<MandEDataFieldDefinition> fields)
    {
        var list = fields.ToList();
        foreach (var field in list)
        {
            field.Id = ++_fieldId;
        }

        Fields.AddRange(list);
        return Task.FromResult<IEnumerable<MandEDataFieldDefinition>>(list);
    }

    public Task<IEnumerable<MandEChartDefinition>> GetChartByDatasetAsync(long datasetId)
        => Task.FromResult<IEnumerable<MandEChartDefinition>>(
            Charts.Where(chart => chart.MandEDatasetId == datasetId).ToList());

    public Task AddChartAsync(MandEChartDefinition chart)
    {
        chart.Id = ++_chartId;
        Charts.Add(chart);
        return Task.CompletedTask;
    }

    public Task<DatasetOverviewDto> GetDatasetOverviewAsync(long datasetId)
        => Task.FromResult(new DatasetOverviewDto { Id = datasetId, Name = "seeded" });

    public Task<long> GetFieldCountAsync(long datasetId)
        => Task.FromResult((long)Fields.Count(field => field.MandEDatasetId == datasetId));

    public Task<long> GetRecordCountAsync(long datasetId)
        => Task.FromResult((long)Records.Count(record => record.MandEDatasetId == datasetId));

    public Task<List<DatasetRecordDto>> GetRecentRecordsAsync(long datasetId, int limit = 5)
        => Task.FromResult(Records
            .Where(record => record.MandEDatasetId == datasetId)
            .Take(limit)
            .Select(record => new DatasetRecordDto { Id = record.Id, CreatedOn = record.CreatedOn })
            .ToList());

    public Task<MandERecord> GetRecordByIdAsync(ListQueryParams query)
    {
        var record = Records.FirstOrDefault(candidate =>
            candidate.Id == query.Id &&
            candidate.BelongToBusinessCode == query.businessCode &&
            (string.IsNullOrWhiteSpace(query.organizationCode) ||
             candidate.OrganizationCode == query.organizationCode));
        return Task.FromResult(record!);
    }
}

internal sealed class FakeMandECatalogRepository : IMandERepositories
{
    public List<MandEActivityType> ActivityTypes { get; } = [];
    public List<MandESubActivity> SubActivities { get; } = [];
    public List<MandEFieldDefinition> FieldDefinitions { get; } = [];

    private long _activityId;
    private long _subActivityId;
    private long _fieldId;

    public Task<List<MandEActivityType>> GetActivityTypesAsync(string businessCode, ListQueryParams query)
        => Task.FromResult(ActivityTypes.Where(type => type.BelongToBusinessCode == businessCode).ToList());

    public Task<List<MandESubActivity>> GetSubActivitiesByTypeAsync(
        long activityTypeId, string businessCode, string? organizationCode)
        => Task.FromResult(SubActivities.Where(sub =>
            sub.MandEActivityTypeId == activityTypeId &&
            sub.BelongToBusinessCode == businessCode &&
            (string.IsNullOrWhiteSpace(organizationCode) || sub.OrganizationCode == organizationCode)).ToList());

    public Task<List<MandEFieldDefinition>> GetFieldsAsync(
        long subActivityId, string businessCode, string? organizationCode)
        => Task.FromResult(FieldDefinitions.Where(field =>
            field.MandESubActivityId == subActivityId &&
            field.BelongToBusinessCode == businessCode &&
            (string.IsNullOrWhiteSpace(organizationCode) || field.OrganizationCode == organizationCode)).ToList());

    public Task CreateActivityTypes(MandEActivityType entry)
    {
        entry.Id = ++_activityId;
        ActivityTypes.Add(entry);
        return Task.CompletedTask;
    }

    public Task CreateActivityTypesSubActivities(MandESubActivity entry)
    {
        entry.Id = ++_subActivityId;
        SubActivities.Add(entry);
        return Task.CompletedTask;
    }

    public Task<MandEFieldDefinition> AddFieldDefinitionAsync(MandEFieldDefinition field)
    {
        field.Id = ++_fieldId;
        FieldDefinitions.Add(field);
        return Task.FromResult(field);
    }

    public Task<IEnumerable<MandEFieldDefinition>> AddBulkFieldDefinitionAsync(
        IEnumerable<MandEFieldDefinition> fields)
    {
        var list = fields.ToList();
        foreach (var field in list)
        {
            field.Id = ++_fieldId;
        }

        FieldDefinitions.AddRange(list);
        return Task.FromResult<IEnumerable<MandEFieldDefinition>>(list);
    }

    public Task<List<MandESubActivity>> GetSubActivitiesAsync(
        long subactivityId, string businessCode, string? organizationCode)
        => Task.FromResult(SubActivities.Where(sub =>
            sub.Id == subactivityId &&
            sub.BelongToBusinessCode == businessCode &&
            (string.IsNullOrWhiteSpace(organizationCode) || sub.OrganizationCode == organizationCode)).ToList());
}

internal sealed class FakeActivityEntryRepository : IActivityEntryRepository
{
    public List<MandEFarmActivity> Entries { get; } = [];
    private long _id;

    public Task AddAsync(MandEFarmActivity entry)
    {
        entry.Id = ++_id;
        Entries.Add(entry);
        return Task.CompletedTask;
    }

    public Task<List<MandEFarmActivity>> GetByFarmerAsync(string farmerUserId)
        => Task.FromResult(Entries.Where(entry => entry.FarmerUserId == farmerUserId).ToList());

    public Task<List<MandEFarmActivity>> GetMandELogsAsync(ListQueryParams args)
        => Task.FromResult(Entries.Where(entry =>
            entry.BelongToBusinessCode == args.businessCode &&
            (string.IsNullOrWhiteSpace(args.organizationCode) ||
             entry.OrganizationCode == args.organizationCode)).ToList());

    public Task<List<MandEFarmActivity>> GetMandELogsAsync(long subActivityId, ListQueryParams args)
        => Task.FromResult(Entries.Where(entry =>
            entry.MandESubActivityId == subActivityId &&
            entry.BelongToBusinessCode == args.businessCode &&
            (string.IsNullOrWhiteSpace(args.organizationCode) ||
             entry.OrganizationCode == args.organizationCode)).ToList());
}
