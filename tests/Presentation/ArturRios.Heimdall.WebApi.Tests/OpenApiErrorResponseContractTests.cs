using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.WebApi.Documentation;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     Holds the document's error responses to their sources: the handlers' messages looked up in the
///     status maps their actions pass (through <see cref="ErrorResponseCatalog" />, which
///     scripts/error_responses.py derives from the source), the password-hash gate, and the pipeline's
///     filters and middleware, each with the body it writes.
/// </summary>
/// <remarks>
///     scripts/openapi.py --check already fails when the catalog is not what the script derives. These
///     check the derivation itself against the running code: that each message the catalog lists is
///     one its action's map really gives that status (by the message's text, as the server looks it
///     up), that the source names it, that every error a handler fails with directly is listed, and
///     that the hashing paths, the paths to the persistence layer's own statements (#382) and the paths to
///     the database at all (#422) are the ones the source reaches from both ends, that a handler which
///     contains its failures documents none of their 503s (#423), and that the handlers which return a write's
///     errors, in whatever collection, are the ones that document a repository's own failures (#424).
/// </remarks>
public partial class OpenApiResponseContractTests
{
    // What the derivation follows, as scripts/error_responses.py's EXCLUDED_FOLDERS leaves it.
    private static readonly string[] s_excludedFolders =
        ["ArturRios.Heimdall.Domain", "Messages", "Controllers", "Input", "Output", "Documentation", "Migrations", "EntityMaps"];

    private static readonly string[] s_markers =
    [
        ErrorResponseCatalog.Validation, ErrorResponseCatalog.PasswordHash, ErrorResponseCatalog.Deadlock,
        ErrorResponseCatalog.DataStore, ErrorResponseCatalog.RetryAdvisor
    ];

    // The statuses of a failure that is thrown, which the pipeline's filters answer: a handler that contains its
    // failures ([ContainsItsFailures]) lists none of them.
    private static readonly string[] s_thrownMarkers =
        [ErrorResponseCatalog.PasswordHash, ErrorResponseCatalog.Deadlock, ErrorResponseCatalog.DataStore];

    // The operations whose handler contains its failures, each with the tests that hold it to the attribute's
    // promise through HTTP: every statement of its work failing in turn, and all of them at once. A handler
    // marked without them fails the audit below.
    private static readonly Dictionary<string, Type> s_containedFailures = new()
    {
        ["Auth_ResendTwoFactorChallengeCode"] = typeof(UniformResendAnswerTests)
    };

    // What ErrorResponseFilter writes for ErrorSource.Deadlock, as far as a reader needs to tell it apart.
    private const string DeadlockSentence = "to break a deadlock";

    // And what it writes beside it for the other answer of that source: a failed commit's (#413).
    private const string FailedCommitSentence = "the commit of its transaction failed for a temporary reason";

    // What it writes for ErrorSource.DataStore: the same failure of any other statement (#422).
    private const string DataStoreSentence = "could not take one of this request's statements just then";

    // What says how the 503 of a temporary database failure is written, once, whichever of its sources apply.
    private const string TemporarilyUnavailableBody =
        "For any of the database's failures the error is `The data store is temporarily unavailable. Please retry.`, the body's `data` is null, and the answer carries no `Retry-After`.";

    // What reaches the database outside the persistence layer's own classes, as scripts/error_responses.py's
    // DATABASE_ACCESS has it: a repository of the data-access library, read-only or not, and the context.
    [GeneratedRegex(@"\bIAsync(?:ReadOnly)?Repository<|\bAppDbContext\b")]
    private static partial Regex DatabaseAccess();

    [GeneratedRegex(@"\binterface\s+(I\w+)")]
    private static partial Regex InterfaceDeclaration();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex BlockComment();

