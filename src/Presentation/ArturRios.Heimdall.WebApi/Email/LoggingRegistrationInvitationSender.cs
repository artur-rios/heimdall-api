using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Registration;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Fallback <see cref="IRegistrationInvitationSender" /> for environments where Hermes is not configured: logs a
///     reference to the recipient and the code instead of delivering a real email, as the other logging senders
///     log their tokens. Registered in place of <see cref="HermesRegistrationInvitationSender" /> only outside
///     Production (<see cref="EmailRegistrationExtensions" />), which is how the functional suite stays off the
///     network. Never the address itself (NFR-22).
/// </summary>
public class LoggingRegistrationInvitationSender(ILogger<LoggingRegistrationInvitationSender> logger)
    : IRegistrationInvitationSender
{
    public Task SendAsync(RegistrationInvitationEmail email)
    {
        logger.LogInformation(
            "Registration invitation code issued for {EmailRef}: {Code} (target: {Target})",
            LogSafeEmail.Reference(email.To), email.Code, email.ScopeId is null ? "Heimdall" : "scope");

        return Task.CompletedTask;
    }
}
