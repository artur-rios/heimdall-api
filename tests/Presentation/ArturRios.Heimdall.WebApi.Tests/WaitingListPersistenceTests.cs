using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Persistence tests for WaitingList (FR-WL-01, FR-WL-03 to FR-WL-05, NFR-27): an address joins once without regard
// to case, a renewal takes only for an unconfirmed entry mailed an hour ago or more and only once under concurrency,
// a confirmation keeps its first time, and leaving or removing deletes the row.
[Collection(nameof(FunctionalCollection))]
public class WaitingListPersistenceTests(PostgresFixture db)
{
    private static readonly TimeSpan s_hour = TimeSpan.FromHours(1);

    private static string Address() => $"waiting-{Guid.NewGuid():N}@test.local";

    private static string Digest() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    private static WaitingListEntry NewEntry(string email, DateTime mailedAt, DateTime? confirmedAt = null) => new()
    {
        Email = email,
        ConfirmationTokenHash = Digest(),
        CreatedAt = mailedAt,
        LastEmailSentAt = mailedAt,
        ConfirmedAt = confirmedAt,
        PrivacyNoticeVersion = "1.4"
    };

    private async Task<WaitingListEntry> InsertAsync(WaitingListEntry entry)
    {
        await using var context = db.CreateContext();
        context.WaitingListEntries.Add(entry);
        await context.SaveChangesAsync();
        return entry;
    }

    private async Task<WaitingListEntry?> StoredAsync(Guid publicId)
    {
        await using var context = db.CreateContext();
        return await context.WaitingListEntries.AsNoTracking().SingleOrDefaultAsync(x => x.PublicId == publicId);
    }

    private async Task<T> WithListAsync<T>(Func<WaitingList, Task<T>> act)
    {
        await using var context = db.CreateContext();
        return await act(new WaitingList(context));
    }

    [FunctionalFact]
    public async Task GivenANewAddress_WhenAdded_ThenTrueAndStored()
    {
        // Given
        var entry = NewEntry(Address(), DateTime.UtcNow);

        // When
        var added = await WithListAsync(list => list.TryAddAsync(entry));

        // Then
        Assert.True(added);
        Assert.NotNull(await StoredAsync(entry.PublicId));
    }

    [FunctionalFact]
    public async Task GivenAnEntry_WhenAddedAgainInOtherCase_ThenFalse()
    {
        // Given
        var email = Address();
        await InsertAsync(NewEntry(email, DateTime.UtcNow));
        var again = NewEntry(email.ToUpperInvariant(), DateTime.UtcNow);

        // When
        var added = await WithListAsync(list => list.TryAddAsync(again));

        // Then
        Assert.False(added);
        Assert.Null(await StoredAsync(again.PublicId));
    }

    [FunctionalFact]
    public async Task GivenAnUnconfirmedEntryMailedTwoHoursAgo_WhenRenewed_ThenTrueAndTheHashChanges()
    {
        // Given
        var now = DateTime.UtcNow;
        var entry = await InsertAsync(NewEntry(Address(), now.AddHours(-2)));
        var newHash = Digest();

        // When — in another case, as a repeat join may type it
        var renewed = await WithListAsync(list =>
            list.TryRenewUnconfirmedAsync(entry.Email.ToUpperInvariant(), newHash, now, s_hour));

        // Then
        Assert.True(renewed);
        var stored = await StoredAsync(entry.PublicId);
        Assert.Equal(newHash, stored!.ConfirmationTokenHash);
        Assert.Equal(now, stored.LastEmailSentAt, TimeSpan.FromMilliseconds(1));
    }

    [FunctionalFact]
    public async Task GivenAnUnconfirmedEntryMailedTenMinutesAgo_WhenRenewed_ThenFalse()
    {
        // Given
        var now = DateTime.UtcNow;
        var entry = await InsertAsync(NewEntry(Address(), now.AddMinutes(-10)));

        // When
        var renewed = await WithListAsync(list => list.TryRenewUnconfirmedAsync(entry.Email, Digest(), now, s_hour));

        // Then
        Assert.False(renewed);
        Assert.Equal(entry.ConfirmationTokenHash, (await StoredAsync(entry.PublicId))!.ConfirmationTokenHash);
    }

    [FunctionalFact]
    public async Task GivenAConfirmedEntry_WhenRenewed_ThenFalse()
    {
        // Given
        var now = DateTime.UtcNow;
        var entry = await InsertAsync(NewEntry(Address(), now.AddHours(-2), confirmedAt: now.AddHours(-1)));

        // When
        var renewed = await WithListAsync(list => list.TryRenewUnconfirmedAsync(entry.Email, Digest(), now, s_hour));

        // Then
        Assert.False(renewed);
    }

    [FunctionalFact]
    public async Task GivenTwoConcurrentRenewals_WhenRun_ThenExactlyOneIsTrue()
    {
        // Given
        var now = DateTime.UtcNow;
        var entry = await InsertAsync(NewEntry(Address(), now.AddHours(-2)));

        // When — each in its own context, so each is its own statement against the row
        var results = await Task.WhenAll(
            WithListAsync(list => list.TryRenewUnconfirmedAsync(entry.Email, Digest(), now, s_hour)),
            WithListAsync(list => list.TryRenewUnconfirmedAsync(entry.Email, Digest(), now, s_hour)));

        // Then
        Assert.Single(results, renewed => renewed);
    }

    [FunctionalFact]
    public async Task GivenAToken_WhenConfirmedTwice_ThenTheFirstConfirmedAtIsKept()
    {
        // Given
        var entry = await InsertAsync(NewEntry(Address(), DateTime.UtcNow.AddMinutes(-5)));
        var first = DateTime.UtcNow;

        // When
        var once = await WithListAsync(list => list.ConfirmAsync(entry.ConfirmationTokenHash, first));
        var twice = await WithListAsync(list => list.ConfirmAsync(entry.ConfirmationTokenHash, first.AddMinutes(3)));

        // Then
        Assert.NotNull(once);
        Assert.NotNull(twice);
        Assert.Equal(first, (await StoredAsync(entry.PublicId))!.ConfirmedAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [FunctionalFact]
    public async Task GivenAnUnknownToken_WhenConfirmed_ThenNull()
    {
        // When
        var confirmed = await WithListAsync(list => list.ConfirmAsync(Digest(), DateTime.UtcNow));

        // Then
        Assert.Null(confirmed);
    }

    [FunctionalFact]
    public async Task GivenAnEntry_WhenDeletedByToken_ThenTrueAndGoneAndASecondTimeFalse()
    {
        // Given
        var entry = await InsertAsync(NewEntry(Address(), DateTime.UtcNow));

        // When
        var first = await WithListAsync(list => list.DeleteByTokenAsync(entry.ConfirmationTokenHash));
        var second = await WithListAsync(list => list.DeleteByTokenAsync(entry.ConfirmationTokenHash));

        // Then
        Assert.True(first);
        Assert.False(second);
        Assert.Null(await StoredAsync(entry.PublicId));
    }

    [FunctionalFact]
    public async Task GivenAnEntry_WhenDeletedById_ThenTrueAndGoneAndASecondTimeFalse()
    {
        // Given
        var entry = await InsertAsync(NewEntry(Address(), DateTime.UtcNow));

        // When
        var first = await WithListAsync(list => list.DeleteAsync(entry.PublicId));
        var second = await WithListAsync(list => list.DeleteAsync(entry.PublicId));

        // Then
        Assert.True(first);
        Assert.False(second);
        Assert.Null(await StoredAsync(entry.PublicId));
    }
}
