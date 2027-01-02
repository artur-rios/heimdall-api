using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>
///     <see cref="IAtomicWrites" /> over the instances the fake repositories hold — which are the same
///     instances a handler reads — applying each method's condition and write in memory, as the
///     database applies them to the row. What a unit test cannot show is two requests racing; the
///     functional concurrency tests run these writes against PostgreSQL for that.
/// </summary>
public sealed class InMemoryAtomicWrites : IAtomicWrites
{
    public static readonly InMemoryAtomicWrites Instance = new();

    /// <summary>
    ///     Called with the person as <see cref="TrySetPasswordAsync" /> is about to write their new
    ///     password, so a test can see what the row held at that moment.
    /// </summary>
    public Action<Person>? OnPasswordWrite { get; init; }

    /// <summary>
    ///     Called with the person before any conditional write to their row evaluates its condition —
    ///     <see cref="TrySetPasswordAsync" />, <see cref="TryMarkEmailVerifiedAsync" /> and the
    ///     lifecycle writes (#237) and the rename (#205) — so a test can land a change on the row between
    ///     the handler's own checks and the write.
    /// </summary>
    public Action<Person>? BeforeConditionalWrite { get; init; }

    /// <summary>
    ///     Called with the scope before a write to its row evaluates its condition, as
    ///     <see cref="BeforeConditionalWrite" /> is for a person's.
    /// </summary>
    public Action<Scope>? BeforeScopeWrite { get; init; }

    /// <summary>
    ///     Called with the Google User before a write to their row evaluates its condition, as
    ///     <see cref="BeforeConditionalWrite" /> is for a person's.
    /// </summary>
    public Action<GoogleUser>? BeforeGoogleUserWrite { get; init; }

    /// <summary>
    ///     The Google ID token keys recorded as used (FR-GO-21), or <c>null</c> — as on
    ///     <see cref="Instance" />, which every test shares — to accept every use without keeping one,
    ///     so tests that present the same placeholder token do not refuse each other.
    /// </summary>
    public ISet<string>? GoogleIdTokenUses { get; init; }

    /// <summary>
    ///     The persons the test's fake repository holds, for a write whose condition reaches past the
    ///     row it writes: <see cref="TryRemoveScopeOwnerAsync" />'s live co-owner. Required by that
    ///     write and read by no other.
    /// </summary>
    public IQueryable<Person>? Persons { get; init; }

    /// <summary>
    ///     The password reset tokens the test's fake repository holds, for the write that reaches past the
    ///     token it was handed: <see cref="RetireLivePasswordResetTokensAsync" />'s other links of the person.
    ///     Required by that write and read by no other.
    /// </summary>
    public IQueryable<PasswordResetToken>? PasswordResetTokens { get; init; }

    /// <summary>
    ///     Called as <see cref="RetireLivePasswordResetTokensAsync" /> is about to write, so a test can fail the
    ///     retirement of a person's other links.
    /// </summary>
    public Action? OnPasswordResetTokenRetirement { get; init; }

    /// <summary>
    ///     Called with the account before a conditional write to its row evaluates its condition, as
    ///     <see cref="BeforeConditionalWrite" /> is for a person's.
    /// </summary>
    public Action<CustomerAccount>? BeforeAccountWrite { get; init; }

    /// <summary>
    ///     Called with the person's id as <see cref="LockEmailVerificationLinksAsync" /> is asked for, so a test
    ///     can see what the replacement of their links had done by then.
    /// </summary>
    public Action<long>? OnEmailVerificationLinksLock { get; init; }

    /// <summary>How many pending-registration guesses have been charged through this instance.</summary>
    public int PendingGuessCharges { get; private set; }

    public Task<bool> TryChargePendingRegistrationGuessAsync(PendingRegistration pending, int maxGuesses)
    {
        if (pending.FailedAttempts >= maxGuesses)
        {
            return Task.FromResult(false);
        }

        pending.FailedAttempts++;
        PendingGuessCharges++;

        return Task.FromResult(true);
    }

