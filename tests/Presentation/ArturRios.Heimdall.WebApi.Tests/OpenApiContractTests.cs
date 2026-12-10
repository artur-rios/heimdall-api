using System.Text.Json;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests;

// Guards the published contract against the defect fixed on 2026-08-12: the mediator's input DTOs
// double as the wire DTOs, so a property the server assigns from the route or the token is
// indistinguishable, to the framework, from one the client sends. Both leaks it produced are
// checked here, over the document itself rather than over the DTOs — a DTO-level reflection test
// would also flag the commands the controller constructs in code, which never reach the contract at
// all. These are [UnitFact]: no database, no host, just the committed file.
public class OpenApiContractTests
{
    // Server-populated on every endpoint without exception, unlike ScopeId — LoginCommand,
    // PasswordRecoveryCommand and GoogleSignInCommand take a genuine client-supplied ScopeId on
    // routes with no {scopeId} segment, which is why the route-collision test below keys off the
    // operation's own path parameters instead of a name blocklist.
    // actingApplication is an object (FR-AP-18): ApiExplorer would publish its members as
    // "ActingApplication.ApplicationId" and so on, so a name counts by its first segment.
    private static readonly string[] s_serverPopulated = ["actingPersonId", "actingRole", "actingApplication"];

    private static readonly string[] s_httpMethods =
        ["get", "put", "post", "delete", "patch", "options", "head"];

