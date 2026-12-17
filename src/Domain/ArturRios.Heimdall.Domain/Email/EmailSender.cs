namespace ArturRios.Heimdall.Domain.Email;

/// <summary>
///     Who an email goes out from (FR-SR-16): an address and a display name, each optional. A missing address means
///     Heimdall's own; a missing name, the one Hermes has configured with the address.
/// </summary>
public sealed record EmailSender(string? Address, string? Name);
