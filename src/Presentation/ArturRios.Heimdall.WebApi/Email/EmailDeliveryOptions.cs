namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Settings for outbound transactional email. Two halves: where Hermes is and the key to call it with,
///     which decides between real delivery and the logging senders at start-up, and the front-end
///     links the emails point at.
/// </summary>
/// <remarks>
///     An environment without both Hermes settings degrades to logging instead of failing every send. Heimdall
///     holds no Mailgun credentials: Hermes does.
/// </remarks>
public class EmailDeliveryOptions
{
    private const string VerificationUrlVariable = "HEIMDALL_EMAIL_VERIFICATION_URL";
    private const string PasswordResetUrlVariable = "HEIMDALL_PASSWORD_RESET_URL";
    private const string RegistrationInvitationUrlVariable = "HEIMDALL_REGISTRATION_INVITATION_URL";
    private const string AdminInvitationUrlVariable = "HEIMDALL_ADMIN_INVITATION_URL";
    private const string CustomerInvitationUrlVariable = "HEIMDALL_CUSTOMER_INVITATION_URL";
    private const string WaitingListUrlVariable = "HEIMDALL_WAITING_LIST_URL";

    public const string HermesBaseUrlVariable = "HERMES_BASE_URL";
    public const string HermesApiKeyVariable = "HERMES_API_KEY";

    /// <summary>Base link a verification token is appended to (UC-14).</summary>
    public string VerificationUrl { get; init; } = string.Empty;

    /// <summary>Base link a password reset token is appended to (UC-13).</summary>
    public string PasswordResetUrl { get; init; } = string.Empty;

    /// <summary>
    ///     Base link a scope invitation's code is appended to (FR-RI-14), with the scope's id, when the scope has
    ///     no <c>RegistrationInvitationUrl</c> of its own. Optional: without one the email carries the code alone.
    /// </summary>
    public string RegistrationInvitationUrl { get; init; } = string.Empty;

    /// <summary>
    ///     Base link a System Admin invitation's code is appended to (FR-RI-14). Optional: without one the email
    ///     carries the code alone.
    /// </summary>
    public string AdminInvitationUrl { get; init; } = string.Empty;

    /// <summary>
    ///     Base link a customer invitation's code is appended to (FR-RI-25): heimdall-ui's customer sign-up page.
    ///     Optional: without one the email carries the code alone.
    /// </summary>
    public string CustomerInvitationUrl { get; init; } = string.Empty;

    /// <summary>
    ///     heimdall-ui's waiting-list base (UC-70): the confirmation email links <c>&lt;base&gt;/confirm</c> and
    ///     <c>&lt;base&gt;/leave</c>. Empty closes the waiting list (AF-70f).
    /// </summary>
    public string WaitingListUrl { get; init; } = string.Empty;

    /// <summary>Hermes at its internal alias, e.g. <c>http://hermes-api.production:8080</c>.</summary>
    public string HermesBaseUrl { get; init; } = string.Empty;

    /// <summary>The key Heimdall authenticates to Hermes with.</summary>
    public string HermesApiKey { get; init; } = string.Empty;

    /// <summary>
    ///     Whether Hermes can be called: an absolute http or https address, and a key. False in any environment that
    ///     has not been given them — notably the functional test suite, which must never reach the network. An
    ///     address that is not one would otherwise pass the Production check and fail every send.
    /// </summary>
    public bool HermesConfigured =>
        !string.IsNullOrWhiteSpace(HermesApiKey)
        && Uri.TryCreate(HermesBaseUrl, UriKind.Absolute, out var address)
        && address.Scheme is "http" or "https";

    public static EmailDeliveryOptions FromEnvironment() => From(Environment.GetEnvironmentVariable);

    public static EmailDeliveryOptions From(Func<string, string?> read) => new()
    {
        VerificationUrl = read(VerificationUrlVariable) ?? string.Empty,
        PasswordResetUrl = read(PasswordResetUrlVariable) ?? string.Empty,
        RegistrationInvitationUrl = read(RegistrationInvitationUrlVariable) ?? string.Empty,
        AdminInvitationUrl = read(AdminInvitationUrlVariable) ?? string.Empty,
        CustomerInvitationUrl = read(CustomerInvitationUrlVariable) ?? string.Empty,
        WaitingListUrl = read(WaitingListUrlVariable) ?? string.Empty,
        HermesBaseUrl = read(HermesBaseUrlVariable) ?? string.Empty,
        HermesApiKey = read(HermesApiKeyVariable) ?? string.Empty
    };

    /// <summary>
    ///     Appends a token to a configured base link as a <c>token</c> query parameter, respecting a
    ///     query string the base may already carry. Returns an empty string when no link is
    ///     configured, which is the signal for the senders to write the bare token instead.
    /// </summary>
    public static string BuildLink(string baseUrl, string token) => BuildLink(baseUrl, ("token", token));

    /// <summary>
    ///     Appends <paramref name="parameters" />, in order and escaped, to a configured base link as query
    ///     parameters, respecting a query string the base may already carry. Returns an empty string when no link
    ///     is configured.
    /// </summary>
    public static string BuildLink(string baseUrl, params (string Name, string Value)[] parameters)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return string.Empty;
        }

        var separator = baseUrl.Contains('?') ? "&" : "?";
        var query = string.Join('&', parameters.Select(parameter =>
            $"{Uri.EscapeDataString(parameter.Name)}={Uri.EscapeDataString(parameter.Value)}"));

        return $"{baseUrl}{separator}{query}";
    }
}
