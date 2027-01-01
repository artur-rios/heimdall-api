using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Persistence;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>
///     <see cref="IPurgeBatches" /> over the fake repositories a handler test reads from: it deletes the ids it
///     is given from the store of their type, except the ones the test said another transaction holds, and
///     records each batch it was offered. It cannot wait, so it proves nothing about locks: the functional tests
///     show against PostgreSQL that a held row is passed by without waiting.
/// </summary>
public sealed class InMemoryPurgeBatches : IPurgeBatches
{
    private readonly HashSet<(Type Type, object Id)> _held = [];
    private readonly Dictionary<Type, object> _stores = [];
    private Exception? _failure;
    private int _succeeding = int.MaxValue;

    /// <summary>The ids of every batch offered, in the order they were.</summary>
    public List<IReadOnlyList<object>> Offered { get; } = [];

    /// <summary>Deletes rows of <typeparamref name="T" /> from this store.</summary>
    public InMemoryPurgeBatches Over<T, TKey>(IAsyncRepository<T, TKey> store)
        where T : Entity<TKey>
        where TKey : IEquatable<TKey>
    {
        _stores[typeof(T)] = store;

        return this;
    }

    /// <summary>Marks rows of <typeparamref name="T" /> as held by another transaction: a batch passes them by.</summary>
    public void Hold<T>(params object[] ids)
    {
        foreach (var id in ids)
        {
            _held.Add((typeof(T), id));
        }
    }

    /// <summary>Lets every held row go.</summary>
    public void LetGo() => _held.Clear();

    /// <summary>Makes every batch after the first <paramref name="succeeding" /> throw, as a lost database does.</summary>
    public void FailAfter(int succeeding, Exception failure)
    {
        _succeeding = succeeding;
        _failure = failure;
    }

    public async Task<int> DeleteUnheldAsync<T, TKey>(IReadOnlyCollection<TKey> ids)
        where T : Entity<TKey>
        where TKey : IEquatable<TKey>
    {
        Offered.Add([.. ids.Select(id => (object)id)]);

        if (_failure is not null && Offered.Count > _succeeding)
        {
            throw _failure;
        }

        var store = (IAsyncRepository<T, TKey>)_stores[typeof(T)];
        var unheld = ids.Where(id => !_held.Contains((typeof(T), id))).ToList();

        return (await store.DeleteRangeAsync(unheld)).Data?.Count() ?? 0;
    }
}