    [UnitFact]
    public void GivenPublishedDocument_WhenOperationsInspected_ThenNothingRepeatsAPathParameter()
    {
        using var document = LoadDocument();
        var violations = new List<string>();

        foreach (var (route, method, operation) in Operations(document))
        {
            var pathNames = ParameterNames(operation, "path");

            violations.AddRange(ParameterNames(operation, "query")
                .Where(name => pathNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                .Select(name => $"{method} {route}: query parameter '{name}' repeats the route"));

            violations.AddRange(RequestBodyPropertyNames(document, operation)
                .Where(name => pathNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                .Select(name => $"{method} {route}: body property '{name}' repeats the route"));
        }

        Assert.True(violations.Count == 0, Report(violations));
    }

    [UnitFact]
    public void GivenPublishedDocument_WhenOperationsInspected_ThenNothingExposesTheActingCaller()
    {
        using var document = LoadDocument();
        var violations = new List<string>();

        foreach (var (route, method, operation) in Operations(document))
        {
            violations.AddRange(ParameterNames(operation, "query")
                .Where(IsServerPopulated)
                .Select(name => $"{method} {route}: query parameter '{name}'"));

            violations.AddRange(RequestBodyPropertyNames(document, operation)
                .Where(IsServerPopulated)
                .Select(name => $"{method} {route}: body property '{name}'"));
        }

        Assert.True(violations.Count == 0, Report(violations));
    }

    // The one path allowed outside /api/: the signing key set. It is not for the web UI, and the UI host
    // never serves it — consumers fetch it from the API's own host or the edge network
    // (http://heimdall-api.<env>:8080), never through the web UI's host. Compared for equality, so
    // the exemption cannot go stale.
    private static readonly string[] s_pathsOutsideApi = ["/.well-known/jwks.json"];

    // yggdrasil hands the web UI's host to the API only for paths under /api/ (its
    // heimdall-api.proxy.yml); anything else on that host is served by heimdall-ui's nginx, which
    // answers every unknown path with index.html. A route outside /api/ therefore works locally, where
    // the UI calls the API directly, and fails in every deployed environment — which is how the health
    // screen broke in production on 2026-10-09.
    [UnitFact]
    public void GivenPublishedDocument_WhenPathsInspected_ThenOnlyTheKeySetIsOutsideApi()
    {
        using var document = LoadDocument();

        var outside = document.RootElement.GetProperty("paths").EnumerateObject()
            .Select(path => path.Name)
            .Where(path => !path.StartsWith("/api/", StringComparison.Ordinal))
            .ToList();

        Assert.True(
            s_pathsOutsideApi.SequenceEqual(outside),
            $"Expected exactly [{string.Join(", ", s_pathsOutsideApi)}] outside /api/, found {outside.Count}:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, outside));
    }

    // The mediator's queries inherit BaseQuery's PageNumber and PageSize, so a query bound straight from
    // the wire publishes them even where nothing is paged. The two anonymous registration lookups are
    // read by heimdall-ui and fortuna's generated clients, so their inputs are pinned to exactly the
    // names SRD §5 documents.
    [UnitFact]
    public void GivenTheAnonymousRegistrationLookups_WhenDocumentRead_ThenTheyTakeOnlyTheirDocumentedInputs()
    {
        // Given
        using var document = LoadDocument();
        var paths = document.RootElement.GetProperty("paths");

        // When
        var modeLookup = paths.GetProperty("/api/auth/registration-mode").GetProperty("get");
        var codeCheck = paths.GetProperty("/api/auth/invitations/check").GetProperty("post");

        // Then
        Assert.Equal(["scopeId"], ParameterNames(modeLookup, "query"));
        Assert.Empty(RequestBodyPropertyNames(document, modeLookup));
        Assert.Empty(ParameterNames(codeCheck, "query"));
        Assert.Equal(["code", "kind", "scopeId"], RequestBodyPropertyNames(document, codeCheck).Order());
    }

    // Both invitation send routes are under the account-creation limit (Threat Model TH-51); a generated
    // client must know they can answer 429.
    [UnitFact]
    public void GivenTheInvitationSendRoutes_WhenDocumentRead_ThenEachListsTooManyRequests()
    {
        // Given
        using var document = LoadDocument();
        var paths = document.RootElement.GetProperty("paths");

        // When
        var responses = new[] { "/api/scopes/{id}/registration-invitations", "/api/system/registration-invitations" }
            .Select(route => paths.GetProperty(route).GetProperty("post").GetProperty("responses"));

        // Then
        Assert.All(responses, statuses => Assert.True(statuses.TryGetProperty("429", out _)));
    }

    private static bool IsServerPopulated(string name) =>
        s_serverPopulated.Contains(name.Split('.')[0], StringComparer.OrdinalIgnoreCase);

    private static string Report(List<string> violations) =>
        $"The published contract exposes {violations.Count} server-populated field(s):"
        + Environment.NewLine
        + string.Join(Environment.NewLine, violations);

    private static JsonDocument LoadDocument() =>
        JsonDocument.Parse(File.ReadAllText(DocumentPath()));

    // Overridable so the test can be pointed at a document out of git history, which is how it was
    // shown to fail before the fix landed.
    private static string DocumentPath() =>
        Environment.GetEnvironmentVariable("HEIMDALL_OPENAPI_DOCUMENT")
        ?? Path.Combine(Repository.Root, "docs", "openapi", "heimdall.json");

    private static IEnumerable<(string Route, string Method, JsonElement Operation)> Operations(
        JsonDocument document)
    {
        foreach (var path in document.RootElement.GetProperty("paths").EnumerateObject())
        {
            foreach (var operation in path.Value.EnumerateObject()
                         .Where(candidate => s_httpMethods.Contains(candidate.Name)))
            {
                yield return (path.Name, operation.Name.ToUpperInvariant(), operation.Value);
            }
        }
    }

    private static List<string> ParameterNames(JsonElement operation, string location) =>
        operation.TryGetProperty("parameters", out var parameters)
            ?
            [
                .. parameters.EnumerateArray()
                    .Where(parameter => parameter.GetProperty("in").GetString() == location)
                    .Select(parameter => parameter.GetProperty("name").GetString()!)
            ]
            : [];

    private static IEnumerable<string> RequestBodyPropertyNames(
        JsonDocument document, JsonElement operation)
    {
        if (!operation.TryGetProperty("requestBody", out var body)
            || !body.TryGetProperty("content", out var content))
        {
            return [];
        }

        return content.EnumerateObject()
            .Select(media => media.Value.GetProperty("schema"))
            .SelectMany(schema => PropertyNames(document, schema))
            .Distinct();
    }

    private static IEnumerable<string> PropertyNames(JsonDocument document, JsonElement schema)
    {
        var resolved = schema.TryGetProperty("$ref", out var reference)
            ? Resolve(document, reference.GetString()!)
            : schema;

        return resolved.TryGetProperty("properties", out var properties)
            ? properties.EnumerateObject().Select(property => property.Name).ToList()
            : [];
    }

    private static JsonElement Resolve(JsonDocument document, string reference) =>
        document.RootElement
            .GetProperty("components")
            .GetProperty("schemas")
            .GetProperty(reference[(reference.LastIndexOf('/') + 1)..]);
}
