"""Unit tests for error_responses.py, the derivation of each handler's error statuses.

Run from the repository root:  python -m unittest discover -s scripts -p "test_*.py"

Each case builds a small source tree in a temporary directory with the repository's layout -- a
controller, a handler, messages and their status map -- and reads what the derivation makes of it.
The last case holds the committed catalog to the repository's own source.
"""

import tempfile
import textwrap
import unittest
from pathlib import Path

import error_responses

MESSAGES = """\
namespace Sample.Messages;

public static class WidgetMessages
{
    public const string WidgetUpdated = "Widget updated.";
    public const string WidgetNotFound = "Widget not found.";
    public const string NameTaken =
        "A widget with " + "this name exists.";
    public const string Unmapped = "Not in any map.";
    public const string Locked = "Locked; try again later.";
    public const string Busy = "Busy; retry in a minute.";
}
"""

MAP = """\
namespace Sample.Messages;

public static class WidgetMessageMap
{
    public static readonly IReadOnlyDictionary<string, int> StatusCodes =
        DataAccessMessageMap.CombinedWith(new Dictionary<string, int>
        {
            [WidgetMessages.WidgetUpdated] = HttpStatusCodes.Ok,
            [WidgetMessages.WidgetNotFound] = HttpStatusCodes.NotFound,
            [WidgetMessages.NameTaken] =
                HttpStatusCodes.Conflict,
            [WidgetMessages.Locked] = HttpStatusCodes.Conflict,
            [WidgetMessages.Busy] = HttpStatusCodes.ServiceUnavailable
        });
}
"""

DATA_ACCESS_MAP = """\
public static class DataAccessMessageMap
{
    private static readonly IReadOnlyDictionary<string, int> s_statusCodes = new Dictionary<string, int>
    {
        [RelationalErrors.UniqueViolationMessage] = HttpStatusCodes.Conflict,
        [RelationalErrors.IntegrityViolationMessage] = HttpStatusCodes.Conflict,
        [RelationalErrors.ConcurrencyMessage] = HttpStatusCodes.Conflict,
        [RelationalErrors.TransientMessage] = HttpStatusCodes.ServiceUnavailable
    };
}
"""

CONTROLLER = """\
public class WidgetController(CommandMediator commandMediator) : Controller
{
    [HttpPut("widgets/{id:guid}")]
    public async Task<ActionResult<DataOutput<UpdateWidgetCommandOutput?>>> Update(
        Guid id, [FromBody] UpdateWidgetCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<UpdateWidgetCommand, UpdateWidgetCommandOutput>(command);

        return result.ToActionResult(statusMap: WidgetMessageMap.StatusCodes);
    }
}
"""


def handler(body, parameters="TimeProvider clock", attribute=""):
    return attribute + textwrap.dedent(f"""\
        public class UpdateWidgetCommandHandler(
            {parameters})
            : ICommandHandlerAsync<UpdateWidgetCommand, UpdateWidgetCommandOutput>
        {{
            public async Task<DataOutput<UpdateWidgetCommandOutput?>> HandleAsync(UpdateWidgetCommand command)
            {{
                var output = DataOutput<UpdateWidgetCommandOutput?>.New;
        {textwrap.indent(textwrap.dedent(body), "        ")}
                return output.WithMessage(WidgetMessages.WidgetUpdated);
            }}
        }}
        """)


