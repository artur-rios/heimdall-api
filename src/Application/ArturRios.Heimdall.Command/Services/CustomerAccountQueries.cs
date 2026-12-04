using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>The questions handlers ask of customer accounts (FR-BI-04).</summary>
public static class CustomerAccountQueries
{
    /// <summary>
    ///     Whether the live person <paramref name="personPublicId" /> holds the account <paramref name="accountId" />
    ///     names; <c>false</c> for an unbilled scope's <c>null</c>.
    /// </summary>
    public static async Task<bool> HoldsAsync(
        this IAsyncReadOnlyRepository<CustomerAccount, long> accounts, long? accountId, Guid personPublicId,
        CancellationToken cancellationToken = default) =>
        accountId is { } id && await accounts.Query().AnyAsync(
            x => x.Id == id && x.Person != null && x.Person.PublicId == personPublicId && !x.Person.IsDeleted,
            cancellationToken);
}
