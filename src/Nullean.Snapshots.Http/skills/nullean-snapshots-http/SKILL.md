---
name: nullean-snapshots-http
description: >-
  Use when C# code needs to snapshot HTTP responses without an assertion library: render an `HttpResponseMessage`
  as text, or run a `.http` file and compare its transcript with a verified file. Nullean.Snapshots.Http gives
  `HttpSnapshot`, `HttpFileSnapshot` and the `.responses` format, with secrets redacted and a shape mode for live
  services.
---

# Nullean.Snapshots.Http

The engine behind HTTP snapshots: rendering, `.http` runs and comparison results. In AwesomeAssertions tests use
`Nullean.Snapshots.Http.Assertions` (`MatchHttpSnapshot`, `HttpFileTest`) on top of it.

## The calls you need

`using Nullean.Snapshots;` and `using Nullean.Snapshots.Http;`

```csharp
var text = await HttpSnapshot.RenderAsync(response, new HttpSnapshotOptions { Headers = ["x-request-id"] });
```

Run a `.http` file and compare it with `.snapshots/http/orders.verified.responses`:

```csharp
var transcript = await HttpFileSnapshot.RunAsync("http/orders.http", new() { Client = client, Environment = "test" });
var result = HttpFileSnapshot.Match(transcript);
if (!result.Passed)
	throw new Exception(result.FailureMessage);
```

A live service: keep only the shape, send no writes, one verified file per environment:

```csharp
var live = new HttpFileSnapshotOptions { Transcript = TranscriptMode.Shape, ReadOnly = true, Variant = "prod", Env = "prod" };
if (HttpFileSnapshot.SkipReason("http/orders.http", live) is null)
	transcript = await HttpFileSnapshot.RunAsync("http/orders.http", live);
```

Many requests from one template, and a property instead of a pinned response (`# @each` is in the `.http` file, see the docs):

```csharp
// http/fuzz.http: "# @each limit in 0, 1, -1" before a request that uses {{limit}}
var fuzz = new HttpFileSnapshotOptions
{
	Transcript = TranscriptMode.Off,
	Oracle = exchange => exchange.Response.StatusCode >= 500 ? "a server error" : null,
};
var transcript = await HttpFileSnapshot.RunAsync("http/fuzz.http", fuzz);
```

Keep a write run inside one target: a request outside the scope is not sent and fails the run (`--allow`,
`--write-path` and `--write-field` on `snap http run`/`compare`):

```csharp
var sandbox = new HttpFileSnapshotOptions
{
	Scope = new HttpRunScope { Hosts = ["staging.shop.test"], WritePaths = ["/run1-*/**"] },
};
```

`--deny-pattern <regex>` (repeatable) on `snap http run`/`compare` fails any response whose body matches, the run-wide
form of `Oracle`. `--project <folder>` anchors `.snapshots/` for `.http` files with no `*.csproj` above them.

Load a `.http` file, open-loop. An arrival that finds `Concurrency` runs in flight is shed, never queued:

```csharp
var load = await HttpLoad.RunAsync(
	["http/orders.http"],
	new HttpLoadOptions { Rps = 20, Concurrency = 8, Duration = TimeSpan.FromSeconds(30), Run = new() { Client = client } }
);
if (load.Shed.Count > 0 || load.Latency.P99 > TimeSpan.FromMilliseconds(500) || load.Failures.Any())
	throw new Exception(load.Render());
```

## Gotchas

- A relative `.http` path is relative to the test project, not the working folder.
- The verified file belongs to the `.http` file, not the test. Every test and `snap http run` over that file share
  it; `Variant` gives `{file}.{variant}.verified.responses`.
- `RunAsync` does not read `# @requires` or `# @mutates`. Call `SkipReason` first.
- A run that stopped at a failing request fails `Match` even when the partial transcript matches. A 404 is not a
  failure, it is recorded.
- `# @continue-on-failure` before a request keeps the run going after its failure; `HttpTranscript.Failures` lists them all and the snapshot still fails with each named.
- `# @known-fault <issue>` requests that still miss their `@expect` do not fail the run: read `transcript.KnownFaults` (one line each) and print them; `snap http run` prints them as `known fault` lines, writes them as `skipped` cases in `--junit` and, in a GitHub Actions job, as a `::warning` at the `@known-fault` line.
- `TranscriptMode.Off` compares nothing and needs no verified file, but failed requests and `# @expect` still fail.
- Only `content-type` and `location` are written by default. `authorization`, `cookie`, `set-cookie` and
  `proxy-authorization` are never written, even when listed in `Headers`.
- `# @each name in a, b` (or `# @each a, b in file ./cases.json`, a JSON array) runs a request once per case; each case is
  a section headed `request [name=value]`, and a case variable beats `Variables`. `Oracle` runs after every response,
  `@expect` first, and a reason stops the run at that case. A case that fails stops the run, as any request does.
- Headings show the request as written, variables unresolved, so a host change does not change the file.
- Your own `Client` should use `AllowAutoRedirect = false`; the runner follows redirects itself.
- A tool that cannot send credentials: `using var proxy = AuthProxy.StartBearer(upstream, () => provider.GetValue());`
  and point it at `proxy.Url`. `AuthProxy.Start` sets any headers. Header names match case-insensitively and
  `Host`, `Accept-Encoding`, `Content-Length`, `Content-Encoding` and `Transfer-Encoding` are not forwarded; bodies are
  buffered, so it is not for streaming.

- A load result (`HttpLoad`) is not a snapshot: timings are unstable. Assert thresholds on `Shed`, `Latency` and
  `Failures`, or keep `Render()` as a report. Each arrival runs a whole file; the shared client keeps no cookies.

Docs: https://snapshots.nullean.net/formats/http
