using System.ComponentModel.DataAnnotations;
using ArturRios.Data.Relational.Core.Entities;

namespace ArturRios.Heimdall.Domain.Entities;

/// <summary>
///     A registered non-human identity representing another system. Belongs to exactly one
///     <see cref="Scope" /> and is owned by exactly one <see cref="Person" /> — an existing,
///     non-logically-deleted <c>ScopeAdmin</c> who owns that scope. A <c>User</c> may never own an
///     application (FR-AP-03).
/// </summary>
public class Application : Entity<long>
{
    /// <summary>
    ///     External identifier, generated on creation and used everywhere the application is
    ///     addressed from outside the database (API paths, response bodies). The internal
    ///     <see cref="Entity{TKey}.Id" /> is never exposed to callers.
    /// </summary>
    public Guid PublicId { get; init; } = Guid.NewGuid();

    /// <summary>Application display name. Required, max 200 characters.</summary>
    [MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Logical deletion flag. Logically deleted applications are excluded from default queries.</summary>
    public bool IsDeleted { get; set; }

    /// <summary>Foreign key to the owning <see cref="Scope" /> (internal Id). Required.</summary>
    public long ScopeId { get; init; }

    /// <summary>Foreign key to the owning <see cref="Person" /> (internal Id). Required.</summary>
    public long OwnerId { get; set; }

    /// <summary>
    ///     Whether the application may send, list and revoke its scope's registration invitations with its own
    ///     token (UC-83, FR-AP-17). Off until an owner of the scope or a System Admin turns it on.
    /// </summary>
    public bool CanSendRegistrationInvitations { get; set; }

    /// <summary>Creation timestamp.</summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>Last update timestamp.</summary>
    public DateTime UpdatedAt { get; set; }

    // Navigation properties

    /// <summary>The scope this application belongs to.</summary>
    public Scope Scope { get; init; } = null!;

    /// <summary>The person that owns this application.</summary>
    public Person Owner { get; set; } = null!;

    /// <summary>The secrets this application can exchange for an application token (UC-53).</summary>
    public ICollection<ApplicationCredential> Credentials { get; init; } = [];
}
