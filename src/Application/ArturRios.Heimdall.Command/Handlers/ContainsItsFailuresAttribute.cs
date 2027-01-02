namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Marks a command handler that contains its failures: whatever its work throws is caught in the handler
///     and logged there, and the caller is answered as if nothing had been thrown. The two-factor code resend
///     is the one (UC-46, FR-2F-16, #412), whose answer must not say whether a challenge was genuine.
/// </summary>
/// <remarks>
///     <para>
///         <b>Who reads it.</b> The error catalogue the OpenAPI document is built from
///         (<c>scripts/error_responses.py</c>, which reads the source). It lists the <c>503</c> of a saturated
///         password-hash gate, of a deadlock's victim or a failed commit and of any other temporary database
///         failure wherever a handler's code reaches one, since the pipeline's filters answer those when they
///         are thrown. They never see what this handler throws, so for a handler that carries this attribute
///         the catalogue lists none of the three (#423). Nothing reads it at run time.
///     </para>
///     <para>
///         <b>What it promises.</b> Every statement of the handler that reaches the database or derives a
///         password hash runs inside its catch. What runs outside it reaches neither: for the resend, the
///         check of the challenge token, which reads the token and the configured keys alone. The script
///         cannot check that, only that the handler catches at all, so each handler that carries the attribute
///         is listed in <c>OpenApiResponseContractTests</c> with the tests that hold it to the promise through
///         HTTP, with each statement failing and with all of them failing.
///     </para>
///     <para>
///         <b>What it does not cover.</b> An error the handler returns is answered through its action's status
///         map as anywhere else, and stays listed. So do the answers of the pipeline around the handler: the
///         <c>400</c> of a request that cannot be bound, the rate limiter's <c>429</c>, and the <c>500</c> of
///         a failure thrown outside the catch.
///     </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ContainsItsFailuresAttribute : Attribute;
