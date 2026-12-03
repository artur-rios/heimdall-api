using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

// Schema tests for WAITING_LIST_ENTRY (§4.13): one entry per address without regard to case (FR-WL-01), and a
// token digest no two entries share, so a mailed token names one entry at most (FR-WL-04, FR-WL-05).
[Collection(nameof(FunctionalCollection))]
public class WaitingListSchemaTests(PostgresFixture db)
{
    private const string UniqueViolation = "23505";

    private static string Address() => $"waiting-{Guid.NewGuid():N}@test.local";

    private static string Digest() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    private async Task<WaitingListEntry> SeedAsync(string email, string? tokenHash = null)
    {
        await using var context = db.CreateContext();
        var now = DateTime.UtcNow;
        var entry = new WaitingListEntry
        {
            Email = email,
            ConfirmationTokenHash = tokenHash ?? Digest(),
            CreatedAt = now,
            LastEmailSentAt = now,
            PrivacyNoticeVersion = "1.0"
        };
        context.WaitingListEntries.Add(entry);
        await context.SaveChangesAsync();
        return entry;
    }

    private static PostgresException Refusal(Exception? failure) =>
        failure as PostgresException ??
        Assert.IsType<PostgresException>(Assert.IsType<DbUpdateException>(failure).InnerException);

    [FunctionalFact]
    public async Task GivenAnEntry_WhenAnotherIsInsertedForTheSameAddressInOtherCase_ThenUniqueViolation()
    {
        // Given
        var email = Address();
        await SeedAsync(email);

        // When
        var failure = await Record.ExceptionAsync(() => SeedAsync(email.ToUpperInvariant()));

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(UniqueViolation, refusal.SqlState);
        Assert.Equal("ux_waiting_list_entry_email", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenAnEntry_WhenAnotherIsInsertedWithItsTokenHash_ThenUniqueViolation()
    {
        // Given
        var digest = Digest();
        await SeedAsync(Address(), digest);

        // When
        var failure = await Record.ExceptionAsync(() => SeedAsync(Address(), digest));

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(UniqueViolation, refusal.SqlState);
        Assert.Equal("ix_waiting_list_entry_confirmation_token_hash", refusal.ConstraintName);
    }
}
