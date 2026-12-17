using ArturRios.Util.Http;

namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>
///     Maps each <see cref="ScopeMessages" /> value to the HTTP status code that should accompany it,
///     following the UC-01 / UC-02 flows. Passed to the response resolver so it can pick the status
///     code from the output's first message (on success) or first error (on failure).
/// </summary>
public static class ScopeMessageMap
{
    public static readonly IReadOnlyDictionary<string, int> StatusCodes =
        DataAccessMessageMap.CombinedWith(new Dictionary<string, int>
        {
            // UC-01 main flow — scope created.
            [ScopeMessages.ScopeCreatedSuccessfully] = HttpStatusCodes.Created,
            // UC-03 main flow — scope updated.
            [ScopeMessages.ScopeUpdatedSuccessfully] = HttpStatusCodes.Ok,
            // UC-04 main flow (and AF-04b idempotent) — scope deleted.
            [ScopeMessages.ScopeDeletedSuccessfully] = HttpStatusCodes.Ok,
            // UC-05 main flow — scope hard deleted.
            [ScopeMessages.ScopeHardDeletedSuccessfully] = HttpStatusCodes.Ok,
            // UC-02 main flow — scope(s) retrieved.
            [ScopeMessages.ScopeRetrievedSuccessfully] = HttpStatusCodes.Ok,
            [ScopeMessages.ScopesRetrievedSuccessfully] = HttpStatusCodes.Ok,
            // AF-02a — scope not found.
            [ScopeMessages.ScopeNotFound] = HttpStatusCodes.NotFound,
            // AF-02b — caller may not view this scope.
            [ScopeMessages.NotAuthorizedToViewScope] = HttpStatusCodes.Forbidden,
            [ScopeMessages.NotAuthorizedToListScopes] = HttpStatusCodes.Forbidden,
            // AF-01b — invalid input data, or no owner specified.
            [ScopeMessages.NameRequired] = HttpStatusCodes.BadRequest,
            [ScopeMessages.AtLeastOneOwnerRequired] = HttpStatusCodes.BadRequest,
            // AF-01a — scope name already exists.
            [ScopeMessages.NameAlreadyExists] = HttpStatusCodes.Conflict,
            // AF-01d — an owner is not an existing, non-deleted ScopeAdmin.
            [ScopeMessages.OwnerNotValidScopeAdmin] = HttpStatusCodes.BadRequest,
            // UC-24 main flow — Google Sign-In enabled or disabled. AF-24a reuses ScopeNotFound (404).
            [ScopeMessages.GoogleSignInUpdatedSuccessfully] = HttpStatusCodes.Ok,
            // UC-47 toggle main flow — self-registration opened or closed. Shares ScopeNotFound (404),
            // NotScopeOwner and EnabledRequired (400) with UC-24.
            [ScopeMessages.SelfRegistrationUpdatedSuccessfully] = HttpStatusCodes.Ok,
            // UC-62 main flow and AF-62a. AF-62b reuses ScopeNotFound (404) and AF-62c NotScopeOwner (403).
            [ScopeMessages.RegistrationModeUpdatedSuccessfully] = HttpStatusCodes.Ok,
            [ScopeMessages.RegistrationModeRequired] = HttpStatusCodes.BadRequest,
            // AF-62d, and the self-registration toggle's false on the same scope (FR-RI-03).
            [ScopeMessages.CloseRequiresGoogleSignInOff] = HttpStatusCodes.Conflict,
            // UC-24: Google sign-in enabled on a Closed scope (FR-RI-03).
            [ScopeMessages.GoogleSignInRequiresOpenRegistration] = HttpStatusCodes.Conflict,
            // Per-scope email links set. Shares ScopeNotFound (404) and NotScopeOwner (403) with UC-24.
            [ScopeMessages.EmailLinksUpdatedSuccessfully] = HttpStatusCodes.Ok,
            // A scope email link is not an absolute http(s) URL within the column length.
            [ScopeMessages.EmailLinkInvalid] = HttpStatusCodes.BadRequest,
            // FR-SR-16 — the scope's sender is unusable, or not one Hermes lets Heimdall use.
            [ScopeMessages.SenderAddressInvalid] = HttpStatusCodes.BadRequest,
            [ScopeMessages.SenderNameInvalid] = HttpStatusCodes.BadRequest,
            [ScopeMessages.SenderNotListed] = HttpStatusCodes.BadRequest,
            // FR-SR-16 — Hermes could not be asked, so the sender is not stored on a guess.
            [ScopeMessages.EmailServiceUnreachable] = HttpStatusCodes.ServiceUnavailable,
            // AF-24b — actor is not an owner of the target scope.
            [ScopeMessages.NotScopeOwner] = HttpStatusCodes.Forbidden,
            [ScopeMessages.SenderSystemAdminOnly] = HttpStatusCodes.Forbidden,
            // UC-24 (NFR-10) — the request omitted the value to set.
            [ScopeMessages.EnabledRequired] = HttpStatusCodes.BadRequest,
            // UC-49 main flow and AF-49c — pending registrations listed, an empty page included.
            // AF-49a reuses ScopeNotFound (404), AF-49b NotScopeOwner (403), and the page bounds the
            // NFR-10 entries below (400).
            [ScopeMessages.PendingRegistrationsRetrieved] = HttpStatusCodes.Ok,
            // UC-50 main flow — the registration was discarded. AF-50a reuses ScopeNotFound (404) and
            // AF-50b NotScopeOwner (403).
            [ScopeMessages.PendingRegistrationDiscarded] = HttpStatusCodes.Ok,
            // AF-50c — not in this scope, never existed, or already confirmed or purged.
            [ScopeMessages.PendingRegistrationNotFound] = HttpStatusCodes.NotFound,
            // UC-02 read b (NFR-10) — invalid pagination or an over-length name filter.
            [PaginationMessages.InvalidPageNumber] = HttpStatusCodes.BadRequest,
            [PaginationMessages.InvalidPageSize] = HttpStatusCodes.BadRequest,
            [PaginationMessages.FilterTooLong] = HttpStatusCodes.BadRequest,
            // AF-03e/f/g (NFR-23) — the tenant's declared basis or notice URI is not usable.
            [ScopeMessages.ConsentBasisNotSupported] = HttpStatusCodes.BadRequest,
            [ScopeMessages.PrivacyNoticeUriInvalid] = HttpStatusCodes.BadRequest,
            [ScopeMessages.LegalBasisUnknown] = HttpStatusCodes.BadRequest,
            // A customer's scope writes (FR-BI-04, FR-BI-06), as CustomerAccountMessageMap maps them.
            [CustomerAccountMessages.NotAccountHolder] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.AccountNotActive] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.ScopeLimitReached] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.PaymentOverdue] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.AccountSuspended] = BillingStatusCodes.PaymentRequired,
            [CustomerAccountMessages.AppUnavailable] = BillingStatusCodes.PaymentRequired,
            [CustomerAccountMessages.OwnersNotAllowedForCustomer] = HttpStatusCodes.BadRequest,
            // UC-82: moving a frozen scope to another account. AF reuses ScopeNotFound (404), NameAlreadyExists
            // (409) and ScopeLimitReached / AccountNotActive (403).
            [CustomerAccountMessages.ScopeMoved] = HttpStatusCodes.Ok,
            [CustomerAccountMessages.AccountRequired] = HttpStatusCodes.BadRequest,
            [CustomerAccountMessages.ScopeNotBilled] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.AccountNotFound] = HttpStatusCodes.NotFound,
            [CustomerAccountMessages.HolderNotAnOwner] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.ScopeNotFrozen] = HttpStatusCodes.Conflict
        });
}
