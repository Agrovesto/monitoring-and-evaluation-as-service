using Agrovesto.Backend.Core.Exceptions;
using Agrovesto.Backend.Core.Interfaces.Repositories;
using Agrovesto.Backend.Core.Models.Businesses;
using Agrovesto.Backend.Core.Models.Businesses.MandE;
using Agrovesto.Backend.Core.Models.Common.MandEService;
using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.Infrastructure.Entities.Businesses;
using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;
using Agrovesto.Backend.Infrastructure.Logic.Repositories;
using Agrovesto.Backend.Infrastructure.Logic.Repositories.MandEService;
using Agrovesto.Backend.Infrastructure.Logic.Services.MandE;
using CsvHelper;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Agrovesto.Backend.Core.Diagnostics;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Formats.Asn1;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Agrovesto.Backend.Infrastructure.Logic.Managers
{
   
    public interface IMandEActivityManager
    {
        Task<IEnumerable<MandEActivityTypeModel>> GetActivityTypesAsync(string userId, ListQueryParams query)
        ;
        Task<IEnumerable<SubMandEActivityModel>> GetSubActivitiesAsync(long activityTypeId, ListQueryParams query);
        Task<IEnumerable<TrackableMandEFieldModel>> GetFieldsAsync(long subActivityId, ListQueryParams query);
        Task<long> SubmitEntryAsync(SubmitFarmerActivityEntryModel dto, BusinessRegistrationArgs args);
        Task<List<MandEActivityLogModel>> GetMandELogsAsync(ListQueryParams args);
        Task<List<MandEActivityLogModel>> GetMandELogsAsync(long subActivityId, ListQueryParams args);
        Task<long> CreateActivityTypes(CreateMandEActivityTypeModel dto, ListQueryParams args);
        Task<long> CreateActivityTypeSubActivities(CreateMandESubActivityModel dto, ListQueryParams args);
        Task<IEnumerable<MandEFieldDefinition>> CreateFieldsBulkAsync(IEnumerable<CreateMandEFieldDefinitionModel> models, ListQueryParams args);
        Task<MandEFieldDefinition> CreateFieldAsync(MandEFieldDefinition model,  ListQueryParams args);
        Task<long> CreateDatasetAsync(CreateMandEDatasetDto dto, ListQueryParams args);
        Task<IEnumerable<MandEDatasetListDto>> GetDatasetsAsync(ListQueryParams args);
        Task<long> CreateDataSetFieldAsync(
            //long datasetId, 
            CreateMandEFieldDto dto, ListQueryParams args);
        Task<IEnumerable<MandEFieldDto>> GetDataSetFieldsAsync(long datasetId, ListQueryParams query);
        Task<long> CreateDataSetRecordAsync(long datasetId, CreateMandERecordDto dto, ListQueryParams args);
        Task<IEnumerable<MandERecordDto>> GetDataSetRecordsAsync(long datasetId, ListQueryParams args);
        Task<BulkUploadResultDto> BulkDataSetFieldUploadAsync(long datasetId, IFormFile file, ListQueryParams args);
        Task<IEnumerable<ChartDataPoint>> AggregateAsync(
        MandEChartDefinition chart,
        IEnumerable<MandERecord> records);
        Task<long> CreateChartAsync(long datasetId, CreateMandEChartDto dto, ListQueryParams query);
        Task<IEnumerable<MandEChartDefinition>> GetChartsAsync(long datasetId, ListQueryParams query);
        // Task EnsureRoleAsync(long datasetId, string userId, string requiredRole);
        Task<DatasetOverviewDto> GetDatasetOverviewAsync(ListQueryParams query);
        Task UpdateDataSetRecordAsync(long recordId, UpdateMandERecordDto dto, ListQueryParams args);
    }

    public class MandEActivityManager : IMandEActivityManager
    {
        // The service's activity source and instruments live in one place,
        // MonevalMeters. A second Meter with the same name published duplicate
        // instruments under the same names, so consumers saw each series twice.
        private static readonly ActivitySource Telemetry = MonevalMeters.ActivitySource;

        private static void Tag(Activity? activity, ListQueryParams args)
        {
            if (activity is null) return;
            activity.SetTag("moneval.business_code", args.businessCode);
            if (!string.IsNullOrWhiteSpace(args.organizationCode))
            {
                activity.SetTag("moneval.organization_code", args.organizationCode);
            }
        }
        private readonly IFarmerRepository _farmerRepository;
        private readonly IMandERepositories _catalog;
        private readonly IActivityEntryRepository _entries;
        private readonly DataContext _db;
        private readonly IBusinessRepository _businessRepository;
        private readonly ILogger<MandEActivityManager> _log;
        private readonly IMandEFormulaEngine _formulaEngine;
        private readonly IMandEServiceRepository _mandEServiceRepository;

        /// <summary>
        /// Resolves and validates the business/organization boundary from persisted memberships.
        /// Never trusts a businessCode or organizationCode merely because it arrived in a query string.
        /// </summary>
        private async Task EnsureBusinessAccessAsync(ListQueryParams args)
        {
            if (args is null || string.IsNullOrWhiteSpace(args.UserId))
            {
                throw new UnauthorizedAccessException("An authenticated user identity is required.");
            }

            if (string.IsNullOrWhiteSpace(args.businessCode))
            {
                throw new UnauthorizedAccessException("A business code is required.");
            }

            var businessCode = args.businessCode.Trim();
            var userId = args.UserId.Trim();

            var business = await _db.Businesses.AsNoTracking()
                .SingleOrDefaultAsync(x =>
                    x.BusinessCode == businessCode &&
                    x.IsActive &&
                    !x.IsSuspended);

            if (business is null)
            {
                throw new UnauthorizedAccessException("The requested business is unavailable.");
            }

            var isOwner = string.Equals(business.UserId, userId, StringComparison.Ordinal);
            var isTenantMember = await _db.UserBusinesses.AsNoTracking().AnyAsync(x =>
                x.UserId == userId &&
                x.BusinessId == business.BusinessId &&
                x.IsActive);

            var workerLinks = await _db.BusinessWorkers.AsNoTracking()
                .Where(x => x.UserId == userId && x.BusinessId == business.BusinessId && x.IsActive)
                .Select(x => new { x.OrganizationCode, x.IsOwner })
                .ToListAsync();

            var linkedOrganizationCodes = await _db.Organizations.AsNoTracking()
                .Where(org => org.IsActive &&
                    (org.BusinessCode == businessCode ||
                     org.OrganizationBusinesses.Any(link =>
                         link.BusinessId == business.BusinessId && link.IsActive)))
                .Select(org => org.OrganizationCode)
                .Where(code => code != null && code != "")
                .Distinct()
                .ToListAsync();

            var organizationOwnerCodes = await _db.Organizations.AsNoTracking()
                .Where(org => org.UserId == userId && org.IsActive &&
                    (org.BusinessCode == businessCode ||
                     org.OrganizationBusinesses.Any(link =>
                         link.BusinessId == business.BusinessId && link.IsActive)))
                .Select(org => org.OrganizationCode)
                .Where(code => code != null && code != "")
                .Distinct()
                .ToListAsync();

            var userOrganizationCodes = await _db.UserOrganizations.AsNoTracking()
                .Where(link => link.UserId == userId && link.IsActive)
                .Where(link => linkedOrganizationCodes.Contains(link.OrganizationCode))
                .Select(link => link.OrganizationCode)
                .Distinct()
                .ToListAsync();

            var workerOrganizationCodes = workerLinks
                .Where(worker => !string.IsNullOrWhiteSpace(worker.OrganizationCode))
                .Select(worker => worker.OrganizationCode!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var permittedOrganizationCodes = workerOrganizationCodes
                .Concat(organizationOwnerCodes.Where(code => code != null).Select(code => code!))
                .Concat(userOrganizationCodes)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Business-wide worker access is explicit. An ordinary worker with no
            // assigned organization must not gain access to every organization.
            var workerHasBusinessWideAccess = workerLinks.Any(worker => worker.IsOwner);
            var hasBusinessWideAccess = isOwner || isTenantMember || workerHasBusinessWideAccess;

            if (!hasBusinessWideAccess && permittedOrganizationCodes.Count == 0)
            {
                throw new UnauthorizedAccessException("The authenticated user is not a member of the requested business.");
            }

            if (!string.IsNullOrWhiteSpace(args.organizationCode))
            {
                var requestedOrganization = args.organizationCode.Trim();
                if (!linkedOrganizationCodes.Contains(requestedOrganization, StringComparer.OrdinalIgnoreCase))
                {
                    throw new UnauthorizedAccessException("The requested organization is not linked to this business.");
                }

                if (!hasBusinessWideAccess && !permittedOrganizationCodes.Contains(requestedOrganization))
                {
                    throw new UnauthorizedAccessException("The authenticated user is not a member of the requested organization.");
                }

                args.organizationCode = requestedOrganization;
            }
            else if (!hasBusinessWideAccess)
            {
                if (permittedOrganizationCodes.Count > 1)
                {
                    throw new InvalidOperationException(
                        "The authenticated user belongs to multiple organizations in this business. Supply organizationCode.");
                }

                args.organizationCode = permittedOrganizationCodes.Single();
            }
            else
            {
                args.organizationCode = null;
            }
        }

        private async Task<MandEDataset> RequireDatasetAccessAsync(ListQueryParams args, long datasetId)
        {
            await EnsureBusinessAccessAsync(args);

            var query = new ListQueryParams
            {
                Id = datasetId,
                businessCode = args.businessCode,
                organizationCode = args.organizationCode,
                UserId = args.UserId,
                PageNumber = 1,
                PageSize = 1
            };

            var dataset = (await _mandEServiceRepository.GetDataSetAsync(query))
                .SingleOrDefault();

            return dataset ?? throw new UnauthorizedAccessException(
                "The requested dataset does not belong to the authenticated business/organization scope.");
        }
        public MandEActivityManager(ILogger<MandEActivityManager> log, IFarmerRepository farmerRepository, 
            IBusinessRepository businessRepository, 
            IMandERepositories catalog, IActivityEntryRepository entries,
            DataContext db,
            IMandEServiceRepository mandEServiceRepository,
            IMandEFormulaEngine formulaEngine)
        { _catalog = catalog; 
            _entries = entries;
            _businessRepository = businessRepository;
            _formulaEngine = formulaEngine; 
            _farmerRepository = farmerRepository;
            _db = db;
            _log = log;
            _mandEServiceRepository = mandEServiceRepository;
        }

        //check if organizationcode is present
        //only return for the specified organzation otherwise, return for the business

        public async Task<long> CreateActivityTypes(CreateMandEActivityTypeModel dto, ListQueryParams args)
        {
            await EnsureBusinessAccessAsync(args);
            try
            {
                var business = await _businessRepository.GetBusinessByCodeAsync(args.businessCode)
             ?? throw new Exception("Business does not exist");

                // Validate sub-activity belongs to activity type
                var sub = await _catalog.GetActivityTypesAsync(args.businessCode, args);
               if(sub != null && sub.Any(s =>s.Name == dto.Name))
                {
                    throw new InvalidOperationException("Activity Type with the same name already exists.");
                }
                
                var entry = new MandEActivityType
                {
                  Description= dto.Description,
                  Name= dto.Name,
                    BelongToBusinessCode= args.businessCode,
                    OrganizationCode= args.organizationCode
                };
                await _catalog.CreateActivityTypes(entry);
                return entry.Id;
            }
            catch (Exception ex)
            {
                throw new Exception($"{ex.Message}", ex);
            }


        }


        public async Task<long> CreateActivityTypeSubActivities(CreateMandESubActivityModel dto, ListQueryParams args)
        {
            await EnsureBusinessAccessAsync(args);
            try
            {
                var business = await _businessRepository.GetBusinessByCodeAsync(args.businessCode)
             ?? throw new Exception("Business does not exist");

                // Validate the parent activity type actually exists. The previous
                // check asked for a list, which is never null - so sub-activities
                // were happily created against a non-existent parent.
                var activityTypes = await _catalog.GetActivityTypesAsync(args.businessCode, args);
                if (activityTypes is null || activityTypes.All(t => t.Id != args.Id))
                {
                    throw new InvalidOperationException("Activity Type does not exist.");
                }

                var entry = new MandESubActivity
                {
                    Description = dto.Description,
                    Name = dto.Name,
                    MandEActivityTypeId=args.Id,
                    BelongToBusinessCode = args.businessCode,
                    OrganizationCode = args.organizationCode
                };
                await _catalog.CreateActivityTypesSubActivities(entry);
                return entry.Id;
            }
            catch (Exception ex)
            {
                throw new Exception($"{ex.Message}", ex);
            }


        }

        public async Task<MandEFieldDefinition> CreateFieldAsync(MandEFieldDefinition model, ListQueryParams args)
        {
            await EnsureBusinessAccessAsync(args);
            // Resolve the sub-activity inside the authenticated business/organization.
            var subActivity = (await _catalog.GetSubActivitiesAsync(
                model.MandESubActivityId, args.businessCode!, args.organizationCode)).FirstOrDefault();
            if (subActivity is null)
                throw new UnauthorizedAccessException("The sub-activity is outside the authenticated business/organization scope.");

            var exists = (await _catalog.GetFieldsAsync(
                    model.MandESubActivityId, args.businessCode!, args.organizationCode))
                .Any(field => field.Key.Equals(model.Key, StringComparison.OrdinalIgnoreCase));

            if (exists)
                throw new InvalidOperationException($"Field with key '{model.Key}' already exists for this sub-activity.");
            model.BelongToBusinessCode = args.businessCode;
            model.OrganizationCode = args.organizationCode;
            model.MandESubActivityId=args.Id;
            return await _catalog.AddFieldDefinitionAsync(model);
        }

        public async Task<IEnumerable<MandEFieldDefinition>> CreateFieldsBulkAsync(IEnumerable<CreateMandEFieldDefinitionModel> models, ListQueryParams args)
        {
            await EnsureBusinessAccessAsync(args);
            try
            {
                var business = await _businessRepository.GetBusinessByCodeAsync(args.businessCode)
             ?? throw new Exception("Business does not exist");

                var subActivity = (await _catalog.GetSubActivitiesAsync(
                    args.Id, args.businessCode!, args.organizationCode)).FirstOrDefault();
                if (subActivity is null)
                    throw new UnauthorizedAccessException("The sub-activity is outside the authenticated business/organization scope.");

                var existingFields = (await _catalog.GetFieldsAsync(
                        args.Id, args.businessCode!, args.organizationCode))
                    .Select(field => field.Key.ToLowerInvariant())
                    .ToHashSet(StringComparer.Ordinal);

                var toInsert = models
                    .Where(d => !existingFields.Contains(d.Key.ToLower()))
                    .Select(d => new MandEFieldDefinition
                    {
                        MandESubActivityId = args.Id,
                        Label = d.Label,
                        Key = d.Key,
                        Type = d.Type,
                        OptionsJson = d.Options != null ? JsonSerializer.Serialize(d.Options) : null,
                        IsRequired = d.IsRequired,
                        BelongToBusinessCode = args.businessCode,
                        OrganizationCode = args.organizationCode
                    })
                    .ToList();

                if (!toInsert.Any())
                    return Enumerable.Empty<MandEFieldDefinition>();
                return await _catalog.AddBulkFieldDefinitionAsync(toInsert);
            }
            catch (UnauthorizedAccessException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new Exception($"{ex.Message}", ex);
            }

        }
        public async Task<IEnumerable<MandEActivityTypeModel>> GetActivityTypesAsync(string userId, ListQueryParams query)
        {
            await EnsureBusinessAccessAsync(query);
            try
            {
                query.PageNumber = (query.PageNumber - 1) * query.PageSize;
                var business = await _businessRepository.GetBusinessByUserIdAsync(userId);
                if (business == null && !string.IsNullOrWhiteSpace(query.businessCode))
                {
                    business = await _businessRepository.GetBusinessByCodeAsync(query.businessCode);
                }
                if (business == null)
                {
                    throw new BaseException(Core.Enums.ExceptionType.NOTFOUND, "No Record Found");
                }

                var activityTypes = await _catalog.GetActivityTypesAsync(business.BusinessCode, query);

                if (activityTypes == null) return null;
                return activityTypes.Select(a => new MandEActivityTypeModel(a.Id, a.Name, a.Description, a.BelongToBusinessCode, a.OrganizationCode));
            

            }
            catch (BaseException ex)
            {
                _log.LogError($"Error retrieving Agents: {ex.Message}");
                throw;
            }
            catch (Exception ex)
            {
                _log.LogError($"Unexpected error retrieving Agents: {ex.Message}");
                throw new NotFoundException("No Record Found");
            }
            }
        public async Task<IEnumerable<SubMandEActivityModel>> GetSubActivitiesAsync(long activityTypeId, ListQueryParams query)
        {
            await EnsureBusinessAccessAsync(query);
            var allowedTypes = await _catalog.GetActivityTypesAsync(query.businessCode!, query);
            if (allowedTypes is null || !allowedTypes.Any(x => x.Id == activityTypeId))
                throw new UnauthorizedAccessException("The activity type is outside the authenticated business/organization scope.");

            var subActivities = await _catalog.GetSubActivitiesByTypeAsync(
                activityTypeId, query.businessCode!, query.organizationCode);
            return subActivities.Select(s =>
                new SubMandEActivityModel(s.Id, s.MandEActivityTypeId, s.Name, s.Description,
                    s.BelongToBusinessCode, s.OrganizationCode));
        }

        public async Task<IEnumerable<TrackableMandEFieldModel>> GetFieldsAsync(long subActivityId, ListQueryParams query)
        {
            await EnsureBusinessAccessAsync(query);
            var subActivity = (await _catalog.GetSubActivitiesAsync(
                subActivityId, query.businessCode!, query.organizationCode)).FirstOrDefault();
            if (subActivity is null)
                throw new UnauthorizedAccessException("The sub-activity is outside the authenticated business/organization scope.");

            var fields = await _catalog.GetFieldsAsync(subActivityId, query.businessCode!, query.organizationCode);
            return fields.Select(f => new TrackableMandEFieldModel(
                f.Id, f.MandESubActivityId, f.Label, f.Key, f.Type, f.IsRequired,
                string.IsNullOrWhiteSpace(f.OptionsJson) ? null :
                System.Text.Json.JsonSerializer.Deserialize<string[]>(f.OptionsJson),f.BelongToBusinessCode,f.OrganizationCode
                
                
            ));
        }

        public async Task<long> SubmitEntryAsync(SubmitFarmerActivityEntryModel dto, BusinessRegistrationArgs args)
        {
            await EnsureBusinessAccessAsync(new ListQueryParams
            {
                UserId = args.UserId,
                businessCode = args.businessCode,
                organizationCode = args.organizationCode
            });
            try
            {
                var business = await _businessRepository.GetBusinessByCodeAsync(args.businessCode)
             ?? throw new Exception("Business does not exist");
                var farmer = await _farmerRepository.GetFarmerByUserId(dto.FarmerUserId, args.organizationCode);
                if (farmer == null) throw new Exception("Farmer does not exist");

                // Validate sub-activity belongs to activity type
                var sub = (await _catalog.GetSubActivitiesAsync(
                    dto.SubActivityId,
                    args.businessCode!,
                    args.organizationCode))
                .SingleOrDefault(s => s.MandEActivityTypeId == dto.ActivityTypeId);
            if (sub is null) throw new InvalidOperationException("Invalid ActivityType/SubActivity combination.");

            // M&E catalogue and activity data live in the dedicated Moneval database;
            // business/tenant authorization above continues to use the shared DataContext.
            var fields = await _catalog.GetFieldsAsync(
                dto.SubActivityId,
                args.businessCode!,
                args.organizationCode);

            var requiredMissing = fields.Where(f => 
            f.IsRequired && 
            !dto.FieldData.ContainsKey(f.Key)).ToList();
            if (requiredMissing.Any())
                throw new InvalidOperationException("Missing required fields: " + string.Join(", ", requiredMissing.Select(x => x.Key)));

            var entry = new MandEFarmActivity
            {
               FarmerName= farmer.Name,
               CreatedOn= DateTimeOffset.Now,
                FarmerUserId = dto.FarmerUserId,
                FarmPlotId = dto.FarmPlotId,
                MandEActivityTypeId = dto.ActivityTypeId,
                MandESubActivityId = dto.SubActivityId,
                ActivityDate = dto.ActivityDate == default ? DateTime.UtcNow : dto.ActivityDate,
                PerformedByUserId = args.UserId,
                DataJson = System.Text.Json.JsonSerializer.Serialize(dto.FieldData),
                AttachmentUrl = dto.AttachmentUrl,
                BelongToBusinessCode = dto.BelongToBusinessCode,
                OrganizationCode = args.organizationCode,
                Notes = dto.Notes,
            };
            await _entries.AddAsync(entry);
            return entry.Id;
            }
            catch (Exception ex)
            {
                throw new Exception($"{ex.Message}", ex);
            }


        }



        public async Task<List<MandEActivityLogModel>> GetMandELogsAsync(ListQueryParams args)
        {
            await EnsureBusinessAccessAsync(args);
            var logs = await _entries.GetMandELogsAsync(args);
            return logs.Select(l => new MandEActivityLogModel
            {
                Id = l.Id,
                FarmerUserId = l.FarmerUserId,
                FarmPlotId = l.FarmPlotId,
                ActivityTypeId = l.MandEActivityTypeId,
                SubActivityId = l.MandESubActivityId,
                ActivityDate = l.ActivityDate.Date,
                Notes = l.Notes,
                AttachmentUrl = l.AttachmentUrl,
                FieldData = string.IsNullOrWhiteSpace(l.DataJson)
    ? new Dictionary<string, object>()
    : JsonSerializer.Deserialize<Dictionary<string, object>>(l.DataJson)

            }).ToList();
        }

        public async Task<List<MandEActivityLogModel>> GetMandELogsAsync(long subActivityId, ListQueryParams args)
        {
            await EnsureBusinessAccessAsync(args);
            var subActivity = (await _catalog.GetSubActivitiesAsync(
                subActivityId, args.businessCode!, args.organizationCode)).FirstOrDefault();
            if (subActivity is null)
                throw new UnauthorizedAccessException("The sub-activity is outside the authenticated business/organization scope.");

            var logs = await _entries.GetMandELogsAsync(subActivityId, args);
            return logs.Select(l => new MandEActivityLogModel
            {
                Id = l.Id,
                FarmerUserId = l.FarmerUserId,
                FarmPlotId = l.FarmPlotId,
                ActivityTypeId = l.MandEActivityTypeId,
                SubActivityId = l.MandESubActivityId,
                ActivityDate = l.ActivityDate.Date,
                Notes = l.Notes,
                AttachmentUrl = l.AttachmentUrl,
                FieldData = string.IsNullOrWhiteSpace(l.DataJson)
    ? new Dictionary<string, object>()
    : JsonSerializer.Deserialize<Dictionary<string, object>>(l.DataJson)

            }).ToList();
        }

        public async Task<long> CreateDatasetAsync(CreateMandEDatasetDto dto, ListQueryParams args)
        {
            await EnsureBusinessAccessAsync(args);
            using var activity = Telemetry.StartActivity("moneval.dataset.create");
            try
            {
                var business = await _businessRepository.GetBusinessByCodeAsync(args.businessCode)
             ?? throw new Exception("Business does not exist");

                // Validate sub-activity belongs to activity type
                var sub = await _mandEServiceRepository.GetDataSetAsync(args);
                if (sub != null && sub.Any(s => s.Name == dto.Name && s.MandEOwnerType.ToString() == dto.OwnerType))
                {
                    throw new InvalidOperationException("Dataset with the same name already exists.");
                }

                var entry = new MandEDataset
                {
                    Description = dto.Description,
                    Name = dto.Name,
                    CreatedOn= DateTimeOffset.UtcNow,
                    BelongToBusinessCode = args.businessCode,
                    OrganizationCode = args.organizationCode,
                    MandEOwnerType = dto.OwnerType switch
                    {
                        "Individual" => MandEOwnerType.Individual,
                        "Organization" => MandEOwnerType.Organization,
                        "Business" => MandEOwnerType.Business,
                        "External" => MandEOwnerType.External,
                        _ => MandEOwnerType.Business
                    }
                };
                if(!string.IsNullOrEmpty(args.UserId)){
                    entry.OwnerId = args.UserId;
                }
                await _mandEServiceRepository.AddDataSetAsync(entry);

                activity?.SetTag("moneval.dataset.id", entry.Id);
                Tag(activity, args);
                MonevalMeters.DatasetsCreated.Add(1, new KeyValuePair<string, object?>("owner_type", entry.MandEOwnerType.ToString()));
                return entry.Id;
            }
            catch (Exception ex)
            {
                throw new Exception($"{ex.Message}", ex);
            }

        }

        public async Task<IEnumerable<MandEDatasetListDto>> GetDatasetsAsync(ListQueryParams args)
        {
            await EnsureBusinessAccessAsync(args);
            try
            {
                args.PageNumber = (args.PageNumber - 1) * args.PageSize;
                var business = await _businessRepository.GetBusinessByCodeAsync(args.businessCode);
              
                if (business == null)
                {
                    throw new BaseException(Core.Enums.ExceptionType.NOTFOUND, "Business Record Not Found");
                }

                var dataSets = await _mandEServiceRepository.GetDataSetAsync(args);
                //Dataset name Purpose(short description) Number of fields Number of records Status: Draft / Active
                ///
                //
                if (dataSets == null) return null;

                // Counts come from the repository's aggregate queries rather than from
                // x.Fields / x.Records: the list query is only guaranteed to select the
                // columns it needs, so the navigation collections can legitimately be
                // empty (or null) on a materialised dataset.
                // IsLocked is derived from RecordCount on the DTO, so only the counts
                // need projecting here.
                var projected = new List<MandEDatasetListDto>(dataSets.Count());
                foreach (var dataSet in dataSets)
                {
                    projected.Add(new MandEDatasetListDto
                    {
                        Id = dataSet.Id,
                        Name = dataSet.Name,
                        Description = dataSet.Description,
                        FieldCount = await _mandEServiceRepository.GetFieldCountAsync(dataSet.Id),
                        RecordCount = await _mandEServiceRepository.GetRecordCountAsync(dataSet.Id)
                    });
                }

                return projected;
            }
            catch (BaseException ex)
            {
                _log.LogError($"Error retrieving Agents: {ex.Message}");
                throw;
            }
            catch (Exception ex)
            {
                _log.LogError($"Unexpected error retrieving Agents: {ex.Message}");
                throw new NotFoundException("No Record Found");
            }

        }

        public async Task<long> CreateDataSetFieldAsync(
            //long datasetId, 
            CreateMandEFieldDto dto, ListQueryParams args)
        {
            await EnsureBusinessAccessAsync(args);
            if (dto.IsComputed && string.IsNullOrWhiteSpace(dto.Formula))
                throw new InvalidOperationException("Computed field must have a formula.");

            if (dto.IsComputed && dto.Type != "number")
                throw new InvalidOperationException("Only number fields can be computed.");

            if (dto.Type == "select" && (dto.Options == null || !dto.Options.Any()))
                throw new InvalidOperationException("Select field must have options.");

            if (dto.Type == "reference" && dto.ReferenceDatasetId == null)
                throw new InvalidOperationException("Reference field must select a dataset.");

            await RequireDatasetAccessAsync(args, args.Id);
            var existing = await _mandEServiceRepository.GetFieldByDatasetAsync(args.Id);
                //datasetId);
            if (existing.Any(f => f.Key.Equals(dto.Key, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Field with key '{dto.Key}' already exists.");

            if (dto.IsComputed)
            {
                try
                {
                    _formulaEngine.Validate(dto.Formula!, dto.Key, existing);
                }
                catch (Exception)
                {
                    MonevalMeters.FormulaFailures.Add(1, new KeyValuePair<string, object?>("stage", "validate"));
                    throw;
                }
            }
            if (dto.Order <= 0)
                dto.Order = 1;


            var field = new MandEDataFieldDefinition
            {
                MandEDatasetId =args.Id, // datasetId,
                Name = dto.Name,
                Label = dto.Label,
                
                Key = dto.Key,
                Type = dto.Type,
                IsComputed = dto.IsComputed,
                Formula = dto.Formula,
                IsRequired = dto.IsRequired,
                Order = dto.Order,
                Options=dto.Options,
                BelongToBusinessCode = args.businessCode,
                OrganizationCode = args.organizationCode
            };

             await _mandEServiceRepository.AddFieldAsync(field);
            MonevalMeters.FieldsCreated.Add(1, new KeyValuePair<string, object?>("field_type", field.Type));
            return field.Id;

        }

        public async Task<IEnumerable<MandEFieldDto>> GetDataSetFieldsAsync(long datasetId, ListQueryParams query)
        {
            await RequireDatasetAccessAsync(query, datasetId);
            var fields = await _mandEServiceRepository.GetFieldByDatasetAsync(datasetId);

            var datasetNames = (await _mandEServiceRepository.GetDataSetAsync(new ListQueryParams
                                   {
                                       Id = datasetId,
                                       businessCode = query.businessCode,
                                       organizationCode = query.organizationCode,
                                       UserId = query.UserId,
                                       PageNumber = 1,
                                       PageSize = 1
                                   }))
                               ?.ToDictionary(d => d.Id, d => d.Name)
                               ?? new Dictionary<long, string>();

            return fields
                .OrderBy(f => f.Order)
                .Select(f => new MandEFieldDto(
                    f.Id,
                    f.Name,
                    f.Key,
                    f.Type,
                    f.IsComputed,
                    f.Formula,
                    f.IsRequired,
                    f.Order,
                    f.Options,
                    f.Label,
                    // The navigation property is only populated by EF; the in-memory
                    // repository hands back plain entities, so fall back to a lookup
                    // instead of dereferencing null.
                    f.MandEDataset?.Name ?? datasetNames.GetValueOrDefault(f.MandEDatasetId, string.Empty),
                    f.MandEDatasetId
                ));
        }

        public async Task<long> CreateDataSetRecordAsync(
     long datasetId,
     CreateMandERecordDto dto,
     ListQueryParams args)
        {
            await RequireDatasetAccessAsync(args, datasetId);
            try
            {
                var business = await _businessRepository.GetBusinessByCodeAsync(args.businessCode)
                    ?? throw new Exception("Business does not exist");

                var fields = await _mandEServiceRepository.GetFieldByDatasetAsync(datasetId);

                var inputData = new Dictionary<string, object>();
                var numericData = new Dictionary<string, decimal>();
    

                foreach (var field in fields)
                {
                    if (string.IsNullOrWhiteSpace(field.Key))
                        continue;

                    if (!dto.Data.TryGetValue(field.Key, out var rawValue))
                        continue;

                    if (rawValue is JsonElement jsonEl)
                    {
                        rawValue = UnwrapJsonElement(jsonEl);
                    }


                    if (rawValue == null)
                    {
                        inputData[field.Key] = null!;
                        continue;
                    }

                    switch (field.Type.ToLowerInvariant())
                    {
                        case "number":
                            inputData[field.Key] = rawValue == null
                                ? null!
                                : Convert.ToDecimal(rawValue);
                            numericData[field.Key] = Convert.ToDecimal(rawValue);
                            break;

                        case "boolean":
                        case "bool":
                            inputData[field.Key] = Convert.ToBoolean(rawValue);
                            break;

                        case "date":
                            inputData[field.Key] = Convert.ToDateTime(rawValue);
                            break;

                        case "select":
                        case "text":
                        case "reference":
                            inputData[field.Key] = rawValue?.ToString()!;
                            break;

                        default:
                            inputData[field.Key] = rawValue!;
                            break;
                    }
                }

                // ✅ Validate required fields
                var missing = fields
                    .Where(f =>
                        f.IsRequired &&
                        (!inputData.ContainsKey(f.Key) ||
                         inputData[f.Key] == null ||
                         string.IsNullOrWhiteSpace(inputData[f.Key]?.ToString())))
                    .Select(f => f.Key)
                    .ToList();

                if (missing.Any())
                {
                    MonevalMeters.RecordsRejected.Add(missing.Count);
                    throw new InvalidOperationException($"Missing fields: {string.Join(", ", missing)}");
                }

                // ✅ Compute derived fields
                foreach (var field in fields.Where(f => f.IsComputed))
                {
                    decimal value;
                    try
                    {
                        value = _formulaEngine.Evaluate(field.Formula!, numericData);
                    }
                    catch (Exception)
                    {
                        MonevalMeters.FormulaFailures.Add(1, new KeyValuePair<string, object?>("stage", "evaluate"));
                        throw;
                    }

                    inputData[field.Key] = value;
                    numericData[field.Key] = value; // 👈 allow chained formulas
                }


                var record = new MandERecord
                {
                    MandEDatasetId = datasetId,
                    DataJson = JsonSerializer.Serialize(inputData),
                    CreatedByUserId = args.UserId,
                    CreatedOn = DateTimeOffset.UtcNow,
                    BelongToBusinessCode = args.businessCode,
                    OrganizationCode = args.organizationCode
                };

                await _mandEServiceRepository.AddRecordAsync(record);

                MonevalMeters.RecordsCreated.Add(1, new KeyValuePair<string, object?>("dataset_id", datasetId));
                return record.Id;
            }
            catch (Exception ex)
            {
                throw new Exception(ex.Message, ex);
            }
        }

        public async Task UpdateDataSetRecordAsync(
            long recordId,
            UpdateMandERecordDto dto, // similar to CreateMandERecordDto but optional fields
            ListQueryParams args)
        {
            await EnsureBusinessAccessAsync(args);
            try
            {
                args.Id = recordId;
                // 1. Load record
                var record = await _mandEServiceRepository.GetRecordByIdAsync(args)
                    ?? throw new Exception("Record does not exist");

                await RequireDatasetAccessAsync(args, record.MandEDatasetId);

                // Business/organization scope is validated by RequireDatasetAccessAsync.
                if (record.BelongToBusinessCode != args.businessCode)
                    throw new UnauthorizedAccessException();

                // 2. Load dataset fields
                var fields = await _mandEServiceRepository.GetFieldByDatasetAsync(record.MandEDatasetId);

                // 3. Deserialize existing data
                var existingData = JsonSerializer.Deserialize<Dictionary<string, object>>(record.DataJson)
                                   ?? new Dictionary<string, object>();

                // Seed the numeric view with what the record already holds: computed
                // fields are recalculated from all of their inputs, not just the ones
                // this request happened to change.
                var numericData = new Dictionary<string, decimal>();
                foreach (var existingKey in existingData.Keys.ToList())
                {
                    var existingValue = existingData[existingKey];
                    if (existingValue is JsonElement existingElement)
                    {
                        existingValue = UnwrapJsonElement(existingElement);
                        existingData[existingKey] = existingValue;
                    }

                    if (existingValue is not null
                        && decimal.TryParse(
                            Convert.ToString(existingValue, CultureInfo.InvariantCulture),
                            NumberStyles.Number, CultureInfo.InvariantCulture, out var numeric))
                    {
                        numericData[existingKey] = numeric;
                    }
                }

                // 4. Merge updated fields
                foreach (var field in fields)
                {
                    if (string.IsNullOrWhiteSpace(field.Key))
                        continue;

                    if (!dto.Data.TryGetValue(field.Key, out var rawValue))
                        continue; // skip fields not in dto (i.e., not changed)

                    if (rawValue is JsonElement jsonEl)
                        rawValue = UnwrapJsonElement(jsonEl);

                    // Convert field types
                    switch (field.Type.ToLowerInvariant())
                    {
                        case "number":
                            var decVal = rawValue != null ? Convert.ToDecimal(rawValue) : 0m;
                            existingData[field.Key] = decVal;
                            numericData[field.Key] = decVal;
                            break;

                        case "boolean":
                        case "bool":
                            existingData[field.Key] = Convert.ToBoolean(rawValue);
                            break;

                        case "date":
                            existingData[field.Key] = Convert.ToDateTime(rawValue);
                            break;

                        case "select":
                        case "text":
                        case "reference":
                            existingData[field.Key] = rawValue?.ToString() ?? "";
                            break;

                        default:
                            existingData[field.Key] = rawValue!;
                            break;
                    }
                }

                // 5. Recompute computed fields
                foreach (var field in fields.Where(f => f.IsComputed))
                {
                    var value = _formulaEngine.Evaluate(field.Formula!, numericData);
                    existingData[field.Key] = value;
                    numericData[field.Key] = Convert.ToDecimal(value); // allow chained formulas
                }

                // 6. Validate required fields (optional)
                var missing = fields
                    .Where(f => f.IsRequired &&
                                (!existingData.ContainsKey(f.Key) ||
                                 existingData[f.Key] == null ||
                                 string.IsNullOrWhiteSpace(existingData[f.Key]?.ToString())))
                    .Select(f => f.Key)
                    .ToList();

                if (missing.Any())
                    throw new InvalidOperationException($"Missing fields: {string.Join(", ", missing)}");

                // 7. Save updated record
                record.DataJson = JsonSerializer.Serialize(existingData);
                record.UpdatedOn = DateTimeOffset.UtcNow;
                record.UpdatedByUserId = args.UserId;

                await _mandEServiceRepository.UpdateRecordAsync(record);
                MonevalMeters.RecordsUpdated.Add(1, new KeyValuePair<string, object?>("dataset_id", record.MandEDatasetId));
            }
            catch (UnauthorizedAccessException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new Exception(ex.Message, ex);
            }
        }
        /// <summary>Reads a JSON value as text, tolerating missing keys.</summary>
        private static string? Text(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.ToString()
        };

        /// <summary>
        /// Reads a JSON value as a number for aggregation, throwing rather than
        /// silently counting zero when the value cannot be interpreted.
        /// </summary>
        private static decimal Number(IReadOnlyDictionary<string, JsonElement> row, string key)
        {
            if (!row.TryGetValue(key, out var element))
            {
                throw new InvalidOperationException($"Cannot find column [{key}].");
            }

            return element.ValueKind switch
            {
                JsonValueKind.Number => element.GetDecimal(),
                JsonValueKind.String when decimal.TryParse(
                    element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                    => parsed,
                _ => throw new InvalidOperationException(
                    $"Value in column [{key}] is not numeric: {element.ValueKind}.")
            };
        }

        private static object? UnwrapJsonElement(JsonElement el)
        {
            return el.ValueKind switch
            {
                JsonValueKind.Number =>
                    el.TryGetDecimal(out var d) ? d : el.GetDouble(),

                JsonValueKind.String =>
                    el.GetString(),

                JsonValueKind.True => true,
                JsonValueKind.False => false,

                JsonValueKind.Null => null,

                _ => el.ToString()
            };
        }

        public async Task<IEnumerable<MandERecordDto>> GetDataSetRecordsAsync(long datasetId, ListQueryParams args)
        {
            await RequireDatasetAccessAsync(args, datasetId);
            var records = await _mandEServiceRepository.GetRecordByDatasetAsync(datasetId, args);

            return records.Select(r =>
            {
                // Safely handle null or empty JSON
                var data = string.IsNullOrWhiteSpace(r.DataJson)
                    ? new Dictionary<string, object>()    // empty dictionary if no data
                    : JsonSerializer.Deserialize<Dictionary<string, object>>(r.DataJson)
                      ?? new Dictionary<string, object>(); // fallback

                return new MandERecordDto(
                    r.Id,
                    data,
                    r.CreatedOn
                );
            });
        }

        public async Task<long> CreateChartAsync(long datasetId, CreateMandEChartDto dto, ListQueryParams query)
        {
            await RequireDatasetAccessAsync(query, datasetId);
            var chart = new MandEChartDefinition
            {
                MandEDatasetId = datasetId,
                ChartType = dto.ChartType,
                XKey = dto.XKey,
                YKey = dto.YKey,
                GroupByKey = dto.GroupByKey
            };

            await _mandEServiceRepository.AddChartAsync(chart);
            MonevalMeters.ChartsCreated.Add(1, new KeyValuePair<string, object?>("chart_type", chart.ChartType));
            return chart.Id;
        }

        public async Task<IEnumerable<MandEChartDefinition>> GetChartsAsync(long datasetId, ListQueryParams query)
        {
            await RequireDatasetAccessAsync(query, datasetId);
            return await _mandEServiceRepository.GetChartByDatasetAsync(datasetId);
        }
        public async Task<BulkUploadResultDto> BulkDataSetFieldUploadAsync(
    long datasetId,
    IFormFile file,
    ListQueryParams args)
        {
            await RequireDatasetAccessAsync(args, datasetId);
            var result = new BulkUploadResultDto();
            var fields = (await _mandEServiceRepository.GetFieldByDatasetAsync(datasetId)).ToList();

            using var reader = new StreamReader(file.OpenReadStream());
            using var csv = new CsvReader(reader, CultureInfo.InvariantCulture);

            var records = csv.GetRecords<dynamic>().ToList();
            result.Total = records.Count;

            foreach (var row in records)
            {
                try
                {
                    var data = ((IDictionary<string, object>)row)
                        .ToDictionary(k => k.Key, v => Convert.ToDecimal(v.Value));

                    await CreateDataSetRecordAsync(datasetId, new CreateMandERecordDto
                    {
                        Data = data.ToDictionary(x => x.Key, x => (object)x.Value)
                    }, args);

                    result.Success++;
                }
                catch (Exception ex)
                {
                    result.Failed++;
                    result.Errors.Add(ex.Message);
                }
            }

            return result;
        }
        public async Task<IEnumerable<ChartDataPoint>> AggregateAsync(
        MandEChartDefinition chart,
        IEnumerable<MandERecord> records)
        {
            // Deserialising into Dictionary<string, object> yields JsonElement values,
            // and JsonElement is not IConvertible, so Convert.ToDecimal used to throw
            // "Unable to cast object of type 'System.Text.Json.JsonElement'".
            var rows = records
                .Select(r => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(r.DataJson)
                             ?? new Dictionary<string, JsonElement>())
                .ToList();

            var grouped = chart.GroupByKey != null
                ? rows.GroupBy(r => r.TryGetValue(chart.GroupByKey!, out var key) ? Text(key) : null)
                : rows.GroupBy(_ => "ALL");

            // Materialised on purpose: a deferred projection would only surface a
            // malformed row when the caller enumerated it, which is not where the
            // failure belongs.
            return grouped
                .Select(g => new ChartDataPoint
                {
                    X = g.Key ?? "ALL",
                    Y = g.Sum(r => Number(r, chart.YKey))
                })
                .ToList();
        }
        //public async Task EnsureRoleAsync(long datasetId, string userId, string role)
        //{
        //    var permission = await _mandEServiceRepository.GetAsync(datasetId, userId);

        //    if (permission == null || permission.RoleRank < RoleRank(role))
        //        throw new UnauthorizedAccessException("Insufficient permission.");
        //}
        public async Task<DatasetOverviewDto> GetDatasetOverviewAsync(ListQueryParams query)
        {
            await RequireDatasetAccessAsync(query, query.Id);
            var fieldCount = await _mandEServiceRepository.GetFieldCountAsync(query.Id);
            var recordCount = await _mandEServiceRepository.GetRecordCountAsync(query.Id);
            //var validations = await _repo.GetFieldValidationsAsync(datasetId);
            var recentRecords = await _mandEServiceRepository.GetRecentRecordsAsync(query.Id, query.PageSize);
            //var activityLog = await _repo.GetActivityLogAsync(datasetId, 10);
            var datasets = await _mandEServiceRepository.GetDataSetAsync(query);
            var dataset = datasets.First(x => x.Id ==query.Id);
            var overview = new DatasetOverviewDto
            {
                Id = dataset.Id,
                Name = dataset.Name,
                Description = dataset.Description,
                FieldCount = fieldCount,
                RecordCount = recordCount,
               // Validations = validations,
                RecentRecords = recentRecords,
              //  ActivityLog = activityLog
            };
            return overview;
        }
    }

}
