using System.Text.Json;
using Agrovesto.Backend.Core.Models.Common.MandEService;
using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Managers;

/// <summary>
/// Record creation is where user data meets typed columns, required-field validation and
/// formula calculation. These tests encode the contract callers rely on.
/// </summary>
public sealed class MandERecordManagerTests
{
    private static CreateMandERecordDto Record(params (string Key, object? Value)[] values)
        => new()
        {
            Data = values.ToDictionary(pair => pair.Key, pair => pair.Value!)
        };

    private static MandEManagerHarness SeededHarness(params MandEDataFieldDefinition[] fields)
    {
        var harness = new MandEManagerHarness();
        harness.Repository.SeedDataset(MandEManagerHarness.Dataset());
        foreach (var field in fields)
        {
            harness.Repository.SeedField(field);
        }

        return harness;
    }

    [Fact]
    public async Task CreateDataSetRecordAsync_ConvertsTypedValuesAndStoresJson()
    {
        var harness = SeededHarness(
            MandEManagerHarness.Field("price", "number"),
            MandEManagerHarness.Field("label", "text"),
            MandEManagerHarness.Field("active", "boolean"),
            MandEManagerHarness.Field("harvested", "date"));

        var id = await harness.Manager.CreateDataSetRecordAsync(1,
            Record(("price", 1250.75m), ("label", "maize"), ("active", true),
                ("harvested", "2026-03-01")),
            MandEManagerHarness.Query());

        var record = Assert.Single(harness.Repository.Records);
        Assert.Equal(id, record.Id);

        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(record.DataJson)!;
        Assert.Equal(1250.75m, data["price"].GetDecimal());
        Assert.Equal("maize", data["label"].GetString());
        Assert.True(data["active"].GetBoolean());
        Assert.StartsWith("2026-03-01", data["harvested"].GetString());
    }

    [Fact]
    public async Task CreateDataSetRecordAsync_ComputesDerivedFields()
    {
        var harness = SeededHarness(
            MandEManagerHarness.Field("price", "number"),
            MandEManagerHarness.Field("qty", "number"),
            MandEManagerHarness.Field("total", "number", computed: true, formula: "price * qty"));

        await harness.Manager.CreateDataSetRecordAsync(1,
            Record(("price", 100m), ("qty", 3m)),
            MandEManagerHarness.Query());

        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            harness.Repository.Records.Single().DataJson)!;

