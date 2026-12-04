using ArturRios.Heimdall.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Heimdall.Data.EntityMaps;

internal static class PlanDbMap
{
    public static void Configure(this EntityTypeBuilder<Plan> plan)
    {
        plan.ToTable("plan", table =>
        {
            table.HasCheckConstraint("ck_plan_limits_positive", "max_scopes > 0 AND max_users > 0");
        });

        plan.HasKey(x => x.Id);
        plan.Property(x => x.Id).ValueGeneratedNever();

        plan.Property(x => x.Code).IsRequired().HasMaxLength(32);
        plan.HasIndex(x => x.Code).IsUnique();
        plan.Property(x => x.Name).IsRequired().HasMaxLength(64);

        // The three plans of the paid-service design (FR-BI-01); prices and Paddle ids come with billing.
        plan.HasData(
            new Plan { Id = Plan.StarterId, Code = "starter", Name = "Starter", MaxScopes = 1, MaxUsers = 1000, IsPublic = true },
            new Plan { Id = Plan.GrowthId, Code = "growth", Name = "Growth", MaxScopes = 5, MaxUsers = 10000, IsPublic = true },
            new Plan { Id = Plan.ScaleId, Code = "scale", Name = "Scale", MaxScopes = 20, MaxUsers = 50000, IsPublic = true });
    }
}
