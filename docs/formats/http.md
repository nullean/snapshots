# HTTP

```csharp
using Nullean.Snapshots.Http;
using Nullean.Snapshots.TUnit;

public class ShopApi(ShopFactory factory)       // your usual setup: a WebApplicationFactory, a fixture
{
    [Test]
    [HttpFiles("http")]                          // a test case per http/**/*.http
    public Task Run(SnapshotFile file) =>
        HttpFileTest.RunAsync(file, new() { Client = factory.CreateClient() });
}
```

Each `.http` file is its own test case, named after its file: `Run(orders)`, `Run(admin/users)`. The file is the one
Visual Studio, Rider and VS Code's REST Client already run, parsed and run by
[Nullean.HttpFileParser](https://github.com/nullean/snapshots/tree/main/src/Nullean.HttpFileParser):

```text
# http/orders.http
### login
POST {{host}}/api/login
Content-Type: application/json

{"user": "ada", "password": "{{$secret ShopPassword}}"}

###
GET {{host}}/api/orders
Authorization: Bearer {{login.response.body.$.token}}
```

Every request runs in order, so a later request can use an earlier response. An error status such as 404 or 500 is
a response like any other and is recorded, not a failure.

| Package | |
|---|---|
| `Nullean.Snapshots.Http` | the format, `HttpSnapshot.RenderAsync`, `HttpFileSnapshot.RunAsync` |
| `Nullean.Snapshots.Http.Assertions` | `MatchHttpSnapshot`, `MatchHttpFileSnapshot` and `HttpFileTest` for AwesomeAssertions |

## The format

Responses are stored as `.verified.responses`, one section per request:

```text
## login: POST {{host}}/api/login
status: 200 OK
content-type: application/json; charset=utf-8

{
  "token": "abc"
}

## GET {{host}}/api/orders
status: 404 Not Found
```

- A section is headed by the request **as written**, its variables unresolved, so neither a host nor a secret appears
  and the heading survives a change of host. A named request leads with its name.
- `status:` is the code and the reason phrase.
- Then the chosen headers, lower case, sorted by name, several values joined with `, `: `content-type` and `location`
  unless you choose more (see [options](#options)). `authorization`, `cookie`, `set-cookie` and `proxy-authorization`
  are never written, even when chosen.
- Then a blank line and the body, decoded:
  - JSON (`application/json` or any `+json` type) pretty-printed and compared as a tree: keys in any order, numbers by
    value. Invalid JSON is written as text.
  - A server-sent event stream (`text/event-stream`, what an MCP server answers with) as `events:` and one block per event, a blank line
    between them: `event:`, `id:` and `retry:` lines, then `data:` with its JSON pretty-printed on the lines after it (compared as a tree, so a
    changed field is `body[0].data.result.n`, and `IgnorePaths` and `body $[*].data...` rules reach it) or text after `data:` when it is not JSON,
    such as `[DONE]`. A stream with a comment line, a repeated field, empty data or several lines of data that is not JSON is quoted as text, below.
    A [shape](#shapes-properties-without-values) of a stream is `text: text/event-stream`.
  - Any other text (`text/*`, XML, JavaScript, form posts, anything with a charset) with `> ` before every line, so a
    body can never start a section.
  - Anything else as `binary: 2048 bytes, image/png`.

Sections are compared as trees, so an inserted request is one difference, and a changed field names its path:

```text
HTTP did not match snapshot: tests/Shop.Tests/.snapshots/http/orders.verified.responses
1 difference(s):
$[0].body.token   expected "abc"   actual "xyz"   (verified.responses:6:12)
```

followed by a line diff. Header order never matters.

## One response

`MatchHttpSnapshot` snapshots a single `HttpResponseMessage`, keyed by the test like any snapshot:

```csharp
using var response = await client.GetAsync("/api/orders/3");

await response.Should().MatchHttpSnapshot();
```

The section is headed by the request's method, path and query (`## GET /api/orders/3`), or `## response` for a
response with no request. `HttpSnapshot.RenderAsync(response)` gives the text without asserting.

## `.http` files

The snapshot belongs to the **file**, not the test: `http/orders.http` is compared with
`.snapshots/http/orders.verified.responses`, so a test and [`snap http run`](../workflow/snap.md#http-files) share it.

```csharp
var transcript = await HttpFileSnapshot.RunAsync("http/orders.http", new() { Client = client });
transcript.Should().MatchHttpFileSnapshot();
```

`HttpFileTest.RunAsync(file, options)` does both, and `[HttpFiles(folder)]` (Nullean.Snapshots.TUnit) yields a test
case per file, `http` by default. A folder that needs other setup gets its own class with a more specific folder, as
with [journeys](browser.md#setup-per-folder).

## Volatile values

`HttpFileTest.RunAsync`, `MatchHttpFileSnapshot` and `MatchHttpSnapshot` take the same `SnapshotOptions` as every other assertion (scrubbers are text and
run on the whole transcript) and a `TreeDiffOptions` for the trees. The paths are rooted at the sections of the file, so a score in every hit of every
response is `$[*].body.hits[*].score`:

```csharp
await HttpFileTest.RunAsync(
	file,
	new() { Client = client },
	diff: new TreeDiffOptions { IgnorePaths = ["$[*].body.hits[*].score"] }
);
```

A value that is ignored must still be present and of the same kind; use [shape mode](#shapes-properties-without-values) to compare only the structure.

A URL starting with `/` resolves against the client's `BaseAddress`, so one file runs in memory against a
`WebApplicationFactory` client and against a real host through `{{host}}`. Give `host` an empty value in the
environment the test uses and both give the same verified file.

A request that cannot be resolved, sent or read stops the run. The assertion fails, naming the request first, and the
received file holds the responses before it:

```text
Request stopped at http/orders.http:9: GET {{host}}/api/orders
Connection refused (localhost:5000)
```

## Expectations

A comment before a request can state what its response must be. The runner checks each one after the response and
stops the run at the first that does not hold (unless the request [continues on failure](#continue-after-a-failure)), in either [transcript mode](#a-live-service-and-variants):

```text
# @expect status 200
# @expect header content-type ~ json
# @expect json $.result.tools[*].name contains "search_docs"
POST {{host}}/docs/_mcp
Content-Type: application/json

{"jsonrpc": "2.0", "id": 1, "method": "tools/list"}
```

| Directive | Holds when |
|---|---|
| `@expect status 200` | the status code is 200; `2xx` accepts any code of that class |
| `@expect header content-type ~ json` | one value of the header contains the text, ignoring case |
| `@expect json $.user.name equals ada` | the JSONPath selects values and every one equals the text |
| `@expect json $.user.roles[*] contains admin` | one selected value contains the text; an array contains an element equal to it |

| `@expect status not 5xx` | the status code is not that code or class |
| `@expect header server not ~ nginx` | no value of the header contains the text (a missing header holds) |
| `@expect json $.error.stack not contains "at System."` | no selected value contains the text; `not equals` and `not matches` likewise. A path that selects nothing holds |
| `@expect json $.items[*].host matches "^api\."` | one selected value matches the regular expression |
| `@expect body not contains "Exception"` | the body, as text, does not contain it; `body contains`, `body matches` and `body not matches` likewise |
| `@expect transport refused` | the connection is refused or reset, or the TLS handshake fails; any response fails it |

| `@expect-if status 401 then header www-authenticate ~ bearer` | the response does not meet the condition, or it meets it and the expectation holds too |

A value is the rest of the line, or a JSON string (`"two words"`) when it has leading spaces or quotes. A JSONPath may
use `[*]` and `.*` to select every element or property value. A failure names the request, the directive's line and what
the response had; the response itself stays in the transcript:

```text
Request stopped at http/tools.http:2: POST {{host}}/docs/_mcp
@expect json $.result.tools[*].name contains "search_docs" failed: $.result.tools[*].name selected "ask_docs", "find_docs"
```

### An expectation that depends on the response

`@expect-if <condition> then <expectation>` is for what must be true only of some responses, such as "a 401 must say how to
authenticate", which a plain `@expect` cannot state without failing the other responses of an `@each` matrix or a
request whose status varies:

```text
# @expect-if status 401 then header www-authenticate ~ bearer
# @expect-if status 2xx then json $.items[*].id matches "^[0-9]+$"
GET {{host}}/api/orders
```

Both halves are written as an `@expect` argument (`status`, `header`, `json` and `body`, each with `not`). When the
condition does not hold of the response, the directive passes and the expectation is not looked at; a response that meets
the condition and not the expectation fails, naming both:

```text
@expect-if status 401 then header www-authenticate ~ bearer failed: the condition 'status 401' holds, but the response had no www-authenticate header
```

The split is at the first `then` that is a word of its own outside a JSON string, so quote a condition value that
contains the word (`body contains "first then second" then status 200`). `transport refused` cannot be either half, since
a refused request has no response to test. An `@expect-if` counts as an `@expect` for `@known-fault`, `@continue-on-failure`
and `@each`.

`transport refused` stands alone on its request, and a refused request has no response, so it has no section in the
transcript. Plaintext HTTP on a TLS-only port, or a TLS version the server must not speak, are what it is for. A name that
does not resolve and a timeout are not refusals: they still fail the run.

### Known faults

`# @known-fault` marks a request whose `@expect` is true of the service but does not hold yet, because of a fault that is
filed and not fixed:

```text
# @known-fault https://github.com/org/repo/issues/12
# @expect body not contains "at System."
GET {{host}}/api/orders/oops
```

The request is sent and its response is in the transcript like any other. While an `@expect` of it does not hold, the run
goes on and the fault is reported (`HttpTranscript.KnownFaults`, a `known fault` line in `snap http run`). When every
`@expect` holds, the run fails at the marker with `@known-fault <issue> is now wrong: every @expect of this request
holds. Remove the marker`, so a fix ships as a red run and not as a marker that stays for ever. The marker needs the issue
as text and at least one `@expect`.

On an `@each` request the marker applies to every case, and each case is judged on its own: a case that misses its `@expect`
is a known fault labelled with the case (`[tool=a]`), and a case whose `@expect` lines all hold fails the run with the
marker named wrong for that case. Split a matrix whose cases are not all faulty into two requests.

## Generated cases

One template can stand for many requests. `# @each` before a request binds a variable to each value in turn and sends
the request once per value; several lines make a matrix (every combination, the last line varying fastest):

```text
# @each tool in "search_docs", "find_docs", "ask_docs"
# @each limit in 0, 1, -1, 99999
POST {{host}}/docs/_mcp
Content-Type: application/json

{"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": "{{tool}}", "arguments": {"limit": {{limit}}}}}
```

Values are comma separated: a bare word, or a JSON string (`"two words, a comma"`, `""` for empty). A data file holds
the cases when there are many, or several variables vary together: a JSON array whose items are objects (keys named
after the variables) or arrays (by position). Numbers, booleans and objects are written into the request as their
JSON text, so a case can carry a whole body fragment. The path is relative to the `.http` file:

```text
# @each tool, arguments in file ./tool-cases.json
POST {{host}}/docs/_mcp
```

```json
[
  { "tool": "search_docs", "arguments": { "query": "" }, "$case": "empty query" },
  { "tool": "search_docs", "arguments": { "query": "a" } }
]
```

Every case is a section of the transcript, headed by the request as written and a label, so a regression in case 37 is
that section's diff and nothing else changes:

```text
## POST {{host}}/docs/_mcp [tool=search_docs, limit=-1]
```

The label is the case's `name=value` pairs (a value is cut to 40 characters, newlines become spaces), or the row's
`$case` when it has one. The same data gives the same labels in the same order, so the verified file stays put; give
rows a `$case` when their values are long or may be reordered. Two cases with one label are told apart by `#2`, `#3`.
A case variable beats a variable of the same name from the file, the environment or `Variables`: otherwise every case
would send the same request. `$randomInt` and `$guid` inside a case come from `Random`, so a seeded run repeats.

A case that fails (an unmet `@expect`, a refused connection, an oracle reason) stops the run at that case, as any request does,
unless the request has `# @continue-on-failure`: then every failing case is reported with its label and the other cases still run.

### An oracle for cases with no pinned value

Fuzz-style cases have no single correct response, so the assertion is a property over every response. Set
`Oracle` on the options: it runs after each response (after the request's own `@expect` lines), and returns a short
reason when the response breaks the property, `null` when it holds. With `Transcript = TranscriptMode.Off` there is no
verified file and the oracle is the only assertion; with the default mode the responses are pinned as well.

```csharp
var options = new HttpFileSnapshotOptions
{
	Transcript = TranscriptMode.Off,
	Random = new Random(42),
	Oracle = exchange => exchange.Response.StatusCode >= 500 ? "a server error" : null,
};
```

The failure names the request and the case; the response is already in the transcript:

```text
Request stopped at http/fuzz.http:3: POST {{host}}/docs/_mcp [tool=search_docs, limit=-1]
oracle: a server error
```

## Continue after a failure

A request that is one of several independent checks says so with `# @continue-on-failure`. When it fails (an `@expect`
that does not hold, or a request that cannot be resolved, sent or read) the runner records the failure and sends the
next request instead of stopping. Each such request reports its own result, and the run still fails:

```text
# @continue-on-failure
# @expect status 400
POST {{host}}/rpc

{"jsonrpc": "1.0", "id": 1, "method": "ping"}

###
# @continue-on-failure
# @expect status 400
POST {{host}}/rpc

{"jsonrpc": "2.0", "id": 2, "method": "ping"
```

Without the directive nothing changes: the first failure stops the run. A failed run lists every failure, in file order
(`HttpFileRunResult.Failures`, `HttpTranscript.Failures`); `Failure` is the first. A later request can still read an
earlier response through `{{name.response...}}`, and a reference to a request that failed to answer is a failure of its own.
A read-only run still stops at a refused write.

## Read-only runs

`ReadOnly = true` (`--read-only` on `snap http run`) is for a live service: a request whose method is not GET, HEAD or
OPTIONS is not sent, and the run stops at it. A request that only reads over POST, such as a JSON-RPC call, says so with
`# @readonly` and is sent:

```text
# @readonly
# @expect json $.result.tools[*].name contains search_docs
POST {{host}}/docs/_mcp
```

## Scoping a run to one target

`--read-only` limits what a run does; a scope limits where it sends. A request outside the scope is not sent, and the
run stops at it, before the request leaves the process, so a wrong variable, template or generated case cannot reach
another host, project or index. Every `@each` case is checked on its own, and `@continue-on-failure` does not continue past a refusal.

```sh
snap http run 'http/**/*.http' --env dev \
  --allow staging.shop.test --allow '*.sandbox.shop.test' \
  --write-path '/run1-*/**' --write-field '$.index=run1-*'
```

- `--allow <host>` (repeatable; `Hosts`) restricts every request to those hosts: `shop.test`, `*.shop.test`
  (subdomains, not `shop.test` itself) or `*`. Case-insensitive, port ignored. Without it any host is allowed. A
  redirect is checked like a request, so a redirect to another host is refused instead of followed. In
  `snap http compare` the baseline and target sites are always allowed on top of `--allow`.
- `--write-path <pattern>` (repeatable; `WritePaths`): the path of a write must match one of the patterns. `*` is any
  characters except `/`, `**` is any characters.
- `--write-field <path=pattern>` (repeatable; `WriteFields`): a write must have a JSON body with a value at that
  [JSONPath](#expectations) matching the pattern (`*` is any characters). A write with no JSON body (NDJSON included),
  a body with another shape, or a missing field is refused: a field is never assumed present.

- `--deny-pattern <regex>` (repeatable) is the run-level counterpart on the response side: no response body in the run
  may match it. It is checked after each request's own `@expect` lines, on every request and `@each` case, so
  "never a stack trace, an internal hostname or backend error text" is one flag instead of an assertion on every request.
  A match fails the request as an [oracle](#an-oracle-for-cases-with-no-pinned-value) reason that names the pattern and
  never quotes the body, which is what must not leak. It is a .NET regular expression, not a glob, matched anywhere in the
  body text; an invalid one is a usage error. It is not part of `HttpRunScope` (that is checked before a request is sent);
  in code it is `HttpFileSnapshotOptions.Oracle`.

A write is any method but GET, HEAD and OPTIONS, and a request with `# @readonly` is exempt from the resource checks
(the host list still applies). The checks run on the resolved request, after variables, so they see what would be sent.
In code, `HttpRunScope` goes in `HttpFileRunOptions.Scope` or `HttpFileSnapshotOptions.Scope`, and
`HttpRunScope.Check(method, uri, body)` returns the refusal (or `null`) for anything that builds requests itself.

```text
Request stopped at http/docs.http:4: POST {{host}}/other/_doc
not sent: POST path '/other/_doc' matches none of the allowed write paths (/run1-*/**)
```

## Snapshots with no C# project

Verified files live in `.snapshots/` next to the test project, which `snap http run` finds by walking up from each
`.http` file to the nearest `*.csproj`. A tree of journeys at the repository root has none, so every file would fail with
"no *.csproj in any folder above it". `--project <folder>` (on `snap http run` and `compare` and on `snap journey run` and `compare`, relative to `--root`)
names the folder that holds `.snapshots/` directly, and no project file is needed:

```sh
snap http run 'journeys/**/*.http' --project .
```

Received files go to `obj/snapshots/received` in that folder, and keys start with its name. `snap http load` writes no
snapshots, so it never needs a project.

## Files that apply to some services

Comments before the first request can carry the same `@` directives as a [journey's header](browser.md#journeys-that-apply-to-some-sites):

```text
# @tags mcp smoke
# @requires !env:prod
# @monitor schedule=10 locations=germany,us_east
# @alert pagerduty
# @mutates
@host = https://example.test

### health
GET {{host}}/health
```

| Directive | |
|---|---|
| `@tags <name...>` | names for selecting files: lower case letters, digits, `.`, `_`, `-` |
| `@requires <condition...>` | all must hold for the file to apply: a feature flag, `build-type:<a,b>` or `env:<a,b>`, each optionally with a leading `!`. Something the run does not know is not matched, so a plain condition fails and a negated one holds |
| `@monitor [schedule=<minutes>] [locations=<a,b>]` | the file is exported as a monitor |
| `@alert <channel...>` | where a failing monitor alerts, such as `pagerduty` |
| `@mutates` | the file changes data on the service, so a read-only run skips it |

They belong in the first block, before the first request; one anywhere else is an error with its line. Any other `@`
word (`@note`, `@no-log`) stays a plain comment, as in the other dialects. `HttpFile.Metadata` holds what the header said.

Tell the run what the service is with `Features`, `BuildType` and `Env` on the options, and ask whether a file applies
before running it:

```csharp
var service = new HttpFileSnapshotOptions { Client = client, Env = "edge", ReadOnly = true };

[Test]
[HttpFiles("http")]
public Task Run(SnapshotFile file)
{
    if (HttpFileTest.SkipReason(file, service) is { } why)
        Skip.Test(why);              // TUnit; any framework's skip works
    return HttpFileTest.RunAsync(file, service);
}
```

`[HttpFiles]` also gives each case its `@tags` as TUnit categories, so `--treenode-filter "/*/*/*/*[Category=mcp]"`
selects by tag; see [select journeys by tag](browser.md#select-journeys-by-tag).

`HttpFileTest.Unmet(file, context)` returns the first `@requires` condition the context does not meet, as written
(`@requires !env:prod`), or `null`. `SkipReason` does the same from the options and also skips a `@mutates` file on a
read-only run.

## Secrets and redaction

Values reach a request from `http-client.env.json` (with `$shared`, a selected environment, and the private
`http-client.env.json.user` or `http-client.private.env.json` overrides), `{{$dotenv NAME}}`, `{{$processEnv NAME}}`,
`{{$secret Name}}`, ASP.NET Core user secrets and file variables. Every value from a secret, the process environment,
a `.env` file or a private environment file is replaced by the reference that produced it before anything is
written, including when a server echoes it back in a body or a header:

```text
## POST {{host}}/api/echo
status: 200 OK
content-type: application/json; charset=utf-8
x-echo: {{$secret ApiKey}}

{
  "key": "{{$secret ApiKey}}"
}
```

Secrets a test already has, from configuration or a fixture, come in through `Secrets`:

```csharp
var configuration = factory.Services.GetRequiredService<IConfiguration>();
await HttpFileTest.RunAsync(file, new()
{
    Client = factory.CreateClient(),
    Secrets = name => configuration[name],
});
```

`Secrets` answers `{{$secret Name}}`, is asked before user secrets for an environment entry with the
`AspnetUserSecrets` provider, and is the only source for the other providers. User secrets come from
`UserSecretsId`, else the `[UserSecretsId]` of `SecretsAssembly` (typically the app's assembly), else
`<UserSecretsId>` in the nearest project file above the `.http` file.

### A token from a command

A login that is not an environment variable or a user secret (an OAuth client, `az account get-access-token`,
`gh auth token`) plugs in as a command. `CommandSecretProvider` runs it, takes its standard output as the secret and
keeps that for the lifetime you give it, then runs it again:

```csharp
var token = new CommandSecretProvider("gh", ["auth", "token"], lifetime: TimeSpan.FromMinutes(30));
await HttpFileTest.RunAsync(file, new()
{
    Client = client,
    Secrets = CommandSecretProvider.Lookup(new Dictionary<string, CommandSecretProvider> { ["Token"] = token }, name => configuration[name]),
});
```

`{{$secret Token}}` now gets the token, and it is redacted like any secret. The command runs directly, not through a
shell, and a command that fails, times out or prints nothing fails the run with a message naming the secret and the
exit code; the output is never in it. The same provider's `GetValue()` serves the proxy below.

## A proxy that adds the credentials for an external tool

A tool that only knows an unauthenticated server can be pointed at a protected one through `AuthProxy`
(`Nullean.Snapshots.Http`), a local reverse proxy that sets headers on every request it passes on:

```csharp
using var proxy = AuthProxy.StartBearer(new Uri("https://api.example.com/"), () => token.GetValue());
// point the tool at proxy.Url, for example http://127.0.0.1:53211/
```

`Start` takes any headers (`name` then a function giving the value, read per request, so a renewed token is picked
up). Two things are handled so that every caller does not rediscover them: header names match case-insensitively
(the injected `Authorization` replaces a client's own `authorization`, instead of being sent next to it), and
`Host`, `Accept-Encoding`, `Content-Length`, `Content-Encoding` and `Transfer-Encoding` are not forwarded in either
direction. The proxy asks the upstream for a decoded body and gives the client that body with its own length, so
decompression on one side cannot desync the framing on the other. Bodies are buffered, so it suits API calls, not
streaming. Header values are never logged or written.

## Compression

Bodies are always written decoded. The runner's own client decompresses gzip, deflate and brotli; with a client of
your own that does not, the runner decodes a body still marked `Content-Encoding`, and so does
`HttpSnapshot.RenderAsync`. `content-encoding` is written only when you choose it.

## Redirects

The runner follows redirects itself, so `# @no-redirect` works per request. A client of your own should not follow
them too: create it with `AllowAutoRedirect = false`. A client that follows redirects makes `@no-redirect` ineffective;
this is not detected. `WebApplicationFactory.CreateClient()` follows redirects by default, so pass
`new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }`.

## Options

| `HttpFileSnapshotOptions` | `snap http run` | |
|---|---|---|
| `Client` | | the `HttpClient` to send with; the runner's own when unset |
| `Environment` | `--env` | the environment to select from `http-client.env.json` |
| `Variables` | `--var name=value` | beat file variables and the environment |
| `Headers` | `--header` | headers to write besides `content-type` and `location` |
| `Secrets` | | answers `{{$secret Name}}` and secret providers by name |
| `UserSecretsId`, `SecretsAssembly`, `UserSecretsRoot` | | where user secrets are read |
| `TimeProvider`, `Random` | | the clock and randomness for `$datetime`, `$guid` and the like |
| `Transcript` | `--transcript compare\|off\|shape` | `Off` sends the requests and compares no transcript; `Shape` compares only the properties of JSON bodies; see [a live service](#a-live-service-and-variants) and [shapes](#shapes-properties-without-values) |
| `Variant` | `--variant <name>` | compares with `{file}.{variant}.verified.responses`; see [a live service](#a-live-service-and-variants) |
| `ReadOnly` | `--read-only` | refuses any request that is not GET, HEAD or OPTIONS unless it carries `# @readonly`; see [read-only runs](#read-only-runs) |
| `Scope` | `--allow`, `--write-path`, `--write-field` | refuses a request outside the hosts, write paths and write body fields before it is sent; see [scoping a run](#scoping-a-run-to-one-target) |
| `Oracle` | `--deny-pattern <regex>` | fails a response whose body matches; see [scoping a run](#scoping-a-run-to-one-target) |
| `Features`, `BuildType`, `Env` | | what `# @requires` is judged against; see [files that apply](#files-that-apply-to-some-services) |

`HttpSnapshotOptions.Headers` chooses headers for `MatchHttpSnapshot` and `RenderAsync`; `HttpSnapshotOptions.Shape` writes the
body as its [shape](#shapes-properties-without-values).

## A live service and variants

A live service's responses drift, so a transcript compared with a verified file fails for reasons that are not bugs.
`Transcript = TranscriptMode.Off` sends every request and fails the test on a request that fails (a refused connection,
a timeout, an unresolved variable), without comparing the transcript or needing a verified file. An error status such as
404 is still a response, not a failure.

`Variant = "edge"` compares `http/orders.http` with `.snapshots/http/orders.edge.verified.responses` and leaves
`orders.verified.responses` alone, for responses that legitimately differ per environment or flag set. A variant is
letters, digits, `.`, `-` and `_`.

## Shapes: properties without values

`Transcript = TranscriptMode.Shape` (or `--transcript shape`) writes every JSON body as its shape, so the verified file
says which properties a response has and of what kind, and a changed value never fails it. A property added or dropped,
or one that changed kind, is one difference each.

```
## GET {{host}}/api/orders
status: 200 OK
content-type: application/json; charset=utf-8

{
  "customer": {
    "name": "string",
    "vip": null
  },
  "lines": [
    {
      "note": "string",
      "qty": 1,
      "sku": "string"
    }
  ],
  "open": false,
  "price": 1.0,
  "total": 1
}
```

- Strings become `"string"`, booleans `false`, integers `1`, floats `1.0`; `null` stays `null`. Keys are sorted.
- An array collapses to its distinct shapes: all its objects merge into one with the union of their keys, so the number
  of items never shows. A key that is `null` in one item and something else in another takes the something else.
  Items that disagree about a key's kind (a string in one, an integer in the other) stay separate entries. An empty
  array stays `[]`, so a list that was emptied is a difference.
- A text body is written as `text: {media type}` and a binary body as before. Status and the chosen headers are written as
  usual.
- Only `.http` runs and `HttpSnapshotOptions.Shape` have a shape; a journey rejects `TranscriptMode.Shape`.

## Load

`HttpLoad.RunAsync` offers load to the service a `.http` file calls and returns what happened to every request. It is
the library behind [`snap http load`](../workflow/snap.md#load-over-http-files):

```csharp
var result = await HttpLoad.RunAsync(
	["http/browse.http", "http/search.http"],
	new HttpLoadOptions
	{
		Rps = 20, Concurrency = 8, Duration = TimeSpan.FromSeconds(30),
		Run = new HttpFileSnapshotOptions { Variables = new Dictionary<string, string> { ["host"] = baseUrl } },
	}
);

result.Shed.Should().BeEmpty();
result.Latency.P99.Should().BeLessThan(TimeSpan.FromMilliseconds(500));
result.Failures.Should().BeEmpty();
```

Arrivals are open-loop: one every `1 / Rps` seconds whatever the server is doing, each running one file. An arrival that
finds `Concurrency` runs in flight is recorded in `Shed` and dropped, never queued. `Requests` has one
`HttpLoadRequest` per request sent (arrival, file, request as written, status, elapsed, error), `Latency` holds the
p50/p90/p99/max of their elapsed times, and `Render()` writes the report `snap http load` prints. Each exchange of a
plain run also has an `Elapsed` now (`HttpFileExchange.Elapsed` in `Nullean.HttpFileParser`).

**A load result is not a snapshot.** Timings differ every run, so do not pin `Render()` with `MatchSnapshot`. Assert
thresholds on the result (nothing shed, p99 under a budget, no failures, the statuses you expect in `StatusCounts`), or
keep the report as a build artifact. `HttpLoadOptions.TimeProvider` paces arrivals, so a test of your own harness can
supply a clock it advances.

## CLI

```sh
snap http run 'tests/Shop.Tests/http/**/*.http' --env dev --var host=http://localhost:5000
```

runs the files with the runner's own client and compares each transcript with the verified file, as a test does. It
writes received files for `snap review` and never accepts. `--junit <file>` writes a case per request and per `@each` case, and a
GitHub Actions job gets an annotation on the `.http` file at the line of a failing `@expect`: see
[reporting in CI](../workflow/ci.md#reporting-in-ci), which also covers `snap http compare` and `snap http load`, both of which take `--junit` and
`--github-actions`. See [`snap http run`](../workflow/snap.md#http-files).
`snap http load` is the load runner, [above](#load).