class DeriveTests(unittest.TestCase):
    def derive(self, handler_source, extra=None):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            files = {
                "src/Application/Sample.Shared/Messages/WidgetMessages.cs": MESSAGES,
                "src/Application/Sample.Shared/Messages/WidgetMessageMap.cs": MAP,
                "src/Application/Sample.Shared/Messages/DataAccessMessageMap.cs": DATA_ACCESS_MAP,
                "src/Application/Sample.Command/Handlers/UpdateWidgetCommandHandler.cs": handler_source,
                "src/Presentation/ArturRios.Heimdall.WebApi/Controllers/WidgetController.cs": CONTROLLER,
                **(extra or {}),
            }

            for path, text in files.items():
                (root / path).parent.mkdir(parents=True, exist_ok=True)
                (root / path).write_text(text, encoding="utf-8")

            return error_responses.derive(root)

    def test_given_a_mapped_error_when_derived_then_it_is_listed_under_its_status(self):
        catalog = self.derive(handler("return output.WithError(WidgetMessages.WidgetNotFound);"))

        self.assertEqual({"404": ["WidgetMessages.WidgetNotFound"]}, catalog["Widget_Update"])

    def test_given_a_twin_hidden_from_the_document_when_derived_then_only_the_published_action_is_listed(self):
        twin = CONTROLLER.replace(
            "    [HttpPut(\"widgets/{id:guid}\")]\n    public async",
            "    [HttpPut(\"widgets/{id:guid}\")]\n    [AllowAnonymous]\n    [ApiExplorerSettings(IgnoreApi = true)]\n"
            "    public async").replace("> Update(", "> UpdateAsApplication(")
        self.assertIn("IgnoreApi", twin)
        controller = CONTROLLER.replace("\n}\n", "\n\n" + twin.split("{\n", 1)[1])

        catalog = self.derive(
            handler("return output.WithError(WidgetMessages.WidgetNotFound);"),
            {"src/Presentation/ArturRios.Heimdall.WebApi/Controllers/WidgetController.cs": controller})

        self.assertEqual(["Widget_Update"], sorted(catalog))

    def test_given_a_message_split_over_lines_when_derived_then_its_text_is_looked_up(self):
        catalog = self.derive(handler("return output.WithError(WidgetMessages.NameTaken);"))

        self.assertEqual({"409": ["WidgetMessages.NameTaken"]}, catalog["Widget_Update"])

    def test_given_messages_with_a_semicolon_in_their_text_when_derived_then_each_keeps_its_own_entry(self):
        catalog = self.derive(handler("""
            if (a) return output.WithError(WidgetMessages.Locked);
            return output.WithError(WidgetMessages.Busy);
            """))

        self.assertEqual(
            {"409": ["WidgetMessages.Locked"], "503": ["WidgetMessages.Busy"]}, catalog["Widget_Update"])

    def test_given_only_success_and_unmapped_messages_when_derived_then_the_operation_is_left_out(self):
        catalog = self.derive(handler("if (command.Id == default) return output.WithError(WidgetMessages.Unmapped);"))

        self.assertNotIn("Widget_Update", catalog)

    def test_given_a_message_named_only_in_a_comment_when_derived_then_it_is_not_listed(self):
        catalog = self.derive(handler("// WidgetMessages.WidgetNotFound is answered elsewhere."))

        self.assertNotIn("Widget_Update", catalog)

    def test_given_a_service_that_fails_when_derived_then_its_errors_count_for_the_handler(self):
        service = {
            "src/Application/Sample.Command/Services/IWidgetLookup.cs": "public interface IWidgetLookup;\n",
            "src/Application/Sample.Command/Services/WidgetLookup.cs": textwrap.dedent("""\
                public class WidgetLookup : IWidgetLookup
                {
                    public string? Refuse() => WidgetMessages.WidgetNotFound;
                }
                """),
        }

        catalog = self.derive(handler("", parameters="IWidgetLookup lookup"), service)

        self.assertEqual({"404": ["WidgetMessages.WidgetNotFound"]}, catalog["Widget_Update"])

    def test_given_a_validator_when_derived_then_400_is_listed(self):
        validator = {
            "src/Application/Sample.Command/Input/Validation/UpdateWidgetCommandValidator.cs":
                "public class UpdateWidgetCommandValidator : AbstractValidator<UpdateWidgetCommand>;\n",
        }

        catalog = self.derive(handler("", parameters="IValidator<UpdateWidgetCommand> validator"), validator)

        self.assertEqual({"400": [error_responses.VALIDATION]}, catalog["Widget_Update"])

    def test_given_a_repository_write_whose_errors_are_returned_when_derived_then_its_failures_are_listed(self):
        body = """\
            var update = await widgetWriter.UpdateAsync(widget);
            if (!update.Success) return output.WithErrors(update.Errors);
            """

        catalog = self.derive(handler(body, parameters="IAsyncRepository<Widget, long> widgetWriter"))

        self.assertEqual(
            {
                "409": [
                    "RelationalErrors.ConcurrencyMessage",
                    "RelationalErrors.IntegrityViolationMessage",
                    "RelationalErrors.UniqueViolationMessage",
                ],
                "503": [error_responses.DATA_STORE, "RelationalErrors.TransientMessage"],
            },
            catalog["Widget_Update"])

    def test_given_a_services_repository_write_whose_errors_are_returned_when_derived_then_its_failures_are_listed(self):
        service = {
            "src/Application/Sample.Command/Services/WidgetCascade.cs": textwrap.dedent("""\
                public sealed record WidgetCascadeResult(IReadOnlyList<string> Errors);

                public sealed class WidgetCascade(IAsyncRepository<Widget, long> widgetWriter)
                {
                    public async Task<WidgetCascadeResult> RetireAsync(Widget widget) =>
                        new([.. (await widgetWriter.UpdateAsync(widget)).Errors]);
                }
                """),
        }
        body = """\
            var cascade = await widgetCascade.RetireAsync(widget);
            if (cascade.Errors.Count > 0) return output.WithErrors(cascade.Errors);
            """

        catalog = self.derive(handler(body, parameters="WidgetCascade widgetCascade"), service)

        self.assertEqual(
            {
                "409": [
                    "RelationalErrors.ConcurrencyMessage",
                    "RelationalErrors.IntegrityViolationMessage",
                    "RelationalErrors.UniqueViolationMessage",
                ],
                "503": [error_responses.DATA_STORE, "RelationalErrors.TransientMessage"],
            },
            catalog["Widget_Update"])

    def test_given_returned_errors_and_only_a_read_reached_when_derived_then_the_data_stores_503_alone_is_listed(self):
        service = {
            "src/Application/Sample.Command/Services/WidgetCheck.cs": textwrap.dedent("""\
                public sealed record WidgetCheckResult(IReadOnlyList<string> Errors);

                public sealed class WidgetCheck(IAsyncReadOnlyRepository<Widget, long> widgetReader)
                {
                    public WidgetCheckResult Check(Widget widget) => new([]);
                }
                """),
        }
        body = """\
            var check = widgetCheck.Check(widget);
            if (check.Errors.Count > 0) return output.WithErrors(check.Errors);
            """

        catalog = self.derive(handler(body, parameters="WidgetCheck widgetCheck"), service)

        self.assertEqual({"503": [error_responses.DATA_STORE]}, catalog["Widget_Update"])

    # A service that writes through a repository inside the handler's request and hands the write's errors back
    # as a collection of its own, with no result type around them: the sign-in's code issuer (#424).
    CODE_ISSUER = {
        "src/Application/Sample.Command/Services/IWidgetCodeIssuer.cs": textwrap.dedent("""\
            public interface IWidgetCodeIssuer
            {
                Task<IEnumerable<string>?> ReissueAsync(Widget widget);
            }
            """),
        "src/Application/Sample.Command/Services/WidgetCodeIssuer.cs": textwrap.dedent("""\
            public sealed class WidgetCodeIssuer(IAsyncRepository<WidgetCode, long> codeWriter) : IWidgetCodeIssuer
            {
                public async Task<IEnumerable<string>?> ReissueAsync(Widget widget)
                {
                    var creation = await codeWriter.CreateAsync(new WidgetCode { WidgetId = widget.Id });

                    return creation.Success ? null : creation.Errors;
                }
            }
            """),
    }
    REPOSITORY_FAILURES = {
        "409": [
            "RelationalErrors.ConcurrencyMessage",
            "RelationalErrors.IntegrityViolationMessage",
            "RelationalErrors.UniqueViolationMessage",
        ],
        "503": [error_responses.DATA_STORE, "RelationalErrors.TransientMessage"],
    }

    def test_given_a_services_write_whose_errors_come_back_as_a_collection_when_derived_then_its_failures_are_listed(self):
        body = """\
            var codeErrors = await codeIssuer.ReissueAsync(widget);
            if (codeErrors is not null)
            {
                return output.WithErrors(codeErrors);
            }
            """

        catalog = self.derive(handler(body, parameters="IWidgetCodeIssuer codeIssuer"), self.CODE_ISSUER)

        self.assertEqual(self.REPOSITORY_FAILURES, catalog["Widget_Update"])

    def test_given_writes_errors_returned_joined_in_one_collection_when_derived_then_their_failures_are_listed(self):
        body = """\
            var first = await codeIssuer.ReissueAsync(widget) ?? [];
            var second = await codeIssuer.ReissueAsync(other) ?? [];
            return first.Any() || second.Any()
                ? output.WithData(new UpdateWidgetCommandOutput()).WithErrors([.. first, .. second])
                : output;
            """

        catalog = self.derive(handler(body, parameters="IWidgetCodeIssuer codeIssuer"), self.CODE_ISSUER)

        self.assertEqual(self.REPOSITORY_FAILURES, catalog["Widget_Update"])

    def test_given_a_write_and_only_the_validators_failures_returned_when_derived_then_no_failure_of_the_write_is_listed(self):
        validator = {
            "src/Application/Sample.Command/Input/Validation/UpdateWidgetCommandValidator.cs":
                "public class UpdateWidgetCommandValidator : AbstractValidator<UpdateWidgetCommand>;\n",
        }
        body = """\
            var validation = await validator.ValidateAsync(command);
            if (!validation.IsValid)
            {
                return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
            }
            await codeIssuer.ReissueAsync(widget);
            """

        catalog = self.derive(
            handler(body, parameters="IValidator<UpdateWidgetCommand> validator, IWidgetCodeIssuer codeIssuer"),
            {**self.CODE_ISSUER, **validator})

        self.assertEqual(
            {"400": [error_responses.VALIDATION], "503": [error_responses.DATA_STORE]}, catalog["Widget_Update"])

    def test_given_a_writes_errors_logged_and_not_returned_when_derived_then_no_failure_of_the_write_is_listed(self):
        body = """\
            var codeErrors = await codeIssuer.ReissueAsync(widget);
            if (codeErrors is not null)
            {
                logger.LogWarning("The widget's code could not be stored: {Errors}", string.Join(" | ", codeErrors));
            }
            """

        catalog = self.derive(handler(body, parameters="IWidgetCodeIssuer codeIssuer"), self.CODE_ISSUER)

        self.assertEqual({"503": [error_responses.DATA_STORE]}, catalog["Widget_Update"])

    def test_given_a_handler_that_contains_its_failures_when_derived_then_a_collection_it_returns_is_still_listed(self):
        body = """\
            try
            {
                var codeErrors = await codeIssuer.ReissueAsync(widget);
                if (codeErrors is not null) return output.WithErrors(codeErrors);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "The widget was not updated");
            }
            """

        catalog = self.derive(
            handler(body, parameters="IWidgetCodeIssuer codeIssuer", attribute="[ContainsItsFailures]\n"),
            self.CODE_ISSUER)

        self.assertEqual(
            {**self.REPOSITORY_FAILURES, "503": ["RelationalErrors.TransientMessage"]}, catalog["Widget_Update"])

    def test_given_a_read_only_repository_of_the_handlers_own_when_derived_then_the_data_stores_503_is_listed(self):
        catalog = self.derive(handler(
            "if (!await widgetReader.Query().AnyAsync()) return output.WithError(WidgetMessages.WidgetNotFound);",
            "IAsyncReadOnlyRepository<Widget, long> widgetReader"))

        self.assertEqual(
            {"404": ["WidgetMessages.WidgetNotFound"], "503": [error_responses.DATA_STORE]}, catalog["Widget_Update"])

    def test_given_nothing_of_the_database_reached_when_derived_then_no_503_of_the_data_store_is_listed(self):
        service = {
            "src/Application/Sample.Command/Services/WidgetQueue.cs": textwrap.dedent("""\
                public sealed class WidgetQueue
                {
                    public bool TryEnqueue(string name) => name.Length > 0;
                }
                """),
        }

        catalog = self.derive(
            handler("if (!queue.TryEnqueue(command.Name)) return output.WithError(WidgetMessages.WidgetNotFound);",
                    "WidgetQueue queue"),
            service)

        self.assertEqual({"404": ["WidgetMessages.WidgetNotFound"]}, catalog["Widget_Update"])

    def test_given_a_password_hash_reached_through_a_service_when_derived_then_the_gates_503_is_listed(self):
        service = {
            "src/Application/Sample.Command/Services/WidgetSecret.cs": textwrap.dedent("""\
                public static class WidgetSecret
                {
                    public static Task<bool> MatchesAsync(string text) =>
                        PasswordHashGate.Shared.TextMatchesAsync(text, "hash", "salt");
                }
                """),
        }

        catalog = self.derive(handler("await WidgetSecret.MatchesAsync(command.Name);"), service)

        self.assertEqual({"503": [error_responses.PASSWORD_HASH]}, catalog["Widget_Update"])

    def test_given_a_persistence_interface_reached_through_a_service_when_derived_then_the_deadlocks_503_is_listed(self):
        extra = {
            "src/Domain/ArturRios.Heimdall.Domain/Persistence/IWidgetLocks.cs": textwrap.dedent("""\
                public interface IWidgetLocks
                {
                    Task LockAsync(long widgetId);
                }
                """),
            "src/Application/Sample.Command/Services/WidgetGuard.cs": textwrap.dedent("""\
                public sealed class WidgetGuard(IWidgetLocks locks)
                {
                    public Task HoldAsync(long widgetId) => locks.LockAsync(widgetId);
                }
                """),
        }

        catalog = self.derive(
            handler("await guard.HoldAsync(1);\nreturn output.WithError(WidgetMessages.WidgetNotFound);",
                    "WidgetGuard guard"),
            extra)

        self.assertEqual(
            {"404": ["WidgetMessages.WidgetNotFound"], "503": [error_responses.DATA_STORE, error_responses.DEADLOCK]},
            catalog["Widget_Update"])

    def test_given_a_persistence_class_reached_through_an_interface_of_the_application_when_derived_then_the_deadlocks_503_is_listed(self):
        extra = {
            "src/Application/Sample.Command/Billing/IWidgetLedger.cs":
                "public interface IWidgetLedger\n{\n    Task RecordAsync(long widgetId);\n}\n",
            "src/Infrastructure/ArturRios.Heimdall.Data/Persistence/WidgetLedger.cs": textwrap.dedent("""\
                public sealed class WidgetLedger(AppDbContext context) : IWidgetLedger
                {
                    public Task RecordAsync(long widgetId) => context.SaveChangesAsync();
                }
                """),
        }

        catalog = self.derive(handler("await ledger.RecordAsync(1);", "IWidgetLedger ledger"), extra)

        self.assertEqual({"503": [error_responses.DATA_STORE, error_responses.DEADLOCK]}, catalog["Widget_Update"])

    def test_given_a_persistence_record_and_no_interface_when_derived_then_no_deadlock_is_listed(self):
        extra = {
            "src/Domain/ArturRios.Heimdall.Domain/Persistence/IWidgetLocks.cs":
                "public sealed record WidgetOutcome(bool Written);\n\npublic interface IWidgetLocks;\n",
        }

        catalog = self.derive(
            handler("var outcome = new WidgetOutcome(true);\nreturn output.WithError(WidgetMessages.WidgetNotFound);"),
            extra)

        self.assertEqual({"404": ["WidgetMessages.WidgetNotFound"]}, catalog["Widget_Update"])

    # A handler that reaches everything the pipeline answers 503 for when it is thrown: a repository, a lock
    # statement of the persistence layer's own and the password-hash gate, all inside the one catch.
    THROWING = {
        "src/Domain/ArturRios.Heimdall.Domain/Persistence/IWidgetLocks.cs":
            "public interface IWidgetLocks\n{\n    Task LockAsync(long widgetId);\n}\n",
    }
    THROWING_PARAMETERS = "IAsyncReadOnlyRepository<Widget, long> widgetReader, IWidgetLocks locks"
    THROWING_BODY = """\
        try
        {
            await locks.LockAsync(1);
            await widgetReader.Query().AnyAsync();
            await PasswordHashGate.Shared.TextMatchesAsync(command.Name, "hash", "salt");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The widget was not updated");
        }
        """

    def test_given_a_handler_that_throws_to_the_pipeline_when_derived_then_each_503_of_a_thrown_failure_is_listed(self):
        catalog = self.derive(handler(self.THROWING_BODY, self.THROWING_PARAMETERS), self.THROWING)

        self.assertEqual(
            {"503": [error_responses.DATA_STORE, error_responses.DEADLOCK, error_responses.PASSWORD_HASH]},
            catalog["Widget_Update"])

    def test_given_a_handler_that_contains_its_failures_when_derived_then_no_503_of_a_thrown_failure_is_listed(self):
        catalog = self.derive(
            handler(self.THROWING_BODY, self.THROWING_PARAMETERS, "[ContainsItsFailures]\n"), self.THROWING)

        self.assertNotIn("Widget_Update", catalog)

    def test_given_a_handler_that_contains_its_failures_when_derived_then_the_errors_it_returns_are_still_listed(self):
        body = self.THROWING_BODY + """\
            if (command.Id == default) return output.WithError(WidgetMessages.WidgetNotFound);
            var update = await widgetWriter.UpdateAsync(widget);
            if (!update.Success) return output.WithErrors(update.Errors);
            """

        catalog = self.derive(
            handler(body, self.THROWING_PARAMETERS + ", IAsyncRepository<Widget, long> widgetWriter",
                    "[ContainsItsFailures]\n"),
            self.THROWING)

        self.assertEqual(
            {
                "404": ["WidgetMessages.WidgetNotFound"],
                "409": [
                    "RelationalErrors.ConcurrencyMessage",
                    "RelationalErrors.IntegrityViolationMessage",
                    "RelationalErrors.UniqueViolationMessage",
                ],
                "503": ["RelationalErrors.TransientMessage"],
            },
            catalog["Widget_Update"])

    def test_given_the_marker_named_only_in_a_comment_when_derived_then_the_503_of_a_thrown_failure_is_listed(self):
        catalog = self.derive(
            handler(self.THROWING_BODY, self.THROWING_PARAMETERS, "// [ContainsItsFailures] was considered.\n"),
            self.THROWING)

        self.assertEqual(
            {"503": [error_responses.DATA_STORE, error_responses.DEADLOCK, error_responses.PASSWORD_HASH]},
            catalog["Widget_Update"])

    def test_given_the_marker_on_a_service_the_handler_reaches_when_derived_then_the_503_of_a_thrown_failure_is_listed(self):
        service = {
            "src/Application/Sample.Command/Services/WidgetCheck.cs": textwrap.dedent("""\
                [ContainsItsFailures]
                public sealed class WidgetCheck(IAsyncReadOnlyRepository<Widget, long> widgetReader)
                {
                    public async Task<bool> ExistsAsync()
                    {
                        try
                        {
                            return await widgetReader.Query().AnyAsync();
                        }
                        catch (Exception)
                        {
                            return false;
                        }
                    }
                }
                """),
        }

        catalog = self.derive(handler("await widgetCheck.ExistsAsync();", "WidgetCheck widgetCheck"), service)

        self.assertEqual({"503": [error_responses.DATA_STORE]}, catalog["Widget_Update"])

    def test_given_the_marker_on_a_handler_that_catches_nothing_when_derived_then_it_is_refused(self):
        with self.assertRaises(SystemExit) as refused:
            self.derive(handler(
                "await widgetReader.Query().AnyAsync();", "IAsyncReadOnlyRepository<Widget, long> widgetReader",
                "[ContainsItsFailures]\n"))

        self.assertIn("UpdateWidgetCommandHandler.cs", str(refused.exception))
        self.assertIn("ContainsItsFailures", str(refused.exception))

    def test_given_the_repository_when_derived_then_the_committed_catalog_is_current(self):
        self.assertEqual(
            error_responses.render(error_responses.derive()),
            error_responses.CATALOG.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
