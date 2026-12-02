using ArturRios.Heimdall.Command.Services;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>Records every invitation email it is asked for, and sends nothing.</summary>
public sealed class RecordingRegistrationInvitationSender : IRegistrationInvitationSender
{
    public List<RegistrationInvitationEmail> Sent { get; } = [];

    public Task SendAsync(RegistrationInvitationEmail email)
    {
        Sent.Add(email);

        return Task.CompletedTask;
    }
}
