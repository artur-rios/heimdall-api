using ArturRios.Heimdall.Domain.Persistence;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>
///     <see cref="IInvariantLocks" /> for handler tests over the fake repositories: it locks nothing, since a
///     handler test runs one request at a time, but it records what a handler asked to lock, so a test can show
///     the right scopes are locked. The functional tests prove the locks themselves against PostgreSQL.
/// </summary>
public sealed class InMemoryInvariantLocks : IInvariantLocks
{
    /// <summary>Shared by tests that do not look at what was locked; its record means nothing.</summary>
    public static readonly InMemoryInvariantLocks Instance = new();

    private readonly List<long> _accountLocks = [];
    private readonly List<IReadOnlyCollection<long>> _scopeLocks = [];

    /// <summary>
    ///     Runs as the locks are taken: what another request committed while this one waited for them, such
    ///     as a promotion or a scope's deletion, so a test can show the handler decides on the state under the lock.
    /// </summary>
    public Func<Task>? OnLock { get; init; }

    /// <summary>
    ///     Runs as a customer account's row is locked: what another request committed while this one waited for the
    ///     lock, such as the provider's webhook or the billing pass, so a test can show the handler decides on the
    ///     state under the lock.
    /// </summary>
    public Func<Task>? OnAccountLock { get; init; }

    /// <summary>The customer account ids of each <see cref="LockCustomerAccountAsync" /> call, in order.</summary>
    public IReadOnlyList<long> AccountLocks
    {
        get
        {
            lock (_accountLocks)
            {
                return [.. _accountLocks];
            }
        }
    }

    /// <summary>How many <see cref="LockAsync" /> calls also locked the System Admin set.</summary>
    public int SystemAdminLocks { get; private set; }

    /// <summary>The scope ids of each <see cref="LockAsync" /> call, in order.</summary>
    public IReadOnlyList<IReadOnlyCollection<long>> ScopeLocks
    {
        get
        {
            lock (_scopeLocks)
            {
                return [.. _scopeLocks];
            }
        }
    }

    public async Task LockAsync(IReadOnlyCollection<long> scopeIds, bool systemAdmins = false)
    {
        lock (_scopeLocks)
        {
            _scopeLocks.Add([.. scopeIds]);

            if (systemAdmins)
            {
                SystemAdminLocks++;
            }
        }

        if (OnLock is not null)
        {
            await OnLock();
        }
    }

    public bool HoldsScopeLock(long scopeId) => ScopeLocks.Any(locked => locked.Contains(scopeId));

    public bool HoldsCustomerAccountLock(long customerAccountId) => AccountLocks.Contains(customerAccountId);

    public bool TookScopeLocks => ScopeLocks.Count > 0;

    public bool TookCustomerAccountLocks { get; private set; }

    public async Task LockCustomerAccountsAsync(IReadOnlyCollection<long> customerAccountIds)
    {
        TookCustomerAccountLocks = true;

        foreach (var customerAccountId in customerAccountIds.Distinct().Order())
        {
            await LockCustomerAccountAsync(customerAccountId);
        }
    }

    public async Task LockCustomerAccountAsync(long customerAccountId)
    {
        lock (_accountLocks)
        {
            _accountLocks.Add(customerAccountId);
        }

        if (OnAccountLock is not null)
        {
            await OnAccountLock();
        }
    }
}
