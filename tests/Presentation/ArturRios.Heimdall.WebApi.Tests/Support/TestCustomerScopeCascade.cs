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
    public static CustomerScopeCascade For(AppDbContext context, IInvariantLocks? locks = null) => new(
        new DeletionImpactReader(new EfRepository<Scope, long>(context), new EfRepository<Person, long>(context),
            new EfRepository<CustomerAccount, long>(context), new BillingOptions(), new NullBillingProvider()),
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
