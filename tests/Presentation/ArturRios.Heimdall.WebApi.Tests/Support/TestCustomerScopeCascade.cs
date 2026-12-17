using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Services;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>The real <see cref="CustomerScopeCascade" /> over one context, for tests that build a handler themselves.</summary>
public static class TestCustomerScopeCascade
{
    /// <param name="context">The context every repository reads and writes.</param>
    /// <param name="locks">The invariant locks; the real ones over <paramref name="context" /> by default.</param>
    /// <param name="billing">The billing configuration; billing off by default.</param>
    /// <param name="provider">The payment provider; none by default.</param>
    public static CustomerScopeCascade For(
        AppDbContext context, IInvariantLocks? locks = null, BillingOptions? billing = null,
        IBillingProvider? provider = null) => new(
        new DeletionImpactReader(new EfRepository<Scope, long>(context), new EfRepository<Person, long>(context),
            billing ?? new BillingOptions(), provider ?? new NullBillingProvider()),
        new EfRepository<Scope, long>(context),
        new EfRepository<Scope, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<GoogleUser, long>(context),
        new EfRepository<Application, long>(context),
        new EfRepository<CustomerAccount, long>(context),
        new EfRepository<CustomerAccount, long>(context),
        new AtomicWrites(context),
        new ScopeCascades(context),
        new ErasedSubjects(context),
        locks ?? new InvariantLocks(context));
}
