using System.Data.Common;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace ArturRios.Heimdall.Data.Tests.Persistence;

/// <summary>
///     A commit that fails for a reason the library calls temporary is thrown as a
///     <see cref="TransientCommitException" />, and any other failure as it is (#413). What is temporary is the
///     library's answer for a save, <see cref="RelationalErrors.Describe" />, asked and never copied: the last
///     test holds the two together over every kind of failure here.
/// </summary>
public class ClassifiedCommitsTests
{
    public static TheoryData<Exception> TemporaryFailures =>
    [
        // The provider's own account: a lost connection, a database restarting or out of resources.
        new DatabaseFault(transient: true),
        // The request PostgreSQL ends to break a deadlock, which the provider reports as transient too.
        new DatabaseFault(transient: true, sqlState: "40P01"),
        new TimeoutException("The database did not answer."),
        // Wrapped, as a provider wraps the socket's failure and EF Core a save's.
        new InvalidOperationException("The commit failed.", new DatabaseFault(transient: true)),
        new DbUpdateException("The save failed.", new TimeoutException("The database did not answer."))
    ];

    public static TheoryData<Exception> OtherFailures =>
    [
        new DatabaseFault(transient: false),
        new InvalidOperationException("Not the database's."),
        new OperationCanceledException("The request was abandoned."),
        // A constraint checked at the commit: a conflict, whatever the provider says of retrying it.
        new DatabaseFault(transient: true, sqlState: "23505"),
        new DatabaseFault(transient: true, sqlState: "23503"),
        new DbUpdateConcurrencyException("The row changed.", new DatabaseFault(transient: true))
    ];

    [UnitTheory]
    [MemberData(nameof(TemporaryFailures))]
    public async Task GivenACommitThatFailsForATemporaryReason_WhenCommitted_ThenItIsThrownAsATransientCommitFailure(
        Exception failure)
    {
        // Given
        var transaction = new FailingTransaction(failure);

        // When
        var thrown = await Assert.ThrowsAsync<TransientCommitException>(() => transaction.CommitClassifiedAsync());

        // Then the failure is kept inside it, and its own text says nothing the provider said
        Assert.Same(failure, thrown.InnerException);
        Assert.DoesNotContain(failure.Message, thrown.Message);
    }

    [UnitTheory]
    [MemberData(nameof(OtherFailures))]
    public async Task GivenACommitThatFailsForAnotherReason_WhenCommitted_ThenTheFailureIsThrownAsItIs(Exception failure)
    {
        // Given
        var transaction = new FailingTransaction(failure);

        // When
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => transaction.CommitClassifiedAsync());

        // Then
        Assert.Same(failure, thrown);
    }

    [UnitFact]
    public async Task GivenACommitThatGoesThrough_WhenCommitted_ThenNothingIsThrownAndTheTokenIsPassedOn()
    {
        // Given
        var transaction = new FailingTransaction(null);
        using var cancellation = new CancellationTokenSource();

        // When
        await transaction.CommitClassifiedAsync(cancellation.Token);

        // Then
        Assert.Equal(cancellation.Token, Assert.Single(transaction.Commits));
    }

    [UnitTheory]
    [MemberData(nameof(TemporaryFailures))]
    [MemberData(nameof(OtherFailures))]
    public async Task GivenAnyFailure_WhenCommitted_ThenItIsTemporaryExactlyWhenTheLibraryCallsItSoForASave(Exception failure)
    {
        // Given what a repository would return for a save that failed this way
        var temporaryForASave = RelationalErrors.Describe(failure) == RelationalErrors.TransientMessage;

        // When
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => new FailingTransaction(failure).CommitClassifiedAsync());

        // Then
        Assert.Equal(temporaryForASave, thrown is TransientCommitException);
    }

    /// <summary>A provider's exception, transient or not, with the SQLSTATE the test gives it.</summary>
    private sealed class DatabaseFault(bool transient, string? sqlState = null)
        : DbException("The database refused the command at db.internal.")
    {
        public override bool IsTransient => transient;

        public override string? SqlState => sqlState;
    }

    /// <summary>A transaction whose commit throws <paramref name="failure" />, or goes through when there is none.</summary>
    private sealed class FailingTransaction(Exception? failure) : IDbContextTransaction
    {
        public List<CancellationToken> Commits { get; } = [];

        public Guid TransactionId { get; } = Guid.NewGuid();

        public Task CommitAsync(CancellationToken cancellationToken = default)
        {
            Commits.Add(cancellationToken);

            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }

        public void Commit() => throw new NotSupportedException();

        public void Rollback() => throw new NotSupportedException();

        public Task RollbackAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