    public Task<bool> TryReserveLoginAttemptAsync(
        Person person, int maxAttempts, DateTime now, DateTime lockedOutUntil)
    {
        var stuck = person.FailedLoginAttempts >= maxAttempts && person.LockedOutUntil is null;

        if (!stuck && (person.FailedLoginAttempts >= maxAttempts || person.LockedOutUntil > now))
        {
            return Task.FromResult(false);
        }

        if (person.FailedLoginAttempts + 1 >= maxAttempts)
        {
            person.LockedOutUntil = lockedOutUntil;
            person.FailedLoginAttempts = 0;
        }
        else
        {
            person.FailedLoginAttempts++;
        }

        return Task.FromResult(true);
    }

    public Task ClearLoginAttemptsAsync(Person person)
    {
        person.FailedLoginAttempts = 0;
        person.LockedOutUntil = null;

        return Task.CompletedTask;
    }

    public Task<bool> TryReserveSecondFactorAttemptAsync(
        Person person, int maxAttempts, DateTime now, IReadOnlyList<DateTime> lockedOutUntil)
    {
        var stuck = person.FailedSecondFactorAttempts >= maxAttempts &&
                    (person.SecondFactorLockedOutUntil is null || person.SecondFactorLockedOutUntil <= now);

        if (!stuck && (person.FailedSecondFactorAttempts >= maxAttempts || person.SecondFactorLockedOutUntil > now))
        {
            return Task.FromResult(false);
        }

        if (person.FailedSecondFactorAttempts + 1 >= maxAttempts)
        {
            person.SecondFactorLockedOutUntil = lockedOutUntil[Math.Min(person.SecondFactorLockouts, lockedOutUntil.Count - 1)];
            person.SecondFactorLockouts++;
            person.FailedSecondFactorAttempts = 0;
        }
        else
        {
            person.FailedSecondFactorAttempts++;
        }

        return Task.FromResult(true);
    }

    public Task ClearSecondFactorAttemptsAsync(Person person)
    {
        person.FailedSecondFactorAttempts = 0;
        person.SecondFactorLockedOutUntil = null;
        person.SecondFactorLockouts = 0;

        return Task.CompletedTask;
    }

    public Task<bool> TryReserveReauthenticationAsync(
        Person person, int maxFailures, DateTime now, DateTime windowStartedBy, DateTime pausedUntil)
    {
        if (person.ReauthenticationPausedUntil > now)
        {
            return Task.FromResult(false);
        }

        var windowOpen = person.ReauthenticationWindowStartedAt > windowStartedBy;
        var failures = windowOpen ? person.FailedReauthenticationAttempts + 1 : 1;

        if (failures >= maxFailures)
        {
            person.ReauthenticationPausedUntil = pausedUntil;
            person.FailedReauthenticationAttempts = 0;
            person.ReauthenticationWindowStartedAt = null;
        }
        else
        {
            person.FailedReauthenticationAttempts = failures;
            person.ReauthenticationWindowStartedAt = windowOpen ? person.ReauthenticationWindowStartedAt : now;
        }

        return Task.FromResult(true);
    }

    public Task ClearReauthenticationAttemptsAsync(Person person)
    {
        person.FailedReauthenticationAttempts = 0;
        person.ReauthenticationWindowStartedAt = null;
        person.ReauthenticationPausedUntil = null;

        return Task.CompletedTask;
    }

    public Task<AccountEmailReservation> TryReserveAccountEmailAsync(
        Person person, int maxPerWindow, DateTime now, DateTime lastSentBefore, DateTime windowEndsAt)
    {
        var windowOpen = person.AccountEmailWindowEndsAt > now;

        if (windowOpen && person.AccountEmailsSent >= maxPerWindow)
        {
            return Task.FromResult(AccountEmailReservation.DailyLimitReached);
        }

        if (person.AccountEmailLastSentAt > lastSentBefore)
        {
            return Task.FromResult(AccountEmailReservation.CoolingDown);
        }

        person.AccountEmailsSent = windowOpen ? person.AccountEmailsSent + 1 : 1;
        person.AccountEmailWindowEndsAt = windowOpen ? person.AccountEmailWindowEndsAt : windowEndsAt;
        person.AccountEmailLastSentAt = now;

        return Task.FromResult(AccountEmailReservation.Reserved);
    }

