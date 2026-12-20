using Agrovesto.Backend.Infrastructure.Entities.Businesses;
using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;
using Microsoft.EntityFrameworkCore;

namespace Agrovesto.Backend.Infrastructure.DB;

/// <summary>
/// Persistence boundary for the Moneval-owned data store. Shared identity, tenant,
/// business and farmer records remain in <see cref="DataContext"/>; M&amp;E records and
/// this service's transactional outbox live in the dedicated Moneval database.
/// </summary>
public sealed class MonevalDataContext(DbContextOptions<MonevalDataContext> options)
    : DbContext(options)
{
    private const string MonitoringEvaluationSchema = "monitoring_evaluation";

    public DbSet<MandEActivityType> MandEActivityTypes => Set<MandEActivityType>();
    public DbSet<MandESubActivity> MandESubActivities => Set<MandESubActivity>();
    public DbSet<MandEFieldDefinition> MandEFieldDefinitions => Set<MandEFieldDefinition>();
    public DbSet<MandEFarmActivity> MandEFarmActivities => Set<MandEFarmActivity>();
    public DbSet<MandEDataset> MandEDatasets => Set<MandEDataset>();
    public DbSet<MandEDataFieldDefinition> MandEDataFieldDefinitions => Set<MandEDataFieldDefinition>();
    public DbSet<MandERecord> MandERecords => Set<MandERecord>();
    public DbSet<MandEChartDefinition> MandEChartDefinitions => Set<MandEChartDefinition>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<MandEActivityType>(entity =>
        {
            entity.ToTable("MandEActivityTypes", MonitoringEvaluationSchema);
            entity.HasKey(x => x.Id);
        });

        modelBuilder.Entity<MandESubActivity>(entity =>
        {
            entity.ToTable("MandESubActivities", MonitoringEvaluationSchema);
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.MandEActivityTypeId, x.Name }).IsUnique();
        });

        modelBuilder.Entity<MandEFieldDefinition>(entity =>
        {
            entity.ToTable("MandEFieldDefinitions", MonitoringEvaluationSchema);
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.MandESubActivityId, x.Key }).IsUnique();
        });

        modelBuilder.Entity<MandEFarmActivity>(entity =>
        {
            entity.ToTable("MandEFarmActivities", MonitoringEvaluationSchema);
            entity.HasKey(x => x.Id);
        });

        modelBuilder.Entity<MandEDataset>(entity =>
        {
            entity.ToTable("MandEDatasets", MonitoringEvaluationSchema);
            entity.HasKey(x => x.Id);
            entity.HasMany(x => x.Fields)
                .WithOne(x => x.MandEDataset)
                .HasForeignKey(x => x.MandEDatasetId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Records)
                .WithOne(x => x.MandEDataset)
                .HasForeignKey(x => x.MandEDatasetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MandEDataFieldDefinition>(entity =>
        {
            entity.ToTable("MandEDataFieldDefinitions", MonitoringEvaluationSchema);
            entity.HasKey(x => x.Id);
        });

        modelBuilder.Entity<MandERecord>(entity =>
        {
            entity.ToTable("MandERecords", MonitoringEvaluationSchema);
            entity.HasKey(x => x.Id);
        });

        modelBuilder.Entity<MandEChartDefinition>(entity =>
        {
            entity.ToTable("MandEChartDefinitions", MonitoringEvaluationSchema);
            entity.HasKey(x => x.Id);
            entity.HasOne(x => x.MandEDataset)
                .WithMany()
                .HasForeignKey(x => x.MandEDatasetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("OutboxMessages", "dbo");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Source).HasMaxLength(64);
            entity.HasIndex(x => new { x.Source, x.IsProcessed, x.CreatedOn })
                .HasDatabaseName("IX_OutboxMessages_Source_IsProcessed_CreatedOn");
        });
    }
}
