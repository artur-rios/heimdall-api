namespace ArturRios.Heimdall.Command.Services;

/// <summary>Whether Hermes could say which senders Heimdall may use (FR-SR-16).</summary>
public enum HermesSendersState
{
    /// <summary>Heimdall sends no email through Hermes here, so any valid address may be stored.</summary>
    NotConfigured,

    /// <summary>Hermes could not be asked, or did not answer: nothing should be stored on a guess.</summary>
    Unavailable,

    /// <summary>Hermes answered with Heimdall's senders.</summary>
    Listed
}

/// <summary>The addresses Hermes lets Heimdall send from, when <see cref="State" /> is <c>Listed</c>.</summary>
public sealed record HermesSenders(HermesSendersState State, IReadOnlyList<string> Addresses);

/// <summary>Asks Hermes which sender addresses Heimdall's client may use (<c>GET /api/senders</c>).</summary>
public interface IHermesSenderList
{
    Task<HermesSenders> ListAsync(CancellationToken cancellationToken);
}