    public Task<bool> TryReturnAccountEmailAsync(
        Person person, AccountEmailBudgetState reserved, AccountEmailBudgetState replaced)
    {
        if (AccountEmailBudgetState.Of(person) != reserved)
        {
            return Task.FromResult(false);
        }

        person.AccountEmailsSent = replaced.Sent;
        person.AccountEmailWindowEndsAt = replaced.WindowEndsAt;
        person.AccountEmailLastSentAt = replaced.LastSentAt;

        return Task.FromResult(true);
    }

    /// <summary>Nothing: there is no row to lock, and the order of the writes is the functional suite's to show.</summary>
    public Task LockTwoFactorAuthAsync(TwoFactorAuth configuration) => Task.CompletedTask;

    public Task StartChallengeAsync(TwoFactorAuth configuration, Guid challengeId)
    {
        configuration.ChallengeId = challengeId;
        configuration.EmailCodeReissueCount = 0;
        configuration.ChallengeAttempts = 0;

        return Task.CompletedTask;
    }

    public Task<bool> TryChargeChallengeGuessAsync(TwoFactorAuth configuration, Guid challengeId, int maxGuesses)
    {
        if (configuration.ChallengeId != challengeId || configuration.ChallengeAttempts >= maxGuesses)
        {
            return Task.FromResult(false);
        }

        configuration.ChallengeAttempts++;

        return Task.FromResult(true);
    }

    public Task ExpireChallengeIfExhaustedAsync(TwoFactorAuth configuration, Guid challengeId, int maxGuesses)
    {
        if (configuration.ChallengeId == challengeId && configuration.ChallengeAttempts >= maxGuesses)
        {
            configuration.ChallengeId = null;
        }

        return Task.CompletedTask;
    }

    public Task<bool> TryRedeemChallengeAsync(TwoFactorAuth configuration, Guid challengeId)
    {
        if (configuration.ChallengeId != challengeId)
        {
            return Task.FromResult(false);
        }

        configuration.ChallengeId = null;

        return Task.FromResult(true);
    }

    public Task<bool> TryChargeEmailCodeReissueAsync(TwoFactorAuth configuration, Guid challengeId, int maxReissues)
    {
        if (configuration.ChallengeId != challengeId || configuration.EmailCodeReissueCount >= maxReissues)
        {
            return Task.FromResult(false);
        }

        configuration.EmailCodeReissueCount++;

        return Task.FromResult(true);
    }

