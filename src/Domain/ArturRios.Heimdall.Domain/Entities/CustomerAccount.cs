using System.Linq.Expressions;
using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Domain.Entities;

/// <summary>
///     A paying customer's account (FR-BI-02): one <c>ScopeAdmin</c>, its holder, on a plan that limits the
///     scopes billed to it and the users in them. A holderless account — its holder was deleted while a scope it
///     pays for kept another owner (FR-BI-07) — holds no personal data and is never in force.
/// </summary>
public class CustomerAccount : Entity<long>
{
    public Guid PublicId { get; init; } = Guid.NewGuid();

    /// <summary>The holder (internal Id); <c>null</c> once they are gone.</summary>
    public long? PersonId { get; set; }

    public Person? Person { get; init; }

    public long? PlanId { get; set; }

    public Plan? Plan { get; set; }

    public CustomerAccountStatuses Status { get; set; }

    /// <summary>Whether the plan is a free grant (FR-BI-09).</summary>
    public bool IsComplimentary { get; set; }

    /// <summary>When the free grant ends; <c>null</c> for none.</summary>
    public DateTime? ComplimentaryUntil { get; set; }

    public DateTime CreatedAt { get; init; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>
    ///     Frozen (FR-BI-07): its holder is gone, logically deleted, or suspended for their erasure (a request NFR-12
    ///     blocks suspends nothing). Their deletion left it without a plan, and the scopes it pays for that others
    ///     still own wait for a System Admin to move them (UC-82); a grant would bring it back for a person who is
    ///     gone (AF-80c).
    /// </summary>
    public static Expression<Func<CustomerAccount, bool>> Frozen { get; } = account =>
        account.PersonId == null || account.Person!.IsDeleted ||
        (account.Person.ErasureRequestedAt != null && account.Person.ErasureBlockedReason == null);

    /// <summary>
    ///     In force at <paramref name="now" /> (FR-BI-02): <c>Active</c>, on a plan, with a holder, and not on a free
    ///     grant that has ended.
    /// </summary>
    public bool IsActiveAt(DateTime now) =>
        Status == CustomerAccountStatuses.Active && PlanId is not null && PersonId is not null &&
        (!IsComplimentary || ComplimentaryUntil is null || ComplimentaryUntil > now);

    /// <summary>
    ///     The status shown at <paramref name="now" />: an <c>Active</c> account that is not in force reads as
    ///     <c>NoPlan</c>.
    /// </summary>
    public CustomerAccountStatuses EffectiveStatusAt(DateTime now) =>
        Status == CustomerAccountStatuses.Active && !IsActiveAt(now) ? CustomerAccountStatuses.NoPlan : Status;
}
