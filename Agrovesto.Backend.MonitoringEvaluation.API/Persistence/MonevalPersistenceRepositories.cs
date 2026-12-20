using System.Text.Json;
using Agrovesto.Backend.Core.Interfaces.Services;
using Agrovesto.Backend.Core.Models.Businesses;
using Agrovesto.Backend.Core.Models.Common.MandEService;
using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.Infrastructure.Entities.Businesses;
using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;
using Agrovesto.Backend.Infrastructure.Logic.Repositories;
using Agrovesto.Backend.Infrastructure.Logic.Repositories.MandEService;
using Agrovesto.Backend.Infrastructure.Logic.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Persistence;

/// <summary>Tenant-scoped activity catalogue repository backed by the Moneval database.</summary>
public sealed class MonevalMandERepositories(MonevalDataContext db) : IMandERepositories
{
    public async Task CreateActivityTypes(MandEActivityType entry)
    {
        db.MandEActivityTypes.Add(entry);
        await db.SaveChangesAsync();
    }

    public async Task CreateActivityTypesSubActivities(MandESubActivity entry)
    {
        db.MandESubActivities.Add(entry);
        await db.SaveChangesAsync();
    }

    public async Task<MandEFieldDefinition> AddFieldDefinitionAsync(MandEFieldDefinition field)
    {
        db.MandEFieldDefinitions.Add(field);
        await db.SaveChangesAsync();
        return field;
    }

    public async Task<IEnumerable<MandEFieldDefinition>> AddBulkFieldDefinitionAsync(
        IEnumerable<MandEFieldDefinition> fields)
    {
        db.MandEFieldDefinitions.AddRange(fields);
        await db.SaveChangesAsync();
        return fields;
    }

    public async Task<List<MandEActivityType>> GetActivityTypesAsync(
        string businessCode, ListQueryParams query)
    {
        var activityTypes = db.MandEActivityTypes.AsNoTracking()
            .Where(x => x.BelongToBusinessCode == businessCode);

        if (!string.IsNullOrWhiteSpace(query.organizationCode))
        {
            activityTypes = activityTypes.Where(x => x.OrganizationCode == query.organizationCode);
        }

        return await activityTypes.ToListAsync();
    }

    public Task<List<MandESubActivity>> GetSubActivitiesByTypeAsync(
        long activityTypeId, string businessCode, string? organizationCode) =>
        db.MandESubActivities.AsNoTracking()
            .Where(x => x.MandEActivityTypeId == activityTypeId
                && x.BelongToBusinessCode == businessCode
                && (string.IsNullOrWhiteSpace(organizationCode) || x.OrganizationCode == organizationCode))
            .OrderBy(x => x.Name)
            .ToListAsync();

    public Task<List<MandESubActivity>> GetSubActivitiesAsync(
        long subactivityId, string businessCode, string? organizationCode) =>
        db.MandESubActivities.AsNoTracking()
            .Where(x => x.Id == subactivityId
                && x.BelongToBusinessCode == businessCode
                && (string.IsNullOrWhiteSpace(organizationCode) || x.OrganizationCode == organizationCode))
            .OrderBy(x => x.Name)
            .ToListAsync();

    public Task<List<MandEFieldDefinition>> GetFieldsAsync(
        long subActivityId, string businessCode, string? organizationCode) =>
        db.MandEFieldDefinitions.AsNoTracking()
            .Where(x => x.MandESubActivityId == subActivityId
                && x.BelongToBusinessCode == businessCode
                && (string.IsNullOrWhiteSpace(organizationCode) || x.OrganizationCode == organizationCode))
            .OrderBy(x => x.Label)
            .ToListAsync();
}

/// <summary>Farm activity-entry repository backed by the Moneval database.</summary>
public sealed class MonevalActivityEntryRepository(MonevalDataContext db) : IActivityEntryRepository
{
    public async Task AddAsync(MandEFarmActivity entry)
    {
        db.MandEFarmActivities.Add(entry);
        await db.SaveChangesAsync();
    }

    public Task<List<MandEFarmActivity>> GetByFarmerAsync(string farmerUserId) =>
        db.MandEFarmActivities.AsNoTracking()
            .Where(x => x.FarmerUserId == farmerUserId)
            .OrderByDescending(x => x.ActivityDate)
            .ToListAsync();

    public Task<List<MandEFarmActivity>> GetMandELogsAsync(ListQueryParams args)
    {
        var query = db.MandEFarmActivities.AsNoTracking()
            .Where(x => x.BelongToBusinessCode == args.businessCode);

        if (!string.IsNullOrWhiteSpace(args.organizationCode))
        {
            query = query.Where(x => x.OrganizationCode == args.organizationCode);
        }

        return query.OrderByDescending(x => x.ActivityDate).ToListAsync();
    }

    public Task<List<MandEFarmActivity>> GetMandELogsAsync(long subActivityId, ListQueryParams args)
    {
        var query = db.MandEFarmActivities.AsNoTracking()
            .Where(x => x.MandESubActivityId == subActivityId
                && x.BelongToBusinessCode == args.businessCode);

        if (!string.IsNullOrWhiteSpace(args.organizationCode))
        {
            query = query.Where(x => x.OrganizationCode == args.organizationCode);
        }

        return query.OrderByDescending(x => x.ActivityDate).ToListAsync();
    }
}

