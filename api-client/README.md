# API client collections

Ready-to-send requests for every endpoint the API exposes, in two formats:

| Directory | Format | Opens in |
| --- | --- | --- |
| [`http/`](http) | JetBrains HTTP Client (`.http`) | Rider, IntelliJ IDEA, and VS Code with the REST Client extension |
| [`bruno/`](bruno) | [Bruno](https://www.usebruno.com) collection | The Bruno app, or `bru run` on the command line |

Both cover every operation — the same set the
[published OpenAPI document](../docs/openapi/heimdall.json) describes — and both are organised by
subject: authentication, scopes, persons, applications, scope permissions, Google Users, health, audit trail,
Heimdall's own settings (system), the waiting list, and customer accounts with their billing.

For what each endpoint means and who may call it, see the
[API reference](https://docs.artur-rios.tech/heimdall-docs/docs/api/reference/). To read the schemas,
see the [API explorer](https://docs.artur-rios.tech/heimdall-docs/docs/api/explorer/), or a running
instance's own Swagger UI at `/swagger` — they publish the same document.

## Before the first request

Run the API locally — see [Getting started](https://docs.artur-rios.tech/heimdall-docs/docs/installation/)
— and note two values from your `.env.local`:

- `HEIMDALL_MASTER_USER_EMAIL` and `HEIMDALL_MASTER_USER_PASSWORD`. The master user is seeded at
  startup and is the only account that exists on a fresh database, so it is the only one that can log
  in before anything else is created.
- The port. `http://localhost:5177` is the `http` launch profile, which the `.http` files default to;
  the `https` profile is `https://localhost:7235`. Bruno's `Local` environment points at
  `http://localhost:8080`, where the local Docker stack publishes the API (`API_PORT` in
  `docker/local.env.example`), and `Local HTTPS` at the `https` profile.

Put the credentials into the environment your client reads — `http/http-client.env.json` or
`bruno/environments/Local.bru` — replacing the `admin@example.com` placeholders.

Both environment files are tracked templates — see [Keeping secrets out of git](#keeping-secrets-out-of-git)
before putting real credentials in them.

## Order on an empty database

Requests that create something store the new id, and the rest of the collection reads those ids. On a
database with nothing in it, four requests have to run in this order before any other will find its
subject:

1. **Login** — stores the token every authenticated request sends.
2. **Create an administrator** — a `ScopeAdmin`, owning nothing yet. Stores `personId`.
3. **Create a scope**, owned by that person. Stores `scopeId`.
4. **Create a User in a scope**, a member of that scope. Stores `scopeUserId`.

Everything else can then be run in any order. The files and folders are ordered by subject rather
than by that sequence, because a scope is what the API is organised around and reading the collection
top to bottom should say so — these are a reference, not a test suite. Running the Bruno collection
end to end with `bru run -r` answers 404 for everything scoped until the four above have been run.

## How the chaining works

Neither collection asks you to copy a GUID by hand.

In the `.http` files, a response handler stores the value:

```
> {% client.global.set("scopeId", response.body.data.id); %}
```

and in Bruno, a post-response script does the same:

```
script:post-response {
  bru.setEnvVar("scopeId", res.body.data.id);
}
```

Both write to a place that takes precedence over the environment file, so the placeholder GUIDs there
are only ever what a variable reads *before* the request that fills it has run.

The one value that is not chained is a token that arrives by email — the password-reset and
email-verification tokens, registration invitation codes, and the waiting list's token. Configure the
logging sender (`EMAIL_DELIVERY=Logging`) and they are written to the API's log rather than sent, which
is where to copy them from locally.

## Running the Bruno collection from the command line

```bash
npx @usebruno/cli run -r --env Local
```

Individual folders work too, which is usually what you want given the ordering above:

```bash
npx @usebruno/cli run Auth --env Local
```

Credentials can be overridden per run rather than edited into the file:

```bash
npx @usebruno/cli run Auth --env Local --env-var adminEmail=you@example.com --env-var adminPassword=secret
```

## Rate limiting

Every anonymous endpoint under `/api/auth` — login, password recovery and reset, email verification,
Google sign-in, two-factor verification, registration, the invitation code check and the
registration-mode lookup — is limited to **10 requests per minute per IP**. The `Auth` folder holds
more anonymous requests than that, so a run of the whole folder answers 429 towards its end, and two
runs in quick succession sooner. It is the limiter working, not a broken request.

The administrator endpoints that create a person with a password (`POST /api/persons`,
`POST /api/scopes/{id}/persons`, `POST /api/scopes/{id}/owners`), invite an existing administrator to own
a scope (`POST /api/scopes/{id}/owners/{personId}`) or send registration invitations
(`POST /api/scopes/{id}/registration-invitations`, `POST /api/system/registration-invitations`) share
another limit: **30 requests per minute per acting person, and 30 per IP**. It counts requests, not the
addresses an invitation request names.

## Keeping secrets out of git

`http/http-client.env.json` and `bruno/environments/*.bru` are tracked templates holding placeholders,
so they must not be edited with real credentials against a shared environment. Both clients support a
private overlay that is gitignored:

- **JetBrains** reads `http/http-client.private.env.json`, which wins over the tracked file per key.
- **Bruno** reads `bruno/.env`, whose values are available as `{{process.env.NAME}}`.

Both are already in the repository's `.gitignore`.
