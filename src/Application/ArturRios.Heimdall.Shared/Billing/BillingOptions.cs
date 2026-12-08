using System.Globalization;

namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>
///     The provider-neutral billing settings: which payment provider is on, if any, and how long a payment may be
///     overdue before the account is acted on.
/// </summary>
public sealed class BillingOptions
{
    public const string ProviderVariable = "HEIMDALL_BILLING_PROVIDER";
    public const string GraceDaysVariable = "HEIMDALL_BILLING_GRACE_DAYS";
    public const string DeletionDaysVariable = "HEIMDALL_BILLING_DELETION_DAYS";

    /// <summary>The provider the tests substitute, accepted only in the environments of <see cref="TestEnvironments" />.</summary>
    public const string FakeProvider = "fake";

    /// <summary>Days a suspended account waits for payment before its scopes are deleted, by default.</summary>
    public const int DefaultDeletionDays = 90;

    private const int DefaultGraceDays = 14;
    private const int MaxDeletionDays = 365;

    private static readonly string[] s_testEnvironments = ["local", "Testing"];

    /// <summary>The environments where <c>fake</c> is accepted.</summary>
    public static IReadOnlyList<string> TestEnvironments => s_testEnvironments;

    /// <summary>The chosen provider, or null when billing is off.</summary>
    public string? Provider { get; init; }

    /// <summary>Whether billing is on.</summary>
    public bool Enabled => Provider is not null;

    /// <summary>
    ///     The name of the configured <paramref name="provider" />, the one billing ids are held against, or <c>null</c>
    ///     when billing is off.
    /// </summary>
    public string? ConfiguredProviderName(IBillingProvider provider) => Enabled ? provider.Name : null;

    /// <summary>How long a payment may be overdue before the account is acted on.</summary>
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromDays(DefaultGraceDays);

    /// <summary>How long an account stays suspended before the scopes it pays for are deleted.</summary>
    public TimeSpan DeletionPeriod { get; init; } = TimeSpan.FromDays(DefaultDeletionDays);

    /// <summary>
    ///     The text of <see cref="DeletionDaysVariable" /> when it was unusable and <see cref="DeletionPeriod" /> fell
    ///     back to its default; <c>null</c> otherwise. The host logs it as a warning.
    /// </summary>
    public string? RejectedDeletionDays { get; init; }

    /// <summary>
    ///     Reads the settings. Throws, naming the variable, for a provider that is not one of
    ///     <paramref name="knownProviders" /> (the host passes the providers it has a project for; this project
    ///     names none) or <c>fake</c> outside the tests, and for grace days that are not a whole number above zero. Deletion
    ///     days that are not a whole number from 1 to 365 fall back to 90 and are left in
    ///     <see cref="RejectedDeletionDays" />.
    /// </summary>
    public static BillingOptions From(
        Func<string, string?> read, string environmentName, IReadOnlyCollection<string>? knownProviders = null)
    {
        var provider = read(ProviderVariable)?.Trim();

        if (string.IsNullOrEmpty(provider))
        {
            provider = null;
        }
        else if (provider == FakeProvider)
        {
            if (!s_testEnvironments.Contains(environmentName, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"{ProviderVariable}={FakeProvider} is accepted only in the {string.Join(" and ", s_testEnvironments)} environments.");
            }
        }
        else if (knownProviders is null || !knownProviders.Contains(provider))
        {
            throw new InvalidOperationException(
                $"{ProviderVariable} must be empty (billing off) or one of: {string.Join(", ", knownProviders ?? [])}.");
        }

        var graceDays = DefaultGraceDays;
        var text = read(GraceDaysVariable)?.Trim();

        if (!string.IsNullOrEmpty(text)
            && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out graceDays) || graceDays < 1))
        {
            throw new InvalidOperationException($"{GraceDaysVariable} must be a whole number of days above zero.");
        }

        var deletionDays = DefaultDeletionDays;
        string? rejectedDeletionDays = null;
        var deletionText = read(DeletionDaysVariable)?.Trim();

        if (!string.IsNullOrEmpty(deletionText)
            && (!int.TryParse(deletionText, NumberStyles.None, CultureInfo.InvariantCulture, out deletionDays)
                || deletionDays is < 1 or > MaxDeletionDays))
        {
            deletionDays = DefaultDeletionDays;
            rejectedDeletionDays = deletionText;
        }

        return new BillingOptions
        {
            Provider = provider,
            GracePeriod = TimeSpan.FromDays(graceDays),
            DeletionPeriod = TimeSpan.FromDays(deletionDays),
            RejectedDeletionDays = rejectedDeletionDays
        };
    }
}
