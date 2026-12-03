using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Domain.Entities;

/// <summary>
///     Heimdall's own settings: a single row, <see cref="SingletonId" />, which a check constraint keeps the
///     only one. Reached by its path alone, so it carries no <c>PublicId</c> (§4.0).
/// </summary>
public class SystemSettings : Entity<long>
{
    /// <summary>The one row's <see cref="Entity{TKey}.Id" />.</summary>
    public const long SingletonId = 1;

    /// <summary>
    ///     Heimdall's registration mode (FR-RI-06, UC-63): <see cref="RegistrationModes.Closed" /> or
    ///     <see cref="RegistrationModes.InviteOnly" /> only, held by a check constraint. The migration that
    ///     creates the row sets <see cref="RegistrationModes.InviteOnly" />.
    /// </summary>
    public RegistrationModes RegistrationMode { get; set; }

    /// <summary>When the mode was last set.</summary>
    public DateTime UpdatedAt { get; set; }
}
