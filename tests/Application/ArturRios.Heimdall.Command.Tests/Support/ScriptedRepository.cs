using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Output;
using ArturRios.Util.Test.Mock;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>
///     A fake repository whose update a test scripts: it fails, or something happens right after it, such as another
///     request deleting the entity once this one committed. Everything else is the <see cref="AsyncFakeRepository{T,TKey}" />
///     it wraps.
/// </summary>
public sealed class ScriptedRepository<T, TKey>(AsyncFakeRepository<T, TKey> inner) : IAsyncRepository<T, TKey>
    where T : Entity<TKey> where TKey : IEquatable<TKey>
{
    /// <summary>When set, every update fails with this error and changes nothing.</summary>
    public string? UpdateError { get; init; }

    /// <summary>Runs after a successful update.</summary>
    public Func<T, Task>? AfterUpdate { get; init; }

    public IQueryable<T> Query() => inner.Query();

    public Task<DataOutput<IEnumerable<T>>> GetAllAsync(CancellationToken ct = default) => inner.GetAllAsync(ct);

    public Task<DataOutput<T?>> GetByIdAsync(TKey id, CancellationToken ct = default) => inner.GetByIdAsync(id, ct);

    public Task<DataOutput<TKey>> CreateAsync(T entity, CancellationToken ct = default) => inner.CreateAsync(entity, ct);

    public Task<DataOutput<IEnumerable<TKey>>> CreateRangeAsync(IEnumerable<T> entities, CancellationToken ct = default) =>
        inner.CreateRangeAsync(entities, ct);

    public async Task<DataOutput<T>> UpdateAsync(T entity, CancellationToken ct = default)
    {
        if (UpdateError is not null)
        {
            return DataOutput<T>.New.WithError(UpdateError);
        }

        var update = await inner.UpdateAsync(entity, ct);

        if (update.Success && AfterUpdate is not null)
        {
            await AfterUpdate(entity);
        }

        return update;
    }

    public Task<DataOutput<IEnumerable<T>>> UpdateRangeAsync(IEnumerable<T> entities, CancellationToken ct = default) =>
        inner.UpdateRangeAsync(entities, ct);

    public Task<DataOutput<TKey>> DeleteAsync(T entity, CancellationToken ct = default) => inner.DeleteAsync(entity, ct);

    public Task<DataOutput<IEnumerable<TKey>>> DeleteRangeAsync(IEnumerable<TKey> ids, CancellationToken ct = default) =>
        inner.DeleteRangeAsync(ids, ct);
}