    public Task<bool> TryAdvanceTotpStepAsync(TwoFactorAuth configuration, long timeStep, DateTime now)
    {
        if (configuration.LastTotpTimeStepUsed >= timeStep)
        {
            return Task.FromResult(false);
        }

        configuration.LastTotpTimeStepUsed = timeStep;
        configuration.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryChargeEmailCodeGuessAsync(TwoFactorEmailCode code, int maxGuesses, DateTime now)
    {
        if (code.Used || code.ExpiresAt <= now || code.FailedAttempts >= maxGuesses)
        {
            return Task.FromResult(false);
        }

        code.FailedAttempts++;

        return Task.FromResult(true);
    }

    public Task RetireEmailCodeIfExhaustedAsync(TwoFactorEmailCode code, int maxGuesses)
    {
        if (code.FailedAttempts >= maxGuesses)
        {
            code.Used = true;
        }

        return Task.CompletedTask;
    }

    public Task<bool> TryConsumeEmailCodeAsync(TwoFactorEmailCode code)
    {
        if (code.Used)
        {
            return Task.FromResult(false);
        }

        code.Used = true;

        return Task.FromResult(true);
    }

    public Task<bool> TryConsumeRecoveryCodeAsync(TwoFactorRecoveryCode code, DateTime usedAt)
    {
        if (code.Used)
        {
            return Task.FromResult(false);
        }

        code.Used = true;
        code.UsedAt = usedAt;

        return Task.FromResult(true);
    }

    public Task<bool> TryConsumePasswordResetTokenAsync(PasswordResetToken token, DateTime now)
    {
        if (token.Used || token.ExpiresAt <= now)
        {
            return Task.FromResult(false);
        }

        token.Used = true;

        return Task.FromResult(true);
    }

    /// <summary>Nothing to lock in memory: the functional tests take the locks against PostgreSQL.</summary>
    public Task LockLivePasswordResetTokensAsync(long personId, DateTime now) => Task.CompletedTask;

    public Task RetireLivePasswordResetTokensAsync(long personId, DateTime now)
    {
        var tokens = PasswordResetTokens ?? throw new InvalidOperationException(
            $"{nameof(RetireLivePasswordResetTokensAsync)} needs {nameof(PasswordResetTokens)} to find the person's other links.");

        OnPasswordResetTokenRetirement?.Invoke();

        foreach (var live in tokens.Where(x => x.PersonId == personId && !x.Used && x.ExpiresAt > now).ToList())
        {
            live.Used = true;
        }

        return Task.CompletedTask;
    }

    public Task<bool> TryConsumeEmailVerificationTokenAsync(EmailVerificationToken token, DateTime now)
    {
        if (token.Used || token.ExpiresAt <= now)
        {
            return Task.FromResult(false);
        }

        token.Used = true;

        return Task.FromResult(true);
    }

    public Task<bool> TrySetPasswordAsync(Person person, byte[] passwordHash, byte[] salt, DateTime now)
    {
        BeforeConditionalWrite?.Invoke(person);

        if (!RedeemableAsRead(person))
        {
            return Task.FromResult(false);
        }

        OnPasswordWrite?.Invoke(person);

        person.PasswordHash = passwordHash;
        person.Salt = salt;
        person.SecurityStamp = Guid.NewGuid();
        person.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryMarkEmailVerifiedAsync(Person person, DateTime now)
    {
        BeforeConditionalWrite?.Invoke(person);

        if (!RedeemableAsRead(person))
        {
            return Task.FromResult(false);
        }

        person.EmailVerified = true;
        person.UpdatedAt = now;

        return Task.FromResult(true);
    }

    /// <summary>Nothing to lock in memory: the functional tests take the lock against PostgreSQL.</summary>
    public Task LockEmailVerificationLinksAsync(long personId)
    {
        OnEmailVerificationLinksLock?.Invoke(personId);

        return Task.CompletedTask;
    }

    /// <summary>
    ///     The state half of the condition. The instance is the row here, so the address it was read
    ///     with is always the one it holds; only the functional suite can change it in between.
    /// </summary>
    private static bool RedeemableAsRead(Person person) =>
        !person.IsDeleted && person.ProcessingRestrictedAt is null && person.AnonymisedAt is null;

    public Task<bool> TryStampCredentialUseAsync(ApplicationCredential credential, DateTime now)
    {
        if (!credential.IsLiveAt(now))
        {
            return Task.FromResult(false);
        }

        credential.LastUsedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryRevokeCredentialAsync(ApplicationCredential credential, DateTime revokedAt)
    {
        if (credential.RevokedAt is not null)
        {
            return Task.FromResult(false);
        }

        credential.RevokedAt = revokedAt;

        return Task.FromResult(true);
    }

    public Task RotateSecurityStampAsync(Person person)
    {
        person.SecurityStamp = Guid.NewGuid();

        return Task.CompletedTask;
    }

    public async Task<AccountChangeOutcome> TryChangeEmailAndRoleAsync(
        Person person, string email, long roleId, DateTime now, Func<Task<bool>> saveAlongside)
    {
        // What the caller read, compared with the row once the hook has had its say.
        var readEmail = person.Email;
        var readRoleId = person.RoleId;

        BeforeConditionalWrite?.Invoke(person);

        if (person.Email != readEmail || person.RoleId != readRoleId ||
            person.IsDeleted || person.AnonymisedAt is not null)
        {
            return AccountChangeOutcome.Stale;
        }

        if (!string.Equals(email, person.Email, StringComparison.Ordinal))
        {
            // A change of case alone names the same mailbox, so the verification stands (#225).
            if (!string.Equals(email.ToLowerInvariant(), person.Email.ToLowerInvariant(), StringComparison.Ordinal))
            {
                person.EmailVerified = false;
            }

            person.Email = email;
        }

        if (roleId != person.RoleId)
        {
            person.RoleId = roleId;
            person.ScopeId = null;
            person.ScopeMembership = null;
        }

        person.UpdatedAt = now;

        return await saveAlongside() ? AccountChangeOutcome.Changed : AccountChangeOutcome.SaveFailed;
    }

    public Task<bool> TryRenameAsync(Person person, string name, DateTime now)
    {
        var readRoleId = person.RoleId;

        BeforeConditionalWrite?.Invoke(person);

        if (person.IsDeleted || person.RoleId != readRoleId)
        {
            return Task.FromResult(false);
        }

        person.Name = name;
        person.UpdatedAt = now;

        return Task.FromResult(true);
    }

    /// <remarks>
    ///     The name's unique index is the database's; here only the deletion condition is applied, so
    ///     <see cref="ScopeUpdateOutcome.NameTaken" /> is never answered.
    /// </remarks>
    public Task<ScopeUpdateOutcome> TryUpdateScopeDetailsAsync(Scope scope, string name, string? description,
        int? defaultLegalBasis, string? privacyNoticeUri, DateTime now)
    {
        BeforeScopeWrite?.Invoke(scope);

        if (scope.IsDeleted)
        {
            return Task.FromResult(ScopeUpdateOutcome.NotFound);
        }

        scope.Name = name;
        scope.Description = description;
        scope.DefaultLegalBasis = defaultLegalBasis;
        scope.PrivacyNoticeUri = privacyNoticeUri;
        scope.UpdatedAt = now;

        return Task.FromResult(ScopeUpdateOutcome.Updated);
    }

    public Task<bool> TrySetApplicationInvitationPermissionAsync(Application application, bool enabled, DateTime now)
    {
        if (application.IsDeleted || application.Scope.IsDeleted)
        {
            return Task.FromResult(false);
        }

        application.CanSendRegistrationInvitations = enabled;
        application.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TrySetGoogleSignInAsync(Scope scope, bool enabled, DateTime now) =>
        SetScopeAsync(scope, now, () => scope.GoogleSignInEnabled = enabled,
            () => !enabled || scope.RegistrationMode != RegistrationModes.Closed);

    // One copy of the account, so nothing can change between the handler's read and this write.
    public Task<bool> TryRecordCheckoutAsync(CustomerAccount account, string provider, string checkoutId, DateTime now)
    {
        account.RecordCheckout(provider, checkoutId, now);
        account.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryForgetCheckoutAsync(CustomerAccount account, string provider, string checkoutId, DateTime now)
    {
        BeforeAccountWrite?.Invoke(account);

        if (account.PendingCheckoutIdAt(provider) != checkoutId || account.BillingSubscriptionIdAt(provider) is not null)
        {
            return Task.FromResult(false);
        }

        account.ForgetCheckout();
        account.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TrySetRegistrationModeAsync(Scope scope, RegistrationModes mode, DateTime now) =>
        SetScopeAsync(scope, now, () => scope.RegistrationMode = mode,
            () => mode != RegistrationModes.Closed || !scope.GoogleSignInEnabled);

    public Task<bool> TrySetEmailLinksAsync(Scope scope, string? emailVerificationUrl, string? passwordResetUrl,
        string? registrationInvitationUrl, bool writeRegistrationInvitationUrl, DateTime now,
        string? senderAddress = null, bool writeSenderAddress = false, string? senderName = null,
        bool writeSenderName = false) =>
        SetScopeAsync(scope, now, () =>
        {
            scope.EmailVerificationUrl = emailVerificationUrl;
            scope.PasswordResetUrl = passwordResetUrl;

            if (writeRegistrationInvitationUrl)
            {
                scope.RegistrationInvitationUrl = registrationInvitationUrl;
            }

            if (writeSenderAddress)
            {
                scope.EmailSenderAddress = senderAddress;
            }

            if (writeSenderName)
            {
                scope.EmailSenderName = senderName;
            }
        });

    /// <summary>
    ///     A scope setting's conditional write: nothing on a deleted scope, nor when
    ///     <paramref name="allowed" /> says the write's own condition does not hold.
    /// </summary>
    private Task<bool> SetScopeAsync(Scope scope, DateTime now, Action set, Func<bool>? allowed = null)
    {
        BeforeScopeWrite?.Invoke(scope);

        if (scope.IsDeleted || allowed?.Invoke() == false)
        {
            return Task.FromResult(false);
        }

        set();
        scope.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryMarkDeletedAsync(GoogleUser googleUser, DeletionKinds kind, DateTime at)
    {
        BeforeGoogleUserWrite?.Invoke(googleUser);

        if (googleUser.IsDeleted)
        {
            return Task.FromResult(false);
        }

        googleUser.IsDeleted = true;
        googleUser.DeletedAt = at;
        googleUser.DeletionKind = (int)kind;
        googleUser.UpdatedAt = at;

        return Task.FromResult(true);
    }

    public Task<bool> TryRestrictProcessingAsync(GoogleUser googleUser, int ground, DateTime at)
    {
        BeforeGoogleUserWrite?.Invoke(googleUser);

        if (googleUser.ProcessingRestrictedAt is not null || googleUser.AnonymisedAt is not null)
        {
            return Task.FromResult(false);
        }

        googleUser.ProcessingRestrictedAt = at;
        googleUser.RestrictionGround = ground;
        googleUser.RestrictionLiftNotifiedAt = null;
        googleUser.UpdatedAt = at;

        return Task.FromResult(true);
    }

    public Task<bool> TryLiftRestrictionAsync(GoogleUser googleUser, DateTime? notifiedAt, DateTime now)
    {
        var readRestrictedAt = googleUser.ProcessingRestrictedAt;

        BeforeGoogleUserWrite?.Invoke(googleUser);

        if (readRestrictedAt is null || googleUser.ProcessingRestrictedAt != readRestrictedAt)
        {
            return Task.FromResult(false);
        }

        googleUser.ProcessingRestrictedAt = null;
        googleUser.RestrictionGround = null;
        googleUser.RestrictionLiftNotifiedAt = notifiedAt;
        googleUser.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryRecordErasureRequestAsync(GoogleUser googleUser, DateTime requestedAt, DateTime dueAt)
    {
        BeforeGoogleUserWrite?.Invoke(googleUser);

        if (googleUser.ErasureRequestedAt is not null || googleUser.IsDeleted || googleUser.AnonymisedAt is not null)
        {
            return Task.FromResult(false);
        }

        googleUser.ErasureRequestedAt = requestedAt;
        googleUser.ErasureDueAt = dueAt;
        googleUser.ProcessingRestrictedAt = null;
        googleUser.RestrictionGround = null;
        googleUser.RestrictionLiftNotifiedAt = null;
        googleUser.IsDeleted = true;
        googleUser.DeletedAt = requestedAt;
        googleUser.DeletionKind = (int)DeletionKinds.SubjectRequested;
        googleUser.UpdatedAt = requestedAt;

        return Task.FromResult(true);
    }

    public Task<bool> TryRefreshEmailVerifiedAsync(GoogleUser googleUser, bool emailVerified, DateTime now)
    {
        BeforeGoogleUserWrite?.Invoke(googleUser);

        if (googleUser.IsDeleted || googleUser.ProcessingRestrictedAt is not null ||
            googleUser.AnonymisedAt is not null)
        {
            return Task.FromResult(false);
        }

        googleUser.EmailVerified = emailVerified;
        googleUser.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryAnonymiseAsync(GoogleUser googleUser, string name, string email, string googleId, DateTime at)
    {
        BeforeGoogleUserWrite?.Invoke(googleUser);

        if (!googleUser.IsDeleted || googleUser.AnonymisedAt is not null ||
            googleUser.ProcessingRestrictedAt is not null)
        {
            return Task.FromResult(false);
        }

        Anonymise(googleUser, name, email, googleId, at);

        return Task.FromResult(true);
    }

    public Task<bool> TryReapplyErasureAsync(
        GoogleUser googleUser, string name, string email, string googleId, DateTime at)
    {
        BeforeGoogleUserWrite?.Invoke(googleUser);

        if (googleUser.AnonymisedAt is not null)
        {
            return Task.FromResult(false);
        }

        googleUser.IsDeleted = true;
        googleUser.DeletedAt ??= at;
        googleUser.DeletionKind = (int)DeletionKinds.SubjectRequested;
        Anonymise(googleUser, name, email, googleId, at);

        return Task.FromResult(true);
    }

    private static void Anonymise(GoogleUser googleUser, string name, string email, string googleId, DateTime at)
    {
        googleUser.Name = name;
        googleUser.Email = email;
        googleUser.GoogleId = googleId;
        googleUser.ProfilePictureUrl = null;
        googleUser.EmailVerified = false;
        googleUser.AnonymisedAt = at;
        googleUser.UpdatedAt = at;
    }

    public Task<bool> TryMoveScopeToAccountAsync(Scope scope, long fromAccountId, long toAccountId, DateTime at)
    {
        BeforeScopeWrite?.Invoke(scope);

        if (scope.IsDeleted || scope.CustomerAccountId != fromAccountId)
        {
            return Task.FromResult(false);
        }

        scope.CustomerAccountId = toAccountId;
        scope.UpdatedAt = at;

        return Task.FromResult(true);
    }

    public Task<bool> TryMarkScopeDeletedAsync(Scope scope, DateTime at)
    {
        BeforeScopeWrite?.Invoke(scope);

        if (scope.IsDeleted)
        {
            return Task.FromResult(false);
        }

        scope.IsDeleted = true;
        scope.UpdatedAt = at;

        return Task.FromResult(true);
    }

    public Task<bool> TryMarkDeletedAsync(Person person, DeletionKinds kind, DateTime at)
    {
        BeforeConditionalWrite?.Invoke(person);

        if (person.IsDeleted)
        {
            return Task.FromResult(false);
        }

        person.IsDeleted = true;
        person.DeletedAt = at;
        person.DeletionKind = (int)kind;
        person.UpdatedAt = at;

        return Task.FromResult(true);
    }

    public Task<bool> TryRecordErasureRequestAsync(
        Person person, DateTime requestedAt, DateTime dueAt, string? blockedReason)
    {
        BeforeConditionalWrite?.Invoke(person);

        if (person.ErasureRequestedAt is not null || person.IsDeleted || person.AnonymisedAt is not null)
        {
            return Task.FromResult(false);
        }

        person.ErasureRequestedAt = requestedAt;
        person.ErasureDueAt = dueAt;
        person.ProcessingRestrictedAt = null;
        person.RestrictionGround = null;
        person.RestrictionLiftNotifiedAt = null;
        person.UpdatedAt = requestedAt;

        if (blockedReason is null)
        {
            person.IsDeleted = true;
            person.DeletedAt = requestedAt;
            person.DeletionKind = (int)DeletionKinds.SubjectRequested;
        }
        else
        {
            person.ErasureBlockedReason = blockedReason;
        }

        return Task.FromResult(true);
    }

    public Task<bool> TrySuspendBlockedErasureAsync(Person person, DateTime now)
    {
        BeforeConditionalWrite?.Invoke(person);

        if (person.IsDeleted || person.ErasureRequestedAt is null || person.ErasureBlockedReason is null ||
            person.ProcessingRestrictedAt is not null)
        {
            return Task.FromResult(false);
        }

        person.IsDeleted = true;
        person.DeletedAt = person.ErasureRequestedAt;
        person.DeletionKind = (int)DeletionKinds.SubjectRequested;
        person.ErasureBlockedReason = null;
        person.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryChangeErasureBlockedReasonAsync(Person person, string blockedReason, DateTime now)
    {
        BeforeConditionalWrite?.Invoke(person);

        if (person.IsDeleted || person.ErasureRequestedAt is null || person.ErasureBlockedReason is null ||
            person.ErasureBlockedReason == blockedReason || person.ProcessingRestrictedAt is not null)
        {
            return Task.FromResult(false);
        }

        person.ErasureBlockedReason = blockedReason;
        person.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryRestrictProcessingAsync(Person person, int ground, DateTime at)
    {
        BeforeConditionalWrite?.Invoke(person);

        if (person.ProcessingRestrictedAt is not null || person.AnonymisedAt is not null)
        {
            return Task.FromResult(false);
        }

        person.ProcessingRestrictedAt = at;
        person.RestrictionGround = ground;
        person.RestrictionLiftNotifiedAt = null;
        person.UpdatedAt = at;

        return Task.FromResult(true);
    }

    public Task<bool> TryLiftRestrictionAsync(Person person, DateTime? notifiedAt, DateTime now)
    {
        var restrictedAt = person.ProcessingRestrictedAt;

        BeforeConditionalWrite?.Invoke(person);

        if (restrictedAt is null || person.ProcessingRestrictedAt != restrictedAt)
        {
            return Task.FromResult(false);
        }

        person.ProcessingRestrictedAt = null;
        person.RestrictionGround = null;
        person.RestrictionLiftNotifiedAt = notifiedAt;
        person.UpdatedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryAnonymiseAsync(Person person, string name, string email, DateTime at)
    {
        BeforeConditionalWrite?.Invoke(person);

        if (!person.IsDeleted || person.AnonymisedAt is not null || person.ProcessingRestrictedAt is not null)
        {
            return Task.FromResult(false);
        }

        Anonymise(person, name, email, at);

        return Task.FromResult(true);
    }

    public Task<bool> TryReapplyErasureAsync(Person person, string name, string email, DateTime at)
    {
        BeforeConditionalWrite?.Invoke(person);

        if (person.AnonymisedAt is not null)
        {
            return Task.FromResult(false);
        }

        person.IsDeleted = true;
        person.DeletedAt ??= at;
        person.DeletionKind = (int)DeletionKinds.SubjectRequested;
        Anonymise(person, name, email, at);

        return Task.FromResult(true);
    }

    /// <summary>The columns both anonymisation writes overwrite, as <c>AtomicWrites</c> sets them.</summary>
    private static void Anonymise(Person person, string name, string email, DateTime at)
    {
        person.Name = name;
        person.Email = email;
        person.PasswordHash = [];
        person.Salt = [];
        person.EmailVerified = false;
        person.FailedLoginAttempts = 0;
        person.LockedOutUntil = null;
        person.FailedSecondFactorAttempts = 0;
        person.SecondFactorLockedOutUntil = null;
        person.SecondFactorLockouts = 0;
        person.FailedReauthenticationAttempts = 0;
        person.ReauthenticationWindowStartedAt = null;
        person.ReauthenticationPausedUntil = null;
        person.AccountEmailsSent = 0;
        person.AccountEmailWindowEndsAt = null;
        person.AccountEmailLastSentAt = null;
        person.ErasureBlockedReason = null;
        person.AnonymisedAt = at;
        person.UpdatedAt = at;
    }

    public Task<bool> TryAddScopeOwnerAsync(Person person, long scopeId)
    {
        BeforeConditionalWrite?.Invoke(person);

        if (person.IsDeleted ||
            person.RoleId is not ((long)Roles.ScopeAdmin or (long)Roles.SystemAdmin) ||
            person.ScopeOwnerships.Any(x => x.ScopeId == scopeId))
        {
            return Task.FromResult(false);
        }

        person.ScopeOwnerships.Add(new ScopeOwner { ScopeId = scopeId, PersonId = person.Id });

        return Task.FromResult(true);
    }

    /// <remarks>
    ///     The co-owner condition is evaluated here, at the write, over <see cref="Persons" />, as the
    ///     statement's <c>EXISTS</c> is: a co-owner deleted since the handler's own check is seen.
    /// </remarks>
    public Task<bool> TryRemoveScopeOwnerAsync(Person person, long scopeId)
    {
        var persons = Persons ?? throw new InvalidOperationException(
            $"{nameof(TryRemoveScopeOwnerAsync)} needs {nameof(Persons)} to find a live co-owner.");

        BeforeConditionalWrite?.Invoke(person);

        var ownership = person.ScopeOwnerships.FirstOrDefault(x => x.ScopeId == scopeId);

        var liveCoOwner = persons.Where(Person.Active).Any(other =>
            other.Id != person.Id && other.ScopeOwnerships.Any(x => x.ScopeId == scopeId));

        return Task.FromResult(ownership is not null && liveCoOwner && person.ScopeOwnerships.Remove(ownership));
    }

    public Task<bool> TryRecordGoogleIdTokenUseAsync(string tokenHash, DateTime expiresAt)
    {
        if (GoogleIdTokenUses is null)
        {
            return Task.FromResult(true);
        }

        lock (GoogleIdTokenUses)
        {
            return Task.FromResult(GoogleIdTokenUses.Add(tokenHash));
        }
    }
}