    [GeneratedRegex(@"//[^\n]*")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"\b(?:class|interface|record|struct)\s+(\w+)")]
    private static partial Regex Declaration();

    [GeneratedRegex(@"\b(?:class|record)\s+\w+(?:<[^>]*>)?\s*(?:\((?:[^()]|\([^()]*\))*\))?\s*:\s*([^{;]+)")]
    private static partial Regex TypeHeader();

    [GeneratedRegex(@"\b([A-Z]\w*)\b")]
    private static partial Regex Identifier();

    [UnitFact]
    public void GivenCatalog_WhenListed_ThenEachOperationIsPublished()
    {
        using var document = LoadDocument();

        var published = Operations(document).Select(operation => operation.OperationId).ToHashSet();

        Assert.NotEmpty(ErrorResponseCatalog.Entries);
        Assert.All(ErrorResponseCatalog.Entries.Keys, operationId => Assert.Contains(operationId, published));
    }

    [UnitFact]
    public void GivenCatalog_WhenItsMessagesAreLookedUpInTheirActionsStatusMaps_ThenEachGivesItsStatus()
    {
        var violations = new List<string>();
        var messages = 0;

        foreach (var (operationId, statuses) in ErrorResponseCatalog.Entries)
        {
            var map = ActionStatusMap(operationId);

            foreach (var (status, entries) in statuses)
            {
                foreach (var symbol in entries.Where(entry => !s_markers.Contains(entry)))
                {
                    messages++;

                    if (!map.TryGetValue(SymbolValue(symbol), out var mapped) || mapped != status)
                    {
                        violations.Add($"{operationId}: {symbol} is listed under {status}, the map gives "
                                       + (map.TryGetValue(SymbolValue(symbol), out var actual)
                                           ? actual.ToString(CultureInfo.InvariantCulture)
                                           : "nothing"));
                    }
                }
            }
        }

        Assert.NotEqual(0, messages);
        Assert.True(
            violations.Count == 0,
            $"{violations.Count} catalog entr(ies) disagree with the status maps:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [UnitFact]
    public void GivenCatalog_WhenItsMessagesAreSearchedForInTheSource_ThenTheCodeNamesEach()
    {
        // Validators are under Input/, which the derivation reaches only through IValidator<T>, so the
        // search is over all the code but the messages' own declarations.
        var code = string.Join('\n', Directory.EnumerateFiles(Repository.PathTo("src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment is "bin" or "obj" or "Messages"))
            .Select(path => LineComment().Replace(BlockComment().Replace(File.ReadAllText(path), string.Empty), string.Empty)));

        var unnamed = ErrorResponseCatalog.Entries.Values
            .SelectMany(statuses => statuses.Values.SelectMany(entries => entries))
            .Where(entry => !s_markers.Contains(entry) && !entry.StartsWith("RelationalErrors.", StringComparison.Ordinal))
            .Distinct()
            .Where(symbol => !Regex.IsMatch(code, $@"\b{Regex.Escape(symbol)}\b"))
            .ToList();

        Assert.Empty(unnamed);
    }

    [UnitFact]
    public void GivenHandlersDirectErrors_WhenLookedUpInTheirStatusMaps_ThenTheCatalogListsEach()
    {
        const string call = ".WithError(";
        var violations = new List<string>();
        var errors = 0;

        foreach (var (operationId, _) in Actions())
        {
            var source = ActionSourceOf(operationId);
            var input = MediatorInput().Match(source);

            if (!input.Success)
            {
                continue;
            }

            var map = ActionStatusMap(operationId);
            var handler = HandlerSource(input.Groups[1].Value);
            var listed = ErrorResponseCatalog.For(operationId);

            for (var index = handler.IndexOf(call, StringComparison.Ordinal);
                 index >= 0;
                 index = handler.IndexOf(call, index + call.Length, StringComparison.Ordinal))
            {
                foreach (Match reference in MessageReference().Matches(Argument(handler, index + call.Length)))
                {
                    var symbol = $"{reference.Groups[1].Value}.{reference.Groups[2].Value}";

                    if (!map.TryGetValue(SymbolValue(symbol), out var status) || status < 400)
                    {
                        continue;
                    }

                    errors++;

                    if (!listed.TryGetValue(status, out var entries) || !entries.Contains(symbol))
                    {
                        violations.Add($"{operationId}: fails with {symbol} ({status}), which the catalog does not list");
                    }
                }
            }
        }

        Assert.NotEqual(0, errors);
        Assert.True(
            violations.Count == 0,
            $"{violations.Count} direct handler error(s) are missing from the catalog:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [UnitFact]
    public void GivenPasswordHashingPaths_WhenFoundFromTheSource_ThenExactlyThoseOperationsDocumentTheGates503()
    {
        using var document = LoadDocument();

        // From the other end than the script: start at the code that derives a hash and mark every
        // file that names a marked type, or an interface a marked type implements, until nothing
        // changes. A handler is on a hashing path when it is marked.
        var sources = FollowedSources();
        var declared = sources.SelectMany(source => source.Declared).ToHashSet();
        var marked = new HashSet<string>();
        var names = new HashSet<string>();

        void Absorb(SourceFile source)
        {
            marked.Add(source.Path);
            names.UnionWith(source.Declared);
            names.UnionWith(source.Bases.Where(name => name.StartsWith('I') && declared.Contains(name)));
        }

        foreach (var source in sources.Where(source => source.Code.Contains("PasswordHashGate.Shared.", StringComparison.Ordinal)))
        {
            Absorb(source);
        }

        Assert.NotEmpty(marked);

        bool changed;

        do
        {
            changed = false;

            foreach (var source in sources.Where(source => !marked.Contains(source.Path)))
            {
                if (source.Identifiers.Overlaps(names))
                {
                    Absorb(source);
                    changed = true;
                }
            }
        } while (changed);

        var reached = Actions()
            .Select(action => action.OperationId)
            .Where(operationId => MediatorInput().Match(ActionSourceOf(operationId)) is { Success: true } input
                                  && marked.Contains(HandlerPath(input.Groups[1].Value)))
            .Order(StringComparer.Ordinal)
            .ToList();

        // A handler that contains its failures logs a saturated gate and answers as ever: the resend, which
        // hashes the code it issues inside its catch (#423).
        var contained = OperationsContainingTheirFailures();
        var hashing = reached.Where(operationId => !contained.Contains(operationId)).ToList();

        // The gate's 503 is the only one that carries Retry-After.
        var documenting = Operations(document)
            .Where(operation => operation.Operation.GetProperty("responses").TryGetProperty("503", out var response)
                                && response.TryGetProperty("headers", out var headers)
                                && headers.TryGetProperty("Retry-After", out _))
            .Select(operation => operation.OperationId)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Contains("Auth_Login", hashing);
        Assert.Contains("Auth_ResendTwoFactorChallengeCode", reached);
        Assert.DoesNotContain("Auth_ResendTwoFactorChallengeCode", hashing);
        Assert.Equal(hashing, documenting);

        foreach (var operationId in hashing)
        {
            Assert.Contains(ErrorResponseCatalog.PasswordHash, ErrorResponseCatalog.For(operationId)[503]);
        }
    }

    [UnitFact]
    public void GivenPathsToThePersistenceLayersOwnStatements_WhenFoundFromTheSource_ThenExactlyThoseOperationsDocumentTheDeadlocks503()
    {
        using var document = LoadDocument();

        // From the other end than the script: start at the classes that run their own statements, the
        // data project's Persistence folder, and at the names of the domain's interfaces for them, and
        // mark every file that names a marked type, or an interface a marked type implements, until
        // nothing changes. A handler is on such a path when it is marked.
        var sources = FollowedSources();
        var declared = sources.SelectMany(source => source.Declared).ToHashSet();
        var marked = new HashSet<string>();
        var names = Directory
            .EnumerateFiles(Repository.PathTo("src", "Domain", "ArturRios.Heimdall.Domain", "Persistence"), "*.cs")
            .SelectMany(path => InterfaceDeclaration().Matches(File.ReadAllText(path)).Select(match => match.Groups[1].Value))
            .ToHashSet();

        Assert.Contains("IScopeCascades", names);

        void Absorb(SourceFile source)
        {
            marked.Add(source.Path);
            names.UnionWith(source.Declared);
            names.UnionWith(source.Bases.Where(name => name.StartsWith('I') && declared.Contains(name)));
        }

        var persistence = Repository.PathTo("src", "Infrastructure", "ArturRios.Heimdall.Data", "Persistence");

        foreach (var source in sources.Where(source => Path.GetDirectoryName(source.Path) == persistence))
        {
            Absorb(source);
        }

        Assert.NotEmpty(marked);

        bool changed;

        do
        {
            changed = false;

            foreach (var source in sources.Where(source => !marked.Contains(source.Path)))
            {
                if (source.Identifiers.Overlaps(names))
                {
                    Absorb(source);
                    changed = true;
                }
            }
        } while (changed);

        var reached = Actions()
            .Select(action => action.OperationId)
            .Where(operationId => MediatorInput().Match(ActionSourceOf(operationId)) is { Success: true } input
                                  && marked.Contains(HandlerPath(input.Groups[1].Value)))
            .Order(StringComparer.Ordinal)
            .ToList();

        // A handler that contains its failures logs the statement PostgreSQL ended, or the commit that failed,
        // and answers as ever: the resend, whose reissue locks and commits inside its catch (#423).
        var contained = OperationsContainingTheirFailures();
        var reaching = reached.Where(operationId => !contained.Contains(operationId)).ToList();

        var documenting = Operations(document)
            .Where(operation => operation.Operation.GetProperty("responses").TryGetProperty("503", out var response)
                                && response.GetProperty("description").GetString()!.Contains(DeadlockSentence, StringComparison.Ordinal))
            .Select(operation => operation.OperationId)
            .Order(StringComparer.Ordinal)
            .ToList();

        // The two a deadlock was produced in through HTTP (DeadlockVictimTests), and one that only reads.
        Assert.Contains("Scope_HardDelete", reaching);
        Assert.Contains("Auth_ResetPassword", reaching);
        Assert.DoesNotContain("Scope_GetById", reaching);
        Assert.Contains("Auth_ResendTwoFactorChallengeCode", reached);
        Assert.DoesNotContain("Auth_ResendTwoFactorChallengeCode", reaching);
        Assert.Equal(reaching, documenting);

        foreach (var operationId in reaching)
        {
            Assert.Contains(ErrorResponseCatalog.Deadlock, ErrorResponseCatalog.For(operationId)[503]);

            // Answered as a repository write's transient failure is: no Retry-After of its own.
            var response = Operations(document).Single(operation => operation.OperationId == operationId)
                .Operation.GetProperty("responses").GetProperty("503");

            // The same classes are the only ones that commit a transaction (CommitSitesTests), so the same
            // operations are the ones a failed commit can answer, and their 503 says so (#413).
            Assert.Contains(FailedCommitSentence, response.GetProperty("description").GetString(), StringComparison.Ordinal);

            Assert.Equal(
                ErrorResponseCatalog.For(operationId)[503].Contains(ErrorResponseCatalog.PasswordHash),
                response.TryGetProperty("headers", out var headers) && headers.TryGetProperty("Retry-After", out _));
        }
    }

    [UnitFact]
    public void GivenPathsToTheDatabase_WhenFoundFromTheSource_ThenExactlyThoseOperationsAndTheAuthenticatedOnesDocumentTheDataStores503()
    {
        using var document = LoadDocument();

        // From the other end than the script: start at the code that reaches the database, which is the data
        // project's Persistence folder, the names of the domain's interfaces for it, and every file that names a
        // repository or the context, and mark every file that names a marked type, or an interface a marked type
        // implements, until nothing changes. A handler is on such a path when it is marked.
        var sources = FollowedSources();
        var declared = sources.SelectMany(source => source.Declared).ToHashSet();
        var marked = new HashSet<string>();
        var names = Directory
            .EnumerateFiles(Repository.PathTo("src", "Domain", "ArturRios.Heimdall.Domain", "Persistence"), "*.cs")
            .SelectMany(path => InterfaceDeclaration().Matches(File.ReadAllText(path)).Select(match => match.Groups[1].Value))
            .ToHashSet();

        void Absorb(SourceFile source)
        {
            marked.Add(source.Path);
            names.UnionWith(source.Declared);
            names.UnionWith(source.Bases.Where(name => name.StartsWith('I') && declared.Contains(name)));
        }

        var persistence = Repository.PathTo("src", "Infrastructure", "ArturRios.Heimdall.Data", "Persistence");

        foreach (var source in sources.Where(source => Path.GetDirectoryName(source.Path) == persistence
                                                       || DatabaseAccess().IsMatch(source.Code)))
        {
            Absorb(source);
        }

        Assert.NotEmpty(marked);

        bool changed;

        do
        {
            changed = false;

            foreach (var source in sources.Where(source => !marked.Contains(source.Path)))
            {
                if (source.Identifiers.Overlaps(names))
                {
                    Absorb(source);
                    changed = true;
                }
            }
        } while (changed);

        var reached = Actions()
            .Select(action => action.OperationId)
            .Where(operationId => MediatorInput().Match(ActionSourceOf(operationId)) is { Success: true } input
                                  && marked.Contains(HandlerPath(input.Groups[1].Value)))
            .ToHashSet();

        // A handler that contains its failures logs the statement the database failed and answers as ever: the
        // resend, whose every read and write is inside its catch (#423). It is anonymous, so nothing reads a
        // caller for it either.
        var contained = OperationsContainingTheirFailures();
        var reaching = reached.Where(operationId => !contained.Contains(operationId)).ToHashSet();

        // ActorLivenessFilter reads the caller of every operation that takes a person's token, before its action.
        var authenticated = Operations(document)
            .Where(operation => operation.Operation.GetProperty("security").GetArrayLength() > 0)
            .Select(operation => operation.OperationId)
            .ToHashSet();

        var documenting = Operations(document)
            .Where(operation => operation.Operation.GetProperty("responses").TryGetProperty("503", out var response)
                                && response.GetProperty("description").GetString()!.Contains(DataStoreSentence, StringComparison.Ordinal))
            .Select(operation => operation.OperationId)
            .Order(StringComparer.Ordinal)
            .ToList();

        // One that only reads, and an anonymous one that reads.
        Assert.Contains("Scope_GetById", reaching);
        Assert.Contains("Auth_Login", reaching);
        Assert.DoesNotContain("Auth_Login", authenticated);
        Assert.NotEmpty(authenticated);
        Assert.Contains("Auth_ResendTwoFactorChallengeCode", reached);
        Assert.DoesNotContain("Auth_ResendTwoFactorChallengeCode", reaching);
        Assert.DoesNotContain("Auth_ResendTwoFactorChallengeCode", authenticated);
        Assert.Equal(reaching.Union(authenticated).Order(StringComparer.Ordinal), documenting);

        // The anonymous operations that answer from memory: they only hand the request to a queue, or read nothing.
        string[] fromMemory =
            ["About_About", "Auth_PasswordRecovery", "HealthCheck_HelloWorld", "SigningKeys_KeySet", "WaitingList_Join"];
        Assert.All(fromMemory, operationId => Assert.DoesNotContain(operationId, documenting));

        // The readiness probe answers its own 503, with its own body, and throws nothing (HealthCheck_Ready).
        Assert.DoesNotContain("HealthCheck_Ready", documenting);

        foreach (var operationId in reaching)
        {
            Assert.Contains(ErrorResponseCatalog.DataStore, ErrorResponseCatalog.For(operationId)[503]);
        }

        foreach (var operationId in documenting)
        {
            var response = Operations(document).Single(operation => operation.OperationId == operationId)
                .Operation.GetProperty("responses").GetProperty("503");

            // Said once, and last of what the filter answers: it holds for the deadlock's victim and the failed
            // commit too, whose own sentences stand before it.
            var description = response.GetProperty("description").GetString()!;
            Assert.EndsWith(TemporarilyUnavailableBody, description, StringComparison.Ordinal);
            Assert.Equal(description.IndexOf(TemporarilyUnavailableBody, StringComparison.Ordinal),
                description.LastIndexOf(TemporarilyUnavailableBody, StringComparison.Ordinal));

            // Answered as a repository write's transient failure is: no Retry-After of its own.
            Assert.Equal(
                ErrorResponseCatalog.For(operationId).TryGetValue(503, out var entries)
                && entries.Contains(ErrorResponseCatalog.PasswordHash),
                response.TryGetProperty("headers", out var headers) && headers.TryGetProperty("Retry-After", out _));
        }

        // A statement that can be a deadlock's victim, or a commit, is a statement that reaches the database: the
        // operations that document those document this, which is where their 503's body is described.
        Assert.All(
            ErrorResponseCatalog.Entries.Where(entry => entry.Value.TryGetValue(503, out var listed)
                                                        && listed.Contains(ErrorResponseCatalog.Deadlock)),
            entry => Assert.Contains(ErrorResponseCatalog.DataStore, entry.Value[503]));
    }

    [UnitFact]
    public void GivenHandlersThatReturnAWritesErrors_WhenFoundFromTheSource_ThenExactlyThoseOperationsDocumentTheRepositorysFailures()
    {
        using var document = LoadDocument();
        var operations = Operations(document).ToDictionary(operation => operation.OperationId);

        // From the other end than the script: start at the code that writes through a repository and mark every
        // file that names a marked type, or an interface a marked type implements, until nothing changes. A
        // handler on such a path returns a write's errors when it hands a collection of errors back, whatever
        // holds them: a result's Errors, or a collection a service returns bare, as the sign-in's code issuer
        // does (#424). Its validator's failures are the one collection it returns that is no write's.
        var sources = FollowedSources();
        var declared = sources.SelectMany(source => source.Declared).ToHashSet();
        var marked = new HashSet<string>();
        var names = new HashSet<string>();

        void Absorb(SourceFile source)
        {
            marked.Add(source.Path);
            names.UnionWith(source.Declared);
            names.UnionWith(source.Bases.Where(name => name.StartsWith('I') && declared.Contains(name)));
        }

        foreach (var source in sources.Where(source => source.Code.Contains("IAsyncRepository<", StringComparison.Ordinal)))
        {
            Absorb(source);
        }

        Assert.NotEmpty(marked);

        bool changed;

        do
        {
            changed = false;

            foreach (var source in sources.Where(source => !marked.Contains(source.Path)))
            {
                if (source.Identifiers.Overlaps(names))
                {
                    Absorb(source);
                    changed = true;
                }
            }
        } while (changed);

        const string call = ".WithErrors(";
        var code = sources.ToDictionary(source => source.Path, source => source.Code);

        bool ReturnsACollectionOfErrors(string handler)
        {
            for (var index = handler.IndexOf(call, StringComparison.Ordinal);
                 index >= 0;
                 index = handler.IndexOf(call, index + call.Length, StringComparison.Ordinal))
            {
                // FluentValidation's failures, each mapped to its message: 400, the catalogue's IValidator.
                if (!Argument(handler, index + call.Length).Contains(".ErrorMessage", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        var returning = Actions()
            .Select(action => action.OperationId)
            .Where(operationId => MediatorInput().Match(ActionSourceOf(operationId)) is { Success: true } input
                                  && marked.Contains(HandlerPath(input.Groups[1].Value))
                                  && ReturnsACollectionOfErrors(code[HandlerPath(input.Groups[1].Value)]))
            .Order(StringComparer.Ordinal)
            .ToList();

        // No code names the integrity violation's message, so an operation lists it by this rule alone.
        const string integrityViolation = $"{nameof(RelationalErrors)}.{nameof(RelationalErrors.IntegrityViolationMessage)}";
        Assert.DoesNotContain(sources, source => source.Code.Contains(integrityViolation, StringComparison.Ordinal));

        var listing = ErrorResponseCatalog.Entries
            .Where(entry => entry.Value.TryGetValue(409, out var conflicts) && conflicts.Contains(integrityViolation))
            .Select(entry => entry.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

        // A result's Errors; the bare collections of a service (the sign-in's code, #424), of a static helper
        // and of the handler's own method; and two that return none: the reset, whose writes are conditional
        // statements that throw, the retirement of the other links included (#427), and the resend, which logs
        // what its reissue returns (FR-2F-16).
        Assert.Contains("Scope_HardDelete", returning);
        Assert.Contains("Auth_Login", returning);
        Assert.Contains("Auth_ReapplyErasures", returning);
        Assert.Contains("Person_Update", returning);
        Assert.DoesNotContain("Auth_ResetPassword", returning);
        Assert.DoesNotContain("Auth_ResendTwoFactorChallengeCode", returning);
        Assert.Equal(returning, listing);

        string[] classified =
        [
            $"{nameof(RelationalErrors)}.{nameof(RelationalErrors.ConcurrencyMessage)}",
            integrityViolation,
            $"{nameof(RelationalErrors)}.{nameof(RelationalErrors.TransientMessage)}",
            $"{nameof(RelationalErrors)}.{nameof(RelationalErrors.UniqueViolationMessage)}"
        ];

        foreach (var operationId in returning)
        {
            var map = ActionStatusMap(operationId);
            var listed = ErrorResponseCatalog.For(operationId);

            // Every action's map holds the persistence failures (DataAccessMessageMap), so each of the four is
            // answered its own status, and the document lists it.
            foreach (var symbol in classified)
            {
                Assert.True(map.TryGetValue(SymbolValue(symbol), out var status), $"{operationId}: its map does not hold {symbol}");
                Assert.True(
                    listed.TryGetValue(status, out var entries) && entries.Contains(symbol),
                    $"{operationId}: returns a write's errors, and the catalog does not list {symbol} under {status}");
                Assert.Contains($"{status}", Statuses(operations[operationId].Operation));
            }
        }
    }

    [UnitFact]
    public void GivenHandlersThatContainTheirFailures_WhenCatalogAndDocumentRead_ThenNeitherListsA503OfWhatTheyThrow()
    {
        using var document = LoadDocument();
        var operations = Operations(document).ToDictionary(operation => operation.OperationId);

        // The attribute is a promise the script cannot check, so each handler that carries it is listed here
        // with the tests that hold it to the promise through HTTP.
        var contained = OperationsContainingTheirFailures();

        Assert.Equal(s_containedFailures.Keys.Order(StringComparer.Ordinal), contained.Order(StringComparer.Ordinal));

        // And no other class carries it: the script reads it on a handler's own file alone.
        Assert.Equal(
            contained.Count,
            typeof(ContainsItsFailuresAttribute).Assembly.GetTypes()
                .Count(type => type.GetCustomAttribute<ContainsItsFailuresAttribute>() is not null));

        foreach (var operationId in contained)
        {
            Assert.DoesNotContain(
                ErrorResponseCatalog.For(operationId).Values.SelectMany(entries => entries),
                entry => s_thrownMarkers.Contains(entry));
        }

        // The resend returns no error and is anonymous, so nothing is left that answers 503: the catalogue has
        // no entry for it and the document lists none (FR-2F-16, #412). What the pipeline around the handler
        // answers stays: the 400 of a body that cannot be bound, the limiters' 429, and the 500 of a failure
        // outside the catch, such as the check of the token's.
        const string resend = "Auth_ResendTwoFactorChallengeCode";

        Assert.Empty(ErrorResponseCatalog.For(resend));
        Assert.Equal(
            ["200", "400", "408", "413", "414", "415", "429", "431", "500", "502", "504", "505"],
            Statuses(operations[resend].Operation));
    }

    [UnitFact]
    public void GivenCatalog_WhenDocumentRead_ThenEachStatusIsDocumentedWithTheActionsEnvelope()
    {
        using var document = LoadDocument();
        var operations = Operations(document).ToDictionary(operation => operation.OperationId);
        var violations = new List<string>();

        foreach (var (operationId, statuses) in ErrorResponseCatalog.Entries)
        {
            var operation = operations[operationId].Operation;
            var responses = operation.GetProperty("responses");
            var readsBody = operation.TryGetProperty("requestBody", out _);

            foreach (var status in statuses.Keys.Where(status => statuses[status].Any(entry => entry is not ErrorResponseCatalog.PasswordHash and not ErrorResponseCatalog.RetryAdvisor)))
            {
                // Where Kestrel can also refuse the body with the same status, ExceptionMiddleware's
                // empty-string data joins the handler's envelope, and only ObjectDataOutput holds both.
                var envelope = readsBody && s_requestBodyStatuses.Contains(status)
                    ? "#/components/schemas/ObjectDataOutput"
                    : EnvelopeOf(responses);

                if (!responses.TryGetProperty($"{status}", out var response))
                {
                    violations.Add($"{operationId}: {status} is not documented");
                }
                else if (SchemaReference(response) != envelope)
                {
                    violations.Add($"{operationId}: {status} documents {SchemaReference(response)}, the handler writes {envelope}");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            $"{violations.Count} handler error status(es) are not documented as the handler writes them:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [UnitFact]
    public void GivenPublishedDocument_WhenRead_ThenEveryOperationDocuments500WithTheExceptionEnvelope()
    {
        using var document = LoadDocument();

        Assert.All(Operations(document), operation =>
        {
            var response = operation.Operation.GetProperty("responses").GetProperty("500");

            // ExceptionMiddleware writes DataOutput<string> with an empty data, as JSON whatever is accepted.
            // Beside Traefik's text/plain for its own 500.
            Assert.Equal(["application/json", "text/plain"], MediaTypes(response));
            Assert.Equal("#/components/schemas/StringDataOutput", SchemaReference(response));
        });
    }

    [UnitFact]
    public void GivenAuthenticatedOperations_WhenTheir401And403Read_ThenEachHasTheBodyItsSourcesWrite()
    {
        using var document = LoadDocument();
        var subjectRights = Actions()
            .Where(action => action.Action.GetCustomAttribute<DataSubjectRightAttribute>() is not null)
            .Select(action => action.OperationId)
            .ToHashSet();
        var checkedOperations = 0;

        foreach (var (_, _, operationId, operation) in Operations(document))
        {
            var anonymous = operation.GetProperty("security").GetArrayLength() == 0;
            var role = operation.GetProperty("description").GetString()!.Contains("**Requires role:**", StringComparison.Ordinal);
            var responses = operation.GetProperty("responses");
            var listed = ErrorResponseCatalog.For(operationId);

            if (anonymous)
            {
                continue;
            }

            checkedOperations++;

            // AuthenticationMiddleware and the authorization filters write ProcessOutput: no data. When
            // the handler can answer the same status, its envelope (data null) holds both bodies.
            var expected401 = listed.ContainsKey(401) ? EnvelopeOf(responses) : "#/components/schemas/ProcessOutput";
            Assert.Equal(expected401, SchemaReference(responses.GetProperty("401")));

            if (role || !subjectRights.Contains(operationId))
            {
                var expected403 = listed.ContainsKey(403) ? EnvelopeOf(responses) : "#/components/schemas/ProcessOutput";
                Assert.Equal(expected403, SchemaReference(responses.GetProperty("403")));
            }
        }

        Assert.NotEqual(0, checkedOperations);

        var processOutput = Schemas(document).Single(schema => schema.Name == "ProcessOutput").Value;

        Assert.Equal(
            ["errors", "messages", "success", "timestamp"],
            Properties(processOutput).Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    [UnitFact]
    public void GivenOperationsBindingABodyOrQuery_WhenRead_ThenEachDocuments400()
    {
        using var document = LoadDocument();

        var binding = Operations(document)
            .Where(operation => operation.Operation.TryGetProperty("requestBody", out _)
                                || (operation.Operation.TryGetProperty("parameters", out var parameters)
                                    && parameters.EnumerateArray().Any(parameter => parameter.GetProperty("in").GetString() == "query")))
            .ToList();

        Assert.NotEmpty(binding);
        Assert.All(binding, operation =>
            Assert.True(operation.Operation.GetProperty("responses").TryGetProperty("400", out _), operation.OperationId));
    }

    [UnitFact]
    public void GivenEmailBudgetOperations_WhenRead_ThenEachDocumentsItsHandlers429()
    {
        using var document = LoadDocument();
        var operations = Operations(document).ToDictionary(operation => operation.OperationId);

        string[] budgeted = ["Person_SendVerificationEmail", "Person_SendPasswordReset"];

        foreach (var operationId in budgeted)
        {
            var responses = operations[operationId].Operation.GetProperty("responses");

            Assert.Contains("PersonMessages.AccountEmailSentRecently", ErrorResponseCatalog.For(operationId)[429]);
            Assert.Equal(EnvelopeOf(responses), SchemaReference(responses.GetProperty("429")));
        }
    }

    /// <summary>The schema the action's handler writes an error in: its lowest 2xx envelope, or ObjectDataOutput.</summary>
    private static string EnvelopeOf(JsonElement responses) =>
        responses.EnumerateObject()
            .Where(response => response.Name.StartsWith('2') && response.Value.TryGetProperty("content", out _))
            .OrderBy(response => response.Name, StringComparer.Ordinal)
            .Select(response => SchemaReference(response.Value))
            .FirstOrDefault()
        ?? "#/components/schemas/ObjectDataOutput";

    private static string ActionSourceOf(string operationId) =>
        ActionSource(operationId[..operationId.IndexOf('_')], operationId[(operationId.IndexOf('_') + 1)..]);

    /// <summary>The status map the action passes, keyed by message text as the server looks it up.</summary>
    private static IReadOnlyDictionary<string, int> ActionStatusMap(string operationId)
    {
        var map = StatusMapArgument().Match(ActionSourceOf(operationId));

        Assert.True(map.Success, $"{operationId}: no statusMap argument");

        return StatusMap(map.Groups[1].Value);
    }

    /// <summary>The text of a message constant: one of the Messages classes, or the data library's RelationalErrors.</summary>
    private static string SymbolValue(string symbol)
    {
        var separator = symbol.IndexOf('.');
        var type = symbol[..separator] == nameof(RelationalErrors)
            ? typeof(RelationalErrors)
            : MessagesType(symbol[..separator]);
        var field = type.GetField(symbol[(separator + 1)..], BindingFlags.Public | BindingFlags.Static);

        Assert.True(field is not null, $"{symbol} is not a message constant");

        return (string)field.GetValue(null)!;
    }

    /// <summary>
    ///     The operations whose handler carries <see cref="ContainsItsFailuresAttribute" />, read from the compiled
    ///     handlers: the other end from the script, which reads the attribute's name in the handler's source.
    /// </summary>
    private static HashSet<string> OperationsContainingTheirFailures()
    {
        var handlers = typeof(ContainsItsFailuresAttribute).Assembly.GetTypes()
            .Where(type => type.GetCustomAttribute<ContainsItsFailuresAttribute>() is not null)
            .Select(type => type.Name)
            .ToHashSet();

        return
        [
            .. Actions()
                .Select(action => action.OperationId)
                .Where(operationId => MediatorInput().Match(ActionSourceOf(operationId)) is { Success: true } input
                                      && handlers.Contains($"{input.Groups[1].Value}Handler"))
        ];
    }

    private static string HandlerPath(string input) =>
        Directory
            .EnumerateFiles(Repository.PathTo("src", "Application"), $"{input}Handler.cs", SearchOption.AllDirectories)
            .Single(path => Path.GetFileName(Path.GetDirectoryName(path)) == "Handlers");

    private sealed record SourceFile(
        string Path, string Code, HashSet<string> Declared, HashSet<string> Bases, HashSet<string> Identifiers);

    /// <summary>The code under src/ that the derivation follows, comments stripped.</summary>
    private static List<SourceFile> FollowedSources() =>
    [
        .. Directory.EnumerateFiles(Repository.PathTo("src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment is "bin" or "obj" || s_excludedFolders.Contains(segment)))
            .Select(path =>
            {
                var code = LineComment().Replace(BlockComment().Replace(File.ReadAllText(path), string.Empty), string.Empty);

                return new SourceFile(
                    path,
                    code,
                    [.. Declaration().Matches(code).Select(match => match.Groups[1].Value)],
                    [.. TypeHeader().Matches(code).SelectMany(match => Identifier().Matches(match.Groups[1].Value)).Select(match => match.Groups[1].Value)],
                    [.. Identifier().Matches(code).Select(match => match.Groups[1].Value)]);
            })
    ];
}
