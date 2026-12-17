using System.Globalization;
using System.Net.Mail;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>
///     Shape validation for <see cref="SetScopeEmailLinksCommand" />: each link, when present, is an
///     absolute http or https URL that fits its column. An absent or blank one is a clear, not an error.
/// </summary>
public class SetScopeEmailLinksCommandValidator : AbstractValidator<SetScopeEmailLinksCommand>
{
    private const int MaxLength = 2048;

    public SetScopeEmailLinksCommandValidator()
    {
        RuleFor(command => command.EmailVerificationUrl)
            .Must(BeUsableLink)
            .WithMessage(ScopeMessages.EmailLinkInvalid);

        RuleFor(command => command.PasswordResetUrl)
            .Must(BeUsableLink)
            .WithMessage(ScopeMessages.EmailLinkInvalid);

        RuleFor(command => command.RegistrationInvitationUrl)
            .Must(BeUsableLink)
            .WithMessage(ScopeMessages.EmailLinkInvalid);

        RuleFor(command => command.SenderAddress)
            .Must(BeOneAddress)
            .WithMessage(ScopeMessages.SenderAddressInvalid);

        RuleFor(command => command.SenderName)
            .Must(BeUsableName)
            .WithMessage(ScopeMessages.SenderNameInvalid);
    }

    // FR-SR-16: a bare address, the whole value, that fits the column. MailAddress alone reads "Name <a@b>" and
    // "a@b, c@d" as one address, so the parsed address must be all there is.
    private static bool BeOneAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return true;
        }

        var trimmed = address.Trim();

        return trimmed.Length <= Scope.EmailSenderAddressMaxLength &&
               MailAddress.TryCreate(trimmed, out var parsed) &&
               string.Equals(parsed.Address, trimmed, StringComparison.Ordinal);
    }

    // FR-SR-16: Hermes' own rule for a sender name, so a name stored here is never one Hermes refuses.
    private static bool BeUsableName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        var trimmed = name.Trim();

        return trimmed.Length <= Scope.EmailSenderNameMaxLength &&
               !trimmed.Any(character => IsInvisible(character) || "\"<>@\\".Contains(character));
    }

    // Hermes' rule (its FR-SN-03): a control character, or one that changes how the name reads without showing — a
    // bidirectional override, a zero-width character, a byte order mark, a line or paragraph separator.
    private static bool IsInvisible(char character) =>
        char.IsControl(character) || char.GetUnicodeCategory(character) is UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    // The scheme is checked, not just absoluteness, for the reason UpdateScopeCommandValidator gives
    // for the privacy notice URI: on Unix, Uri.TryCreate parses "/some/path" as an absolute file://
    // URI, so an absoluteness check alone accepts a local filesystem path as an emailed link.
    private static bool BeUsableLink(string? url) =>
        string.IsNullOrWhiteSpace(url) ||
        (url.Length <= MaxLength
         && Uri.TryCreate(url, UriKind.Absolute, out var parsed)
         && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp));
}
