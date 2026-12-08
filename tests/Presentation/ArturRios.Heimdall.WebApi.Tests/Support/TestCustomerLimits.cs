using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Services;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>The real <see cref="CustomerLimits" /> over one context, for tests that build a handler themselves.</summary>
public static class TestCustomerLimits
{
    public static CustomerLimits For(AppDbContext context) => new(
        new EfRepository<CustomerAccount, long>(context),
        new EfRepository<Scope, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<GoogleUser, long>(context),
        TimeProvider.System);
}