        Assert.Equal(300m, data["total"].GetDecimal());
    }

    [Fact]
    public async Task CreateDataSetRecordAsync_SupportsChainedComputedFields()
    {
        var harness = SeededHarness(
            MandEManagerHarness.Field("price", "number"),
            MandEManagerHarness.Field("qty", "number"),
            MandEManagerHarness.Field("subtotal", "number", computed: true, formula: "price * qty"),
            MandEManagerHarness.Field("total", "number", computed: true, formula: "subtotal + 50"));

        await harness.Manager.CreateDataSetRecordAsync(1,
            Record(("price", 10m), ("qty", 2m)),
            MandEManagerHarness.Query());

        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            harness.Repository.Records.Single().DataJson)!;

        Assert.Equal(20m, data["subtotal"].GetDecimal());
        Assert.Equal(70m, data["total"].GetDecimal());
    }

    [Fact]
    public async Task CreateDataSetRecordAsync_RejectsMissingRequiredFields()
    {
        var harness = SeededHarness(
            MandEManagerHarness.Field("farmer_name", "text", required: true),
            MandEManagerHarness.Field("plot_size", "number", required: true));

        var exception = await Assert.ThrowsAsync<Exception>(() =>
            harness.Manager.CreateDataSetRecordAsync(1,
                Record(("farmer_name", "Ada")),
                MandEManagerHarness.Query()));

        Assert.Contains("plot_size", exception.Message);
        Assert.Empty(harness.Repository.Records);
    }

    [Fact]
    public async Task CreateDataSetRecordAsync_TreatsWhitespaceAsMissing()
    {
        var harness = SeededHarness(MandEManagerHarness.Field("notes", "text", required: true));

        await Assert.ThrowsAsync<Exception>(() =>
            harness.Manager.CreateDataSetRecordAsync(1, Record(("notes", "   ")),
                MandEManagerHarness.Query()));
    }

    [Fact]
    public async Task CreateDataSetRecordAsync_IgnoresUnknownKeys()
    {
        var harness = SeededHarness(MandEManagerHarness.Field("known", "text"));

        await harness.Manager.CreateDataSetRecordAsync(1,
            Record(("known", "value"), ("injected", "should-not-persist")),
            MandEManagerHarness.Query());

        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            harness.Repository.Records.Single().DataJson)!;

        Assert.True(data.ContainsKey("known"));
        Assert.False(data.ContainsKey("injected"));
    }

    [Fact]
    public async Task CreateDataSetRecordAsync_StampsTenantAndAuditFields()
    {
        var harness = SeededHarness();
        harness.Repository.SeedDataset(new MandEDataset
        {
            Id = 9,
            Name = "Org 7 dataset",
            BelongToBusinessCode = "BIZ-001",
            OrganizationCode = "ORG-7",
            MandEOwnerType = MandEOwnerType.Organization
        });

        await harness.Manager.CreateDataSetRecordAsync(9, Record(),
            MandEManagerHarness.Query(organizationCode: "ORG-7"));

        var record = harness.Repository.Records.Single();
        Assert.Equal(9, record.MandEDatasetId);
        Assert.Equal("BIZ-001", record.BelongToBusinessCode);
        Assert.Equal("ORG-7", record.OrganizationCode);
        Assert.Equal("user-42", record.CreatedByUserId);
        Assert.True(record.CreatedOn > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task CreateDataSetRecordAsync_ThrowsWhenBusinessIsUnknown()
    {
        var harness = new MandEManagerHarness(businessExists: false);
        harness.Repository.SeedDataset(MandEManagerHarness.Dataset());

        var exception = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            harness.Manager.CreateDataSetRecordAsync(1, Record(), MandEManagerHarness.Query()));

        Assert.Contains("business is unavailable", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UpdateDataSetRecordAsync_MergesOnlySuppliedFields()
    {
        var harness = new MandEManagerHarness();
        harness.Repository.SeedDataset(MandEManagerHarness.Dataset());
        var record = new MandERecord
        {
            Id = 5,
            MandEDatasetId = 1,
            BelongToBusinessCode = "BIZ-001",
            DataJson = """{"price":100,"qty":2,"notes":"keep me"}"""
        };
        harness.Repository.SeedRecord(record);
        harness.Repository.SeedField(MandEManagerHarness.Field("price", "number", datasetId: 1));
        harness.Repository.SeedField(MandEManagerHarness.Field("qty", "number", datasetId: 1));
        harness.Repository.SeedField(MandEManagerHarness.Field("notes", "text", datasetId: 1));

        await harness.Manager.UpdateDataSetRecordAsync(5,
            new UpdateMandERecordDto { Data = new Dictionary<string, object> { ["price"] = 250m } },
            MandEManagerHarness.Query());

        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(record.DataJson)!;
        Assert.Equal(250m, data["price"].GetDecimal());
        Assert.Equal(2m, data["qty"].GetDecimal());
        Assert.Equal("keep me", data["notes"].GetString());
        Assert.Equal("user-42", record.UpdatedByUserId);
    }

    [Fact]
    public async Task UpdateDataSetRecordAsync_RecomputesDerivedFieldsFromExistingData()
    {
        var harness = new MandEManagerHarness();
        harness.Repository.SeedDataset(MandEManagerHarness.Dataset());
        var record = new MandERecord
        {
            Id = 6,
            MandEDatasetId = 1,
            BelongToBusinessCode = "BIZ-001",
            DataJson = """{"price":100,"qty":2,"total":200}"""
        };
        harness.Repository.SeedRecord(record);
        harness.Repository.SeedField(MandEManagerHarness.Field("price", "number", datasetId: 1));
        harness.Repository.SeedField(MandEManagerHarness.Field("qty", "number", datasetId: 1));
        harness.Repository.SeedField(MandEManagerHarness.Field("total", "number", computed: true,
            formula: "price * qty", datasetId: 1));

        await harness.Manager.UpdateDataSetRecordAsync(6,
            new UpdateMandERecordDto { Data = new Dictionary<string, object> { ["qty"] = 5m } },
            MandEManagerHarness.Query());

        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(record.DataJson)!;
        Assert.Equal(500m, data["total"].GetDecimal());
    }

    [Fact]
    public async Task UpdateDataSetRecordAsync_RejectsRecordsFromAnotherBusiness()
    {
        var harness = new MandEManagerHarness();
        harness.Repository.SeedDataset(MandEManagerHarness.Dataset());
        harness.Repository.SeedRecord(new MandERecord
        {
            Id = 7,
            MandEDatasetId = 1,
            BelongToBusinessCode = "OTHER-BIZ",
            DataJson = "{}"
        });

        await Assert.ThrowsAsync<Exception>(() => harness.Manager.UpdateDataSetRecordAsync(7,
            new UpdateMandERecordDto { Data = new Dictionary<string, object>() },
            MandEManagerHarness.Query(businessCode: "BIZ-001")));
    }

    [Fact]
    public async Task GetDataSetRecordsAsync_ToleratesEmptyJson()
    {
        var harness = new MandEManagerHarness();
        harness.Repository.SeedDataset(MandEManagerHarness.Dataset());
        harness.Repository.SeedRecord(new MandERecord
        {
            Id = 1, MandEDatasetId = 1, BelongToBusinessCode = "BIZ-001", DataJson = ""
        });
        harness.Repository.SeedRecord(new MandERecord
        {
            Id = 2, MandEDatasetId = 1, BelongToBusinessCode = "BIZ-001", DataJson = "null"
        });

        var records = (await harness.Manager.GetDataSetRecordsAsync(1, MandEManagerHarness.Query()))
            .ToList();

        Assert.Equal(2, records.Count);
        Assert.All(records, record => Assert.Empty(record.Data));
    }
}
