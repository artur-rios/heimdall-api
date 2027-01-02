# Contributing

This repository lives at <https://git.techcraftsmen.net/artur-rios/heimdall-api>. The GitHub repository is a read-only mirror of it.

## Prerequisites

- **.NET 10 SDK**
- **PostgreSQL** (the API's relational database; functional tests spin up their own via Testcontainers)
- **Docker** (functional tests start their PostgreSQL container through it)
- **Python 3** (the migration menu, the OpenAPI generator, the flake hunter and the other helpers under `scripts/`)
- The pinned EF Core CLI tool — restore it once after cloning:

  ```bash
  dotnet tool restore
  ```

To run the API locally, configure it first as described under
[Configure](./README.md#configure) in the README.

## Project structure

```
api-client/                                     Ready-to-send requests for every endpoint
  http/                                         JetBrains HTTP Client (.http) files
  bruno/                                        Bruno collection
docs/                                           Requirements and the generated OpenAPI document — the site is in heimdall-docs
  requirements/                                 Vision, requirements, use cases, tech stack, data protection, testing
  openapi/                                      Generated OpenAPI document, published by heimdall-docs
scripts/                                        Tooling (EF Core migrations, coverage, OpenAPI)
  sql/                                          The database roles: setup, switch-over and check (psql)
tools/ArturRios.Heimdall.OpenApiGen/            Writes docs/openapi/heimdall.json (not in the solution)
src/
  Domain/ArturRios.Heimdall.Domain/      Domain entities & enums
  Application/
    ArturRios.Heimdall.Command/          Command (write) handlers — CQRS
    ArturRios.Heimdall.Query/            Query (read) handlers — CQRS
    ArturRios.Heimdall.Shared/           Shared messages/contracts
  Infrastructure/ArturRios.Heimdall.Data/ EF Core DbContext, entity maps, migrations, seeding
  Presentation/ArturRios.Heimdall.WebApi/ ASP.NET Core Web API (entry point)
  ArturRios.Heimdall.sln
tests/                                          Test projects mirroring src/ (unit + functional)
README.md
LICENSE
```

## Build

```bash
dotnet build src/ArturRios.Heimdall.sln
```

## Format

CI (`ci/test.sh`) fails when the code does not match `.editorconfig`. Check it before you push, and drop
`--verify-no-changes` to apply the fixes:

```bash
dotnet format src/ArturRios.Heimdall.sln --verify-no-changes --exclude-diagnostics CS8618
```

CS8618 is left out because `dotnet format` does not run EF Core's suppressor for uninitialized `DbSet` properties, so
it reports `AppDbContext`'s, which the build does not.

Commits that only reformat are listed in `.git-blame-ignore-revs`. Run this once so `git blame` skips them:

```bash
git config blame.ignoreRevsFile .git-blame-ignore-revs
```

## Test

Run the whole suite:

```bash
dotnet test src/ArturRios.Heimdall.sln
```

Run one kind at a time — unit tests are isolated; functional tests run end-to-end against a real
PostgreSQL database provisioned by Testcontainers:

```bash
dotnet test src/ArturRios.Heimdall.sln --filter "Category=Unit"
```

```bash
dotnet test src/ArturRios.Heimdall.sln --filter "Category=Functional"
```

CI (`ci/test.sh`) runs every test in one pass, each test project in a process of its own and all of them side by
side, with `ArturRios.Heimdall.WebApi.Tests` split into three processes by class name. It fails first if any test
carries neither category, since neither filter above would run it: use the `[UnitFact]` / `[FunctionalFact]` family
of attributes on every test.

Every run writes a `.trx` under each project's `TestResults/` (git-ignored), so a failure is always
recorded by name rather than only as a console count. To chase a test that fails only occasionally,
repeat the run and let the harness collect the names:

```bash
python scripts/flake_hunt.py --runs 25
```

See the [Testing Specification Document](./docs/requirements/Testing%20Specification%20Document.md) for
the full testing standard.

### Coverage

Run the tests, collect coverage and build the HTML report in one step:

```bash
python scripts/coverage.py
```

The report is written to `docs/coverage-report` (git-ignored), and the run fails when merged line coverage
drops below the floor the
[Testing Specification Document](./docs/requirements/Testing%20Specification%20Document.md#21-the-coverage-floor)
sets; the report is written either way, since it is how you find what lost coverage. `--report-only` builds the
HTML from coverage files already on disk without running any tests, which is what CI does after its own two test
steps. `--no-threshold` generates without enforcing the floor.

Add `--clean` to delete every `bin/` and `obj/` first. `dotnet build` only overwrites the files it produces, so
assemblies from a previous project name survive in the output directories, and coverlet instruments whatever it
finds there — which is how the report once ended up a third full of `ArturRios.IdentityManager.*` classes that no
longer existed. `dotnet clean` does not remove them; `--clean` does. The script also empties
`docs/coverage-report` before writing, since ReportGenerator does not remove pages whose class has disappeared.

```bash
python scripts/coverage.py --clean
```

If `REPORTGENERATOR_LICENSE` is set, the script passes it to ReportGenerator and the PRO version generates the
report; the key is never echoed. CI reads it from the Jenkins credential `reportgenerator-license`. Unset — as on a
build of a `renovate/*` branch, which binds no credential — generation still succeeds with the free version.

The published report is not committed. Jenkins's `test` check writes it to `docs/coverage-report` and archives it,
and heimdall-docs publishes that report, so a change under `src/` moves the published numbers once it reaches
`main`. The report itself is the only statement of the current numbers; figures quoted in prose go stale.

## Migrations

The schema is managed with **EF Core migrations, applied explicitly** — the API process never
migrates, and refuses to start when migrations are pending. (The container image applies pending
ones itself before starting the API unless `HEIMDALL_RUN_MIGRATIONS` is set to something other than
`true`; see the operations guide.) Use the interactive migration menu to **list, create (generate),
or apply** migrations:

```bash
python scripts/migrations.py
```

It asks which environment file to load (for the connection string: the schema owner's
`HEIMDALL_MIGRATIONS_CONNECTIONSTRING` when the file sets it, `HEIMDALL_DATA_CONNECTIONSTRING`
otherwise), then offers the migration actions. Creating a migration prompts for its name and adds it
to `src/Infrastructure/ArturRios.Heimdall.Data/Migrations`. Requires `dotnet tool restore` (above)
to have been run once.

**Migrations on large tables.** `audit_log` only grows and `person` is read by every login, so a
migration that locks one of them stalls the API. For an index on a table that may be big, use
`CREATE INDEX CONCURRENTLY IF NOT EXISTS` through `migrationBuilder.Sql(..., suppressTransaction: true)`
and `DROP INDEX CONCURRENTLY IF EXISTS` in `Down`; copy `20261021183451_AddPersonLowerEmailIndex`. Add a
column nullable, or `NOT NULL` with a constant default; never `NOT NULL` without one. Backfill in bounded
batches rather than one `UPDATE`, and remember that the public-id triggers on `person`, `google_user`,
`scope` and the other tables fire for every updated row. Give the migration a `<remarks>` saying which of
this it relies on. The operator's side of it, and `HEIMDALL_RUN_MIGRATIONS`, is in the
[operations guide](https://docs.artur-rios.tech/heimdall-docs/docs/api/operations/#migrating-big-tables).

A migration grants nothing. The API runs as a login that owns nothing (NFR-29), and the default
privileges `scripts/sql/runtime-grants.sql` sets give it rows on every table the owner creates. A new
table the API must not write freely — append-only, like `audit_log` — gets its revoke there, beside
`audit_log`'s. The functional suite runs the API as that login, so a privilege the grants lack fails
it.

## OpenAPI document

The API explorer renders `docs/openapi/heimdall.json`, which is generated and committed. Regenerate
it after changing anything it describes:

```bash
python scripts/openapi.py
```

The `test` check ([`ci/test.sh`](./ci/test.sh)) runs `python scripts/openapi.py --check`, which fails the
build if it is out of date —
otherwise a controller change would keep being published with the old document, since heimdall-docs
publishes the committed file and nothing else regenerates it.

The script first rewrites `src/Presentation/ArturRios.Heimdall.WebApi/Documentation/error-responses.json`:
the error statuses each handler can answer, which `scripts/error_responses.py` reads from the source
(the messages a handler and the code it reaches fail with, looked up in the status map its action
passes). The Web API embeds that file and documents each operation's error responses from it, so a
change to a handler, a validator or a status map changes the file too: commit it with the document.

A handler that writes through a repository, itself or through a service, is listed with the repository's own
failures (`409`, `503`) when it returns a collection of errors (`WithErrors(...)`) other than its validator's
failures, whatever holds the collection: a result's `Errors`, or the collection a service hands back. A handler
that logs a write's errors and returns none of them is listed with none.

The script also lists the `503` the pipeline answers when a handler's code throws a temporary database
failure or meets a saturated password-hash gate, wherever the code reaches either. A handler that
catches whatever its work throws, and answers as if nothing had been thrown, says so with
`[ContainsItsFailures]` on its class, and is listed with none of those. The script takes the handler's
word for it, so `OpenApiResponseContractTests` lists each handler that carries the attribute with the
tests that hold it to it through HTTP.

## Documentation

The documentation site lives in heimdall-docs, at <https://git.techcraftsmen.net/artur-rios/heimdall-docs> (its GitHub
repository is a read-only mirror, like this one's), and is published at <https://docs.artur-rios.tech/heimdall-docs/>.
Its pages are changed there, with a pull request to that repository; this repository holds no site source.

What reaches the site from here is a set of copies, taken on each push to `main`: `docs/requirements`, the committed
`docs/openapi/heimdall.json`, and the coverage report the `test` check archives. Edit those at their source in this
repository, never in heimdall-docs. The changelog and this file are not site pages: the site links to them as files in
the repository. Build, test and release material belongs in this file; the site keeps the usage, reference and
architecture pages.

## Branching model

```
feature/<name> ─┐
fix/<name> ─────┴─▶ develop ──▶ release/x.y.z ──▶ main  (tag vx.y.z)
```

| Branch | Cut from | Merges into | How |
|---|---|---|---|
| `feature/<name>`, `fix/<name>` | `develop` | `develop` | Pull request, squash or merge. The branch is deleted on merge. |
| `release/x.y.z` | `develop` | `main` | Pull request. **Never merged by hand** — see below. |
| `develop`, `main` | — | — | Protected: no direct pushes, no force pushes, no deletion. |

Names are lowercase: letters, digits, `.`, `_` and `-`. A `release/` branch is a snapshot of
`develop` and carries no commits of its own: a fix for a release lands on `develop` through a
`fix/` branch and a new release branch is cut.

The `branch-policy` check checks all of this on every pull request and is a required check
on `develop` and `main`.

Each use case ships on its own `feature/` branch, issue and pull request into `develop` — see the
[Development Workflow Document](./docs/requirements/Development%20Workflow%20Document.md) for the
issue status and testing gate it follows.

## Commits and the changelog

Commit messages follow [Conventional Commits](https://www.conventionalcommits.org/) with a lowercase subject, e.g.
`feat: let a data subject export their own data` or `fix: give a login attempt one deadline instead of two`.

Record every change an API client or operator would notice under `## [Unreleased]` in
[CHANGELOG.md](./CHANGELOG.md), in the same pull request that makes it.

## Versioning

The API follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html). Its public surface is everything an
API client or an operator depends on: the HTTP contract (routes, request and response bodies, status codes and
messages, the claims in the tokens it issues, the roles that may call each endpoint), the configuration a
deployment supplies, and the database the deployment keeps between releases.

- **Major** — a release an existing client or deployment cannot take without changing something. An endpoint,
  field or claim is removed or renamed, a response changes shape or status, a request that used to be accepted is
  refused; an environment variable is renamed, removed or becomes required, or a default changes in a way a
  running deployment would notice; a migration needs manual work before or after it is applied, or discards data.
  Its entry in [CHANGELOG.md](./CHANGELOG.md) carries an `### Upgrading from <X>.x to <Y>.0` section saying what to
  change.
- **Minor** — backwards-compatible additions: a new endpoint, an optional request field, a new response field
  (clients must ignore fields they do not know), a new optional setting whose default keeps the previous
  behaviour, a migration that only adds to the schema.
- **Patch** — fixes that change no contract: a defect, a performance or security fix, a dependency update,
  documentation.

The version is stored in the source as `<Version>` in `Directory.Build.shared.props`, which is what
`GET /api/about` reports, and it is bumped with the CHANGELOG release heading (see Releasing). It is also the name
of the release branch: `release/1.4.0` is deployed as the image tag `1.4.0-<short commit>`, which is what the yggdrasil console shows, and when it reaches production Jenkins
tags the merge `v1.4.0` and creates the GitHub release of that name. The `branch-policy` check refuses a release
branch whose version already has a tag. The `v1` in the OpenAPI document and its URL (`/swagger/v1/swagger.json`)
is the document's name, not the release version, and does not change with it.

## Releasing

Four environments, described in
[Environments and deployment](https://docs.artur-rios.tech/heimdall-docs/docs/installation/environments-and-deployment/):
`local` is the developer's own Docker Desktop, deployed by hand; `development`, `homologation` and
`production` share one VPS and are deployed by Jenkins.

| Event | Deploys to |
|---|---|
| Push to `develop` (every merged pull request) | **development** — left stopped if it was stopped |
| Push of a `release/x.y.z` branch | **homologation** — likewise |
| Pull request `release/x.y.z → main` with every check green | **production**, then merge and tag |

Development and homologation are **on demand**: they run only while somebody uses them, and a deploy
does not start a stopped one. To try a merge or a release candidate, turn the environment on, on
the VPS — `scripts/ygg.sh env start development` (or `homologation`) — and off again with
`scripts/ygg.sh env stop <environment>` when done. It is then at `https://heimdall-api-dev.example.com`
(`-hml` for homologation), `example.com` standing for the real domain.

Before cutting the release, finalize [CHANGELOG.md](./CHANGELOG.md) on `develop` through a normal `feature/` or
`fix/` pull request, since the release branch can carry no commits of its own: rename `## [Unreleased]` to
`## [1.4.0] - <yyyy-mm-dd>` above a fresh, empty `## [Unreleased]`, and update the compare links at the bottom.
In the same pull request set `<Version>1.4.0</Version>` in `Directory.Build.shared.props`: `ApiVersionTests` fails
when the assembly version and the newest CHANGELOG release differ.

1. `git switch develop && git pull && git switch -c release/1.4.0 && git push -u origin release/1.4.0`
   — Jenkins deploys the branch to **homologation**. Start homologation to check the release there
   before step 2.
2. Open a pull request `release/1.4.0 → main`.
3. When every GitHub check on the pull request passes, Jenkins deploys to **production**. On
   success it sets the `deploy/production` status, merges the pull request with a merge commit,
   creates the tag and GitHub release `v1.4.0`, and deletes the release branch.
4. If the production deploy fails, Jenkins rolls back to the previous image and the pull request
   stays open. Fix on `develop`, then cut a new release.

The GitHub release's notes are generated from the pull requests merged since the previous tag;
CHANGELOG.md is the curated record.

Follow a release in the **yggdrasil console** (`https://yggdrasil.<domain>`, or the Android app).
The system card shows each environment — development, homologation, production — with this
application's version, commit, deploy time and health in it; a stopped on-demand environment shows
as *Stopped*, not as a problem.

The repository owner can bypass these rules. That is for emergencies, not for routine work.

## Where this is deployed from

Deployment is managed by [yggdrasil](https://github.com/artur-rios/yggdrasil). This repository is
the application `heimdall-api` in its `catalog.yaml`, which is what gives it:
- its Jenkins deploy job, and its place in each of the catalog's environments (`local`,
  `development`, `homologation`, `production`)
- its GitHub rulesets and required checks (the catalog's `checks`)
- its Prometheus scraping
- its place in the console

If a required check is renamed or added here, update the catalog entry, then run
`python github/rulesets.py heimdall-api` in yggdrasil.

The VPS environments' env files live on the VPS at `/etc/yggdrasil/<environment>/heimdall-api.env`,
filled in from `docker/<environment>.env.example`. A variable added to the API needs adding to the
templates here and, where its value is not the default, to those files.