/// <summary>Dataset, field, record and chart repository backed by the Moneval database.</summary>
public sealed class MonevalMandEServiceRepository(MonevalDataContext db) : IMandEServiceRepository
{
    public async Task AddRecordAsync(MandERecord record)
    {
        db.MandERecords.Add(record);
        await db.SaveChangesAsync();
    }

    public async Task UpdateRecordAsync(MandERecord record)
    {
        db.MandERecords.Update(record);
        await db.SaveChangesAsync();
    }

    public async Task AddDataSetAsync(MandEDataset dataset)
    {
        db.MandEDatasets.Add(dataset);
        await db.SaveChangesAsync();
    }

    public async Task AddFieldAsync(MandEDataFieldDefinition field)
    {
        db.MandEDataFieldDefinitions.Add(field);
        await db.SaveChangesAsync();
    }

    public async Task<IEnumerable<MandEDataFieldDefinition>> AddBulkFieldDefinitionAsync(
        IEnumerable<MandEDataFieldDefinition> fields)
    {
        db.MandEDataFieldDefinitions.AddRange(fields);
        await db.SaveChangesAsync();
        return fields;
    }

    public Task<List<MandERecord>> GetRecordByDatasetAsync(long datasetId, ListQueryParams query)
    {
        var businessCode = query.businessCode?.Trim();
        var organizationCode = query.organizationCode?.Trim();

        return db.MandERecords.AsNoTracking()
            .Where(x => x.MandEDatasetId == datasetId
                && x.BelongToBusinessCode == businessCode
                && (string.IsNullOrEmpty(organizationCode) || x.OrganizationCode == organizationCode))
            .ToListAsync();
    }

    public async Task<IEnumerable<MandEDataset>> GetDataSetAsync(ListQueryParams query)
    {
        var datasets = db.MandEDatasets.AsNoTracking()
            .Where(x => x.BelongToBusinessCode == query.businessCode);

        if (!string.IsNullOrWhiteSpace(query.organizationCode))
        {
            datasets = datasets.Where(x => x.OrganizationCode == query.organizationCode);
        }

        if (query.Id > 0)
        {
            datasets = datasets.Where(x => x.Id == query.Id);
        }

        return await datasets
            .Include(x => x.Fields)
            .Include(x => x.Records)
            .ToListAsync();
    }

    public Task<List<MandEDataFieldDefinition>> GetFieldByDatasetAsync(long datasetId) =>
        db.MandEDataFieldDefinitions.AsNoTracking()
            .Where(x => x.MandEDatasetId == datasetId)
            .Include(x => x.MandEDataset)
            .OrderBy(x => x.Order)
            .ToListAsync();

    public async Task AddChartAsync(MandEChartDefinition chart)
    {
        db.MandEChartDefinitions.Add(chart);
        await db.SaveChangesAsync();
    }

    public async Task<IEnumerable<MandEChartDefinition>> GetChartByDatasetAsync(long datasetId) =>
        await db.MandEChartDefinitions.AsNoTracking()
            .Where(x => x.MandEDatasetId == datasetId)
            .ToListAsync();

    public Task<long> GetFieldCountAsync(long datasetId) =>
        db.MandEDataFieldDefinitions.LongCountAsync(x => x.MandEDatasetId == datasetId);

    public Task<long> GetRecordCountAsync(long datasetId) =>
        db.MandERecords.LongCountAsync(x => x.MandEDatasetId == datasetId);

    public async Task<List<DatasetRecordDto>> GetRecentRecordsAsync(long datasetId, int limit = 5)
    {
        var records = await db.MandERecords.AsNoTracking()
            .Where(x => x.MandEDatasetId == datasetId)
            .OrderByDescending(x => x.CreatedOn)
            .Take(limit)
            .ToListAsync();

        return records.Select(record => new DatasetRecordDto
        {
            Id = record.Id,
            CreatedOn = record.CreatedOn,
            Values = JsonSerializer.Deserialize<Dictionary<string, object>>(record.DataJson)
                ?? new Dictionary<string, object>()
        }).ToList();
    }

    public async Task<MandERecord> GetRecordByIdAsync(ListQueryParams query)
    {
        var businessCode = query.businessCode?.Trim();
        var organizationCode = query.organizationCode?.Trim();

        var record = await db.MandERecords
            .Where(x => x.Id == query.Id
                && x.BelongToBusinessCode == businessCode
                && (string.IsNullOrEmpty(organizationCode) || x.OrganizationCode == organizationCode))
            .FirstOrDefaultAsync();

        return record!;
    }
}

/// <summary>
/// Moneval outbox writer. It shares the same scoped context as the M&amp;E repositories so
/// Enqueue participates in the unit of work saved by the Moneval persistence operation.
/// </summary>
public sealed class MonevalOutboxWriter(
    MonevalDataContext context,
    IOptions<OutboxOptions> options,
    TimeProvider timeProvider) : IOutboxWriter
{
    public void Enqueue(string eventType, object payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentNullException.ThrowIfNull(payload);

        context.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            Payload = JsonSerializer.Serialize(payload),
            Source = options.Value.Source,
            CreatedOn = timeProvider.GetUtcNow().UtcDateTime,
            IsProcessed = false
        });
    }
}
