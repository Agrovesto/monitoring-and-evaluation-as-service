using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.Infrastructure.Entities.Businesses;
using Microsoft.EntityFrameworkCore;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Configuration;

public sealed class DecimalPrecisionConfigurationTests
{
    public static TheoryData<Type, string, int, int> ExplicitDecimalProperties => new()
    {
        { typeof(BundleSubscriptionInterest), nameof(BundleSubscriptionInterest.ExpectedEquityPricePerBundle), 18, 2 },
        { typeof(BundleSubscriptionInterest), nameof(BundleSubscriptionInterest.ExpectedTotalEquityPrice), 18, 2 },
        { typeof(BundleSubscriptionInterest), nameof(BundleSubscriptionInterest.TotalEquityPaid), 18, 2 },
        { typeof(BundleSubscriptionInterest), nameof(BundleSubscriptionInterest.EquityPaymentBalanceDeficit), 18, 2 },
        { typeof(BundleSubscriptionInterest), nameof(BundleSubscriptionInterest.EquityPlusCommission), 18, 2 },
        { typeof(BundleSubscriptionInterest), nameof(BundleSubscriptionInterest.CommissionPrice), 18, 2 },
        { typeof(BusinessBillingInvoice), nameof(BusinessBillingInvoice.Amount), 18, 2 },
        { typeof(BusinessPayment), nameof(BusinessPayment.AmountPaid), 18, 2 },
        { typeof(CommitmentPlan), nameof(CommitmentPlan.CommitmentPercentage), 18, 2 },
        { typeof(CommitmentPlan), nameof(CommitmentPlan.CommitmentValue), 18, 2 },
        { typeof(CooperativeCreditScore), nameof(CooperativeCreditScore.Score), 18, 2 },
        { typeof(AdditionalInputPackageCost), nameof(AdditionalInputPackageCost.Amount), 18, 2 },
        { typeof(AdditionalInputPackageCost), nameof(AdditionalInputPackageCost.Quantity), 18, 2 },
        { typeof(Bundle), nameof(Bundle.BundlePrice), 18, 2 },
        { typeof(Bundle), nameof(Bundle.CommissionPrice), 18, 2 },
        { typeof(Bundle), nameof(Bundle.BundleEquityPlusCommission), 18, 2 },
        { typeof(Bundle), nameof(Bundle.BundleEquityPrice), 18, 2 },
        { typeof(DisbursementLineItem), nameof(DisbursementLineItem.DisbursedQuantity), 18, 2 },
        { typeof(DisbursementLineItem), nameof(DisbursementLineItem.PendingQuantity), 18, 2 }
    };

    [Theory]
    [MemberData(nameof(ExplicitDecimalProperties))]
    public void Decimal_properties_retain_explicit_sql_server_precision(
        Type entityClrType,
        string propertyName,
        int expectedPrecision,
        int expectedScale)
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase($"decimal-precision-{Guid.NewGuid():N}")
            .Options;

        using var context = new DataContext(options);

        var entity = context.Model.FindEntityType(entityClrType);
        Assert.NotNull(entity);

        var property = entity!.FindProperty(propertyName);
        Assert.NotNull(property);

        Assert.Equal(expectedPrecision, property!.GetPrecision() ?? -1);
        Assert.Equal(expectedScale, property.GetScale() ?? -1);
    }
}
