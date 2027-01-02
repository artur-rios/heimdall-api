using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.Data.Tests.Persistence;

// The lock of a person's verification links (#428) is a transaction-scoped advisory lock: taken outside a
// transaction it would end with its own statement, and the two replacements it keeps apart would run side by side
// again. AtomicWrites refuses before it sends anything, as InvariantLocks does (InvariantLocksTests): the context
// below points at a port nothing listens on, and no connection is ever opened. LockOrderTests shows the lock itself
// against PostgreSQL.
public class VerificationLinksLockTests
{
    private static AppDbContext UnconnectedContext() => new(
        new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x")
            .Options,
        NullLoggerFactory.Instance,
        DbContextDiagnosticsOptions.Disabled);

    [UnitFact]
    public async Task GivenNoTransaction_WhenLockingAPersonsVerificationLinks_ThenItIsRefusedBeforeTheDatabaseIsReached()
    {
        // Given
        await using var context = UnconnectedContext();
        var writes = new AtomicWrites(context);

        // When
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => writes.LockEmailVerificationLinksAsync(1));

        // Then
        Assert.Contains("inside the transaction that replaces them", refusal.Message);
    }
}
