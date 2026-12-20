using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.Infrastructure.Entities.Businesses;
using Agrovesto.Backend.Infrastructure.Entities.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Persistence;

/// <summary>
/// Maps only the shared tables Moneval depends on to the legacy dbo layout used by the
/// staging Nomaos database. The full shared DataContext model has already moved these
/// entities to the onboarding schema in newer databases; this compatibility context lets
/// Moneval use the verified legacy Nomaos database without applying that broad migration.
/// </summary>
public sealed class MonevalSharedDataContext : DataContext
{
    public MonevalSharedDataContext(DbContextOptions<MonevalSharedDataContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // ASP.NET Identity and JWT revocation.
        modelBuilder.Entity<User>().ToTable("AspNetUsers", "dbo");
        modelBuilder.Entity<Role>().ToTable("AspNetRoles", "dbo");
        modelBuilder.Entity<IdentityRoleClaim<string>>().ToTable("AspNetRoleClaims", "dbo");
        modelBuilder.Entity<IdentityUserClaim<string>>().ToTable("AspNetUserClaims", "dbo");
        modelBuilder.Entity<IdentityUserLogin<string>>().ToTable("AspNetUserLogins", "dbo");
        modelBuilder.Entity<IdentityUserRole<string>>().ToTable("AspNetUserRoles", "dbo");
        modelBuilder.Entity<IdentityUserToken<string>>().ToTable("AspNetUserTokens", "dbo");
        modelBuilder.Entity<RevokedToken>().ToTable("RevokedTokens", "dbo");

        // Business and organization authorization.
        modelBuilder.Entity<UserBusiness>().ToTable("UserBusinesses", "dbo");
        modelBuilder.Entity<Organization>().ToTable("Organizations", "dbo");
        modelBuilder.Entity<OrganizationBusiness>().ToTable("OrganizationBusinesses", "dbo");
        modelBuilder.Entity<UserOrganization>().ToTable("UserOrganizations", "dbo");

        // Farmer lookup used when Moneval records an activity entry.
        modelBuilder.Entity<Farmer>().ToTable("Farmers", "dbo");
        modelBuilder.Entity<FarmerOrganization>().ToTable("FarmerOrganizations", "dbo");
        modelBuilder.Entity<FarmerCooperative>().ToTable("FarmerCooperatives", "dbo");
        modelBuilder.Entity<FarmerImages>().ToTable("FarmerImages", "dbo");
        modelBuilder.Entity<MemberShip>().ToTable("MemberShips", "dbo");
    }
}
