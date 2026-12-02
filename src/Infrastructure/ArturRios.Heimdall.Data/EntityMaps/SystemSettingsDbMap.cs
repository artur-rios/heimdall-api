using ArturRios.Heimdall.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Heimdall.Data.EntityMaps;

internal static class SystemSettingsDbMap
{
    public static void Configure(this EntityTypeBuilder<SystemSettings> settings)
    {
        // One row, and Heimdall's mode never an open one (FR-RI-06): an open mode there would let anyone
        // register as a System Admin.
        settings.ToTable("system_settings", table =>
        {
            table.HasCheckConstraint("ck_system_settings_singleton", "id = 1");
            table.HasCheckConstraint("ck_system_settings_registration_mode", "registration_mode IN (0, 2)");
        });

        settings.HasKey(x => x.Id);

        // The key is always SystemSettings.SingletonId, written by the migration that creates the row; it is
        // never generated.
        settings.Property(x => x.Id).ValueGeneratedNever();
        settings.Property(x => x.RegistrationMode).IsRequired();
        settings.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
    }
}
