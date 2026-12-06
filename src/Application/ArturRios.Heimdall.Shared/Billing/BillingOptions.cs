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

    /// <summary>The provider the tests substitute, accepted only in the environments of <see cref="TestEnvironments" />.</summary>
    public const string FakeProvider = "fake";

    private const int DefaultGraceDays = 14;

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

    /// <summary>
    ///     Reads the settings. Throws, naming the variable, for a provider that is not one of
    ///     <paramref name="knownProviders" /> (the host passes the providers it has a project for; this project
    ///     names none) or <c>fake</c> outside the tests, and for grace days that are not a whole number above zero.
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

        return new BillingOptions { Provider = provider, GracePeriod = TimeSpan.FromDays(graceDays) };
    }
}
