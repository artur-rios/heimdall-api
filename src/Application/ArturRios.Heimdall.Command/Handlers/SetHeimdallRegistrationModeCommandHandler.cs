using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="SetHeimdallRegistrationModeCommand" /> (UC-63, FR-RI-06): validates the mode —
///     stated (AF-63a), and <c>Closed</c> or <c>InviteOnly</c> (AF-63b) — then writes it to the single
///     <see cref="SystemSettings" /> row and answers the mode with when it was set. Open Heimdall invitations
///     are left as they are (FR-RI-05). Only a System Admin reaches it: the controller's role requirement
///     answers AF-63c.
/// </summary>
public class SetHeimdallRegistrationModeCommandHandler(
    IValidator<SetHeimdallRegistrationModeCommand> validator,
    IAsyncReadOnlyRepository<SystemSettings, long> settingsReader,
    IAsyncRepository<SystemSettings, long> settingsWriter)
    : ICommandHandlerAsync<SetHeimdallRegistrationModeCommand, SetHeimdallRegistrationModeCommandOutput>
{
    public async Task<DataOutput<SetHeimdallRegistrationModeCommandOutput?>> HandleAsync(
        SetHeimdallRegistrationModeCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<SetHeimdallRegistrationModeCommandOutput?>.New;

        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // The migration that creates the table writes the row, and a check constraint keeps it the only one,
        // so its absence is a damaged installation rather than a request to answer.
        var settings = await settingsReader.Query()
                           .FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, cancellationToken)
                       ?? throw new InvalidOperationException("The system settings row is missing.");

        settings.RegistrationMode = command.Mode!.Value;
        settings.UpdatedAt = DateTime.UtcNow;

        var update = await settingsWriter.UpdateAsync(settings, cancellationToken);

        if (!update.Success)
        {
            return output.WithErrors(update.Errors);
        }

        return output
            .WithData(new SetHeimdallRegistrationModeCommandOutput
            {
                Mode = settings.RegistrationMode,
                UpdatedAt = settings.UpdatedAt
            })
            .WithMessage(RegistrationInvitationMessages.HeimdallRegistrationModeUpdated);
    }
}
