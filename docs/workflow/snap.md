# The snap CLI

`snap` works on files only. It finds received files without evaluating MSBuild: it looks in
`artifacts/.snapshots/received/` and `.artifacts/.snapshots/received/` under the current folder (or `--root`), and in
`obj/snapshots/received/` next to each project file.

| Command | Does | Exits |
|---|---|---|
| `snap` or `snap review` | each pending snapshot with its diff; accept, reject, skip or quit | 1 while any are left |
| `snap status [--json]` | lists pending snapshots | 1 when there are any |
| `snap diff <key>` | the line diff of one snapshot | 0 |
| `snap report [--html <file>] [--pr-artifact] [--no-images] [--redact <regex>…]` | a [self-contained HTML page](#a-page-of-the-changes) of what changed, written and/or [published to the pull request](ci.md#showing-the-changes-on-the-pull-request); nothing is written when nothing differs | 0 |
| `snap accept <key…> \| --all [--include-stale]` | writes them as verified, deletes the received files; an [inline snapshot](../formats/inline.md) is written into its test's source; `--all` leaves [stale](#stale-received-files) ones | 0, or 1 when an inline one cannot be or a stale one was left |
| `snap reject <key…> \| --all` | deletes the received files | 0 |
| `snap orphans [--json] [--delete]` | verified files the last test run did not use | 1 when there are any |

Usage errors exit 2 and IO errors 3.

## Keys

A key is `{Project}/{folder}/{Class}/{Method}[.{name}][.{hash}]`, for instance
`Shop.Tests/Rendering/CatalogTests/Renders`. Commands take the full key, any unique suffix that starts at a `/`
(`Renders`, `CatalogTests/Renders`), or a glob: `*` within one segment, `**` across them (`CatalogTests/*`,
`**/Renders*`). An ambiguous suffix lists the candidates and changes nothing.

An [inline snapshot](../formats/inline.md)'s key ends in the line of its call (`Renders.L12`), and `snap accept` edits the
string literal in the test's `.cs` file, so read `git diff` of the test files as well as the verified ones.

## Review

```text
$ snap

[1/2] changed  Shop.Tests/Rendering/CatalogTests/Renders  .html
--- tests/Shop.Tests/.snapshots/Rendering/CatalogTests/Renders.verified.html
+++ .artifacts/.snapshots/received/Shop.Tests/Rendering/CatalogTests/Renders.received.html
@@ line 4 @@
 		<tr>
-			<td>kibana</td>
+			<td>Kibana</td>
[a]ccept, [r]eject, [s]kip, [q]uit?
```

On a terminal it reads single keys and colours the diff (not with `NO_COLOR` set). With its input redirected it reads
one answer per line, so `printf 'a\nr\n' | snap review` works in scripts.

A pending PNG snapshot is **drawn** on a terminal that can show images (Kitty, Ghostty, iTerm2, WezTerm, Sixel, with half
blocks as the fallback): the zoom of its diff if the test asked for one (`ZoomOnChanges`), else the diff image, with the changed
pixels in red; for a new snapshot, or when the sizes differ, the received picture itself. The paths are listed as before, so
nothing changes when the terminal cannot show images, or with its output redirected.

## A page of the changes

`snap report --html changes.html` writes one page that shows every pending snapshot's change: the diff of each text snapshot,
and for an image snapshot the verified and received pictures with the diff and zoom the test wrote, which can be switched
between side by side, diff, zoom, swipe and onion skin. A filter narrows the page to changed or new snapshots. It needs no
server and loads nothing from the network, so it can be opened from a CI artifact, attached to a pull request or mailed.

Nothing is written when no snapshot differs, and stale received files are left out (they are [output of an earlier run](#stale-received-files)).
The command exits 0 either way: it reports, `snap status` is what fails.

The page opens with the animated Nullean.Snapshots logo. Each change is shown the way its format reads best. A text snapshot has a diff that opens
**side by side**, a removed line beside the line that replaced it, with a switch to the unified diff. A JSON or YAML snapshot has a **table of its differences** above the diff (`$.customer.tier`,
expected `"gold"`, actual `"silver"`), which is what the format's own failure message says, with the same masking. A public API snapshot has the
**version verdict** on top (`Suggested version change: Major (1 breaking)`, in red when something breaks) and a row for each added, removed or changed
member. A file the format cannot read has the line diff only. The page uses the colours of [snapshots.nullean.net](https://snapshots.nullean.net/): dark, with
a frost and a lime accent, set in the system's monospace font, since a page that loads nothing cannot load a web font.

**Files link to GitHub.** On GitHub Actions the verified snapshot's path (and a journey's source file) links to that file on the branch the job ran
for, built from `GITHUB_SERVER_URL`, `GITHUB_REPOSITORY` and the pull request's head branch (`GITHUB_HEAD_REF`, or `GITHUB_REF_NAME` for a push; a pull
request from a fork links to the fork's branch). Outside GitHub Actions there are no links. Only https addresses and plain relative paths are linked.

`--data report.json` writes the same report as JSON instead of a page, for a pull request from a fork whose job cannot publish; `snap report-publish
report.json` then renders and publishes it from a trusted `workflow_run` job, treating the file as untrusted. See
[pull requests from forks](ci.md#pull-requests-from-forks).

A report leaves the machine, so it is built to be safe to publish:

- **Credentials are masked first.** Whatever the test's own scrubbers left, the report masks the shapes of GitHub, AWS and JWT
  tokens, PEM private keys, the values of `Authorization`, `Cookie` and `X-Api-Key` headers, and the value of any environment
  variable whose name contains `TOKEN`, `SECRET`, `PASSWORD`, `CREDENTIAL` or `KEY` (at least 8 characters). `--redact <regex>`
  adds patterns; repeat it. The built-in masks cannot be turned off. The page says how many values were masked, never which, and in a GitHub
  Actions job each one is also registered with `::add-mask::` so the log hides it too.
- **Pictures cannot be scanned, so they are re-encoded.** Every PNG is decoded and written again, which drops text chunks and anything after
  the image. `--no-images` leaves pictures out for a suite whose screenshots may show secrets.
- **Snapshot content is text.** It is HTML-encoded, and a received `.html` snapshot is shown as source, never rendered. A
  Content-Security-Policy lets only the page's own style and script run (named by hash) and allows `data:` pictures and nothing else.
- **Only the root is read.** The command reads through the same scoped file system as `snap accept`: a link that leaves the root is skipped with a warning.
- **Limits.** 400 diff lines per snapshot, 2 MiB per text file, 1.5 MiB per picture, 6 MiB of pictures and 200 snapshots per page; what is
  over is said in the page.

## Stale received files

A test run that passes a test deletes that test's received file, and a run that fails it writes the file again. A received file that is **older than the
start of its project's latest test run** was therefore left over from an earlier run: the code changed back, or a filtered run never ran that test again.
After a mutation run (break the product code, run the tests, revert), the received files hold the mutated output, and accepting them would overwrite good
verified files.

`snap status`, `snap diff` and `snap review` mark such files `(stale)` (`"stale": true` in `--json`). `snap accept --all` leaves them alone, lists them and
exits 1; run the tests again, accept them by key (`snap accept <key>`), or pass `--include-stale`. The check needs the run manifest a test process writes
into the received folder, so a project that has not run its tests with this version has no stale files, as before.

## Orphans

Each test run writes a manifest of the verified files it used, in the project's received folder. `snap orphans` lists
verified files the latest run did not use: snapshots of deleted or renamed tests. Run the whole suite first; a
filtered run leaves out what it skipped. `--delete` removes them.

## Journeys

`snap journey run` runs [browser journeys](../formats/browser.md) in Chrome and compares each transcript with its
verified file, as a test would, so a journey an agent just wrote can be checked without a test run:

```sh
snap journey run 'tests/Shop.Tests/journeys/**/*.journey' --base-url http://localhost:5000/
```

`--allow` adds hosts the journeys may reach, `--file-root` sets the folder `file://` URLs may use, and `--artifacts` moves
screenshots and HAR files out of each journey's folder next to its received transcript. `--variant <name>` compares
with `{journey}.{variant}.verified.journey`, and `--transcript off` runs the steps and `expect` lines without comparing
the transcript, so no verified file is needed. `--project <folder>` holds `.snapshots/` when no `*.csproj` is above the
journeys, as for [`snap http run`](../formats/http.md#snapshots-with-no-c-project); `snap journey compare` takes it too.

A run reads the site the way a test does. `--feature <name>` (repeatable), `--env` and `--build-type` say what `feature`
blocks and `# @requires` lines are judged against, and a journey that does not apply is skipped with its reason.
`--tag <name>` (repeatable) runs only journeys with that `# @tags`. `--read-only` refuses every request that is not
GET, HEAD or OPTIONS, skips journeys marked `# @mutates` (`--allow-mutations` runs them), and `--writable <glob>`
(repeatable) lets a URL be written anyway. `--viewport 1280x800`, `--user-agent` and `--header "Name: value"`
(repeatable) set what every page of the run sends. `--parallel <n>` (default 4) sets how many journeys run at once in one
Chrome, `--junit <file>` writes a JUnit report, `--github-actions` / `--no-github-actions` turn the annotations and the step summary
on or off ([reporting in CI](ci.md#reporting-in-ci)), and `--allow-all-skipped` exits with 0 when every journey was skipped.

`--retries <n>` (default 0) runs a journey that fails again, up to `n` more times, so a stall on the network or in the browser
does not fail a run against a live site. A journey that passes on a retry passes, and the run reports it as **flaky**: a
`flaky` line instead of `ok`, what each failed attempt stopped at, a warning annotation on GitHub Actions, and a
`flakyFailure` element in the JUnit report. A journey whose finished transcript differs from the verified one is not retried,
since that is a difference and not a flake.

`--wait-for <check>` (repeatable) makes the run wait until the site shows something before any journey runs, such as the build a
deploy just shipped. A deploy that has not landed, or whose cache has not cleared, still shows the old value; the run then ends
with exit code 4 and the reason, instead of failing every journey. A check is one of:

```bash
--wait-for "header:x-docs-build==1.74.1"                  # a response header of the page
--wait-for "meta[name='docs:build']@content==1.74.1"       # an element's attribute
--wait-for "h1#build==Ready"                               # an element's text
--wait-for "header:Server=~^Amazon"                        # =~ matches a regular expression, =* contains
```

The operators `==`, `=~` and `=*` are read outside quotes and brackets, and the last `@` outside them starts the attribute, so a selector such as `a[href='mailto:docs@elastic.co']` needs no escaping. `--wait-path` is the page
the checks look at, resolved against `--base-url` (default `./`). `--wait-timeout` (default `10s`; also `500ms`, `2m`) bounds the
wait in all and `--wait-interval` (`500ms`) spaces the looks. `--wait-retries` (default 2) is how many looks that fail, because the
page did not load or the connection dropped, are tried again before the wait gives up; a look that works and shows another
value is not a failure, and the wait goes on until the timeout. Every look is a new browser context, so nothing is cached.
`snap journey compare` waits for the target only, since the baseline is another release. With `--junit` an unmet check writes a
failed `preconditions/wait` case; on GitHub Actions it is an error annotation.

`--screenshot-on-failure` takes a screenshot of the page when a step fails. It is written to `failure.png` in the journey's
artifacts folder, named in the failure, and on a terminal that can show images (Kitty, Ghostty, iTerm2, WezTerm, Sixel, with
half blocks as the fallback) drawn under the error. It is off unless asked for, because a page can show private data;
`NULLEAN_TERMINAL_IMAGES=none` keeps the image out of the terminal.

It prints each journey as it finishes, collapses a skip reason that many journeys share (`--verbose` lists them), and
repeats the failures at the end with the totals. On a terminal that adds a status line, icons, colour, and the journey's
lines around a failing one; in CI, in a pipe, or with `NO_COLOR` the output is plain lines.

It writes received files for `snap review` and prints the usual failure message, but never accepts (not even with
`SNAPSHOT_ACCEPT=1`) and never writes the run manifest, so it cannot make other snapshots look orphaned. Exit codes:
0 all match, 1 a transcript differs, a step failed, or every journey was skipped, 2 usage or a journey error, 3 Chrome could
not start. A tool that wants the same output calls
[`JourneyConsoleRunner`](../formats/browser.md#run-a-suite-from-the-console).

## HTTP files

`snap http run` runs [`.http` files](../formats/http.md) and compares each transcript with its verified file, as a
test would, against a server that is already running:

```sh
snap http run 'tests/Shop.Tests/http/**/*.http' --env dev --var host=http://localhost:5000
```

`--env` selects the environment from `http-client.env.json`, `--var name=value` (repeatable) beats file variables and
the environment, and `--header` (repeatable) writes another response header, as a test's `Headers` option does.
`--variant <name>` compares with `{file}.{variant}.verified.responses`, `--transcript off` sends the requests
without comparing the transcript, `--transcript shape` compares only the properties of JSON bodies
([shapes](../formats/http.md#shapes-properties-without-values)), and `--read-only` refuses any request that is not GET, HEAD or OPTIONS unless it carries
`# @readonly`. `--allow <host>`, `--write-path <pattern>` and `--write-field <path=pattern>` (repeatable) scope the run to
one target and refuse anything outside it before it is sent ([scoping a run](../formats/http.md#scoping-a-run-to-one-target)); `--deny-pattern <regex>` (repeatable) is the response-side counterpart and fails any response whose body matches; `--project <folder>` holds `.snapshots/` when no `*.csproj` is above the files ([snapshots with no C# project](../formats/http.md#snapshots-with-no-c-project)). `snap http compare` takes all of them too. It
sends with the runner's own client, which follows redirects itself and decompresses bodies; secrets come from the
environment files, `.env` files, the process environment and user secrets, and are redacted as in a test.

Like `snap journey run` it writes received files for `snap review`, never accepts and never writes the run manifest.
Globs skip `bin`, `obj`, `node_modules` and dot folders. Exit codes: 0 all match, 1 a transcript differs or a request
failed (a connection refused, a timeout, an unresolved variable), 2 usage or a parse error in a `.http` file, 3 a
`.http` file, environment file or user secrets file could not be read. An error status such as 404 is a response, not
a failure.

`--junit <file>` writes a JUnit report with a test case per request and per `@each` case, and in a GitHub Actions job (or with
`--github-actions`) a failed request is an error annotation on the `.http` file at the line of its `@expect`; see
[reporting in CI](ci.md#reporting-in-ci). `snap http compare`, `snap http load` and `snap process run` take the same two options.

`snap http load` offers load to the service the same files call, and is described [below](#load-over-http-files).

## Process snapshots

`snap process run` runs a program with an explicit argument list (no shell) and compares its exit code, stdout and
stderr with a verified file, as a test would; see [process snapshots](../formats/process.md):

```sh
snap process run --snapshot tests/Shop.Tests/process/tls12.process --timeout 30 -- openssl s_client -tls1_2
```

The command goes after `--`. It writes received files for `snap review`, never accepts and never writes the run manifest.
Exit codes: 0 matches, 1 differs, 2 usage. The program's own exit code is pinned, not a failure.
The program does not inherit the environment (`--inherit-env` opts in), secret-named `--env` values and `--redact-env NAME` values are
redacted from the output, `--max-output` caps each stream, and `--allow-command` (repeatable) limits which programs may start; see [keeping secrets out](../formats/process.md#keeping-secrets-out).

These commands are the only ones that do more than read and write files.

## Comparing two sites

```sh
snap journey compare 'tests/Shop.Tests/journeys/**/*.journey' \
  --baseline https://docs.example.com/ --target https://docs-preview.example.com/
```

runs each journey against the baseline site, seeds its transcript into the received tree (`{journey}.baseline.journey`,
never checked in and never a snapshot), then runs it against the target and compares the two. What may differ is written
in `{journey}.differences` next to the journey: see [expected differences](expected-differences.md). A difference no rule
accounts for fails the run and the message says which rule would explain it; a rule that matched nothing fails too.

`--reuse-baseline` runs the baseline site only for journeys that have no seeded baseline, so iterating on the target does
not send to production again. `--record <file>` appends a rule for every unexpected difference to a file the journey's
rules `include?`, instead of failing, and `--prune <file>` removes the stale rules of such a file: how an agent works
through a preview and how a change that shipped stops being excused. The runs are the console runner's, so `@requires`,
`@mutates`, `--read-only`, `--parallel`, `--junit` and the other options of `snap journey run` work the same, and exit
codes are those of `run`, with a rules file that does not parse as 2.

**Screenshots.** A journey's `screenshot nav.png` steps write PNGs, and a comparison gives each site a folder of its own
(`{journey}.baseline.artifacts` and `{journey}.target.artifacts` in the received tree), so the second run does not empty the
first's. Pictures with the same name are compared pixel by pixel, as [image snapshots](../formats/images.md) are, and each
pair that differs gets a diff image next to the target's: the page faded, the changed pixels in red, a blue box around each place. When
the changes are a small part of the picture, a zoom (`{name}.zoom.png`) crops the diff to them with 32 pixels around, at its own size and not
enlarged, so what is in view is the change and what surrounds it; that is what is drawn in the terminal, enlarged smoothly to fill about 60 by 12 cells so a few words are readable
(the file itself is not enlarged). They are listed after the
run with where the pixels differ, and drawn there on a terminal that can show images.

```
1 screenshot(s) differ between the baseline and the target (not a failure: --image-diff fail makes it one):
  journeys/shop  nav.png: 296 of 360,000 pixels differ (0.08%), 0 allowed; 159 anti-aliased pixel(s) left out
      x 99-171, y 11-23 (73x13): 296 pixel(s)
      diff: .artifacts/.snapshots/received/Shop.Tests/journeys/shop.target.artifacts/nav.diff.png
      zoom: .artifacts/.snapshots/received/Shop.Tests/journeys/shop.target.artifacts/nav.zoom.png
```

`--image-diff report` (the default) lists them, `fail` makes a differing screenshot a failure, and `off` compares none. A page
that differs in what it says differs in pixels, so on a live site `report` is the useful setting and `fail` is for pages that
should look the same. `--screenshot-on-failure` takes a screenshot when a step fails on either site. With `--artifacts <folder>`
each site writes to a folder of that name inside it, and pictures are not compared.

`--html <file>` writes a self-contained page of what differs, as [`snap report`](#a-page-of-the-changes) does for snapshots: a section for each journey
whose transcripts differ in a way no rule explains, and one for each screenshot that differs,
with the baseline, the target, the diff and the zoom. `--pr-artifact` publishes it to the pull request under the name `site-compare`
(`--pr-artifact-name` changes it, `--dry-run` says what would be published), and `--redact` and `--no-images` work as they do for `snap report`.
When nothing differs nothing is written or published, and the exit code is the comparison's own.

A journey is not shown as the console's wall of text. The page lays out its **steps** as a list, in order, each marked *unchanged*, *differs*, *only in the
target* or *only in the baseline*, with the step the comparison **fails at** highlighted, and under each differing step a table of what changed and a side by
side diff of that step's lines. Steps are matched by position. The rules that would explain the differences, and the rules that matched nothing, are
blocks of their own below the steps.

`snap http compare` does the same for `.http` files:

```sh
snap http compare 'tests/Shop.Tests/http/**/*.http' --baseline https://api.example.com --target https://api-preview.example.com
```

`--html`, `--pr-artifact`, `--pr-artifact-name`, `--redact` and `--dry-run` work here as for `snap journey compare`: the page has a section for each
`.http` file whose responses differ in a way no rule explains, with the message and the rules that would explain it. Pictures do not apply. Nothing is
written or published when nothing differs. `snap http run` and `snap process run` write received files like a test does, so `snap report` shows
those; they need no options of their own.

Each site's URL is `{{host}}` for its run (`--host-variable` names another), `--baseline-env` and `--target-env` pick an
environment of `http-client.env.json` per site, and each site's origin is written as `{origin}` wherever it appears in a
transcript. Both runs are written as [shapes](../formats/http.md#shapes-properties-without-values), so only properties
added, dropped or retyped differ; `--values` compares values as well.

## Load over HTTP files

```sh
snap http load 'http/browse.http' 'http/search.http' --rps 20 --concurrency 8 --duration 30s --var host=http://localhost:5000
```

sends arrivals on a fixed schedule: `--rps` a second for `--duration` (`30s`, `500ms`, `2m`, `1h`; a bare number is
seconds). Each arrival runs one whole `.http` file, every request of it in order, so a login that feeds later requests
works. Several files are used round-robin, arrival by arrival. At most `--concurrency` arrivals are in flight, and an
arrival that finds that many running is **shed**: counted and dropped, never queued. A slow server therefore shows up as
rising latency and shed arrivals, and the offered rate stays what you asked for instead of quietly dropping.

```
load: 20 arrivals/s for 30s, concurrency 8
arrivals: 600 offered, 574 started, 26 shed (4.3%), finished after 30.4s
requests: 1148, status: 200 x1140, 503 x8, failed 0
latency: p50 18ms, p90 61ms, p99 240ms, max 1.2s
  http/browse.http: GET {{host}}/api/items: 574 requests, 200 x574, p50 12ms, p90 40ms, p99 90ms, max 400ms
  ...
```

Percentiles are nearest-rank over every request. `--results out/load.jsonl` writes a line per request (arrival, file,
request as written, status, `elapsedMs`, error) and per shed arrival, for your own analysis. A load run is not a
snapshot: timings differ every run, so nothing is compared or written to `.snapshots`. `--env`, `--var`, `--root` and
`--read-only` work as for `snap http run`. The files are parsed once; secrets, environments and `@expect` work, and an
unmet `@expect` is a failed request. One client is shared by all arrivals so connections are reused, and it keeps no
cookies, so a flow that depends on `Set-Cookie` between requests does not work under load.

Exit codes: 0 every request completed (an error status such as 503 and shed arrivals are results, not failures), 1 a
request failed (unreachable, timed out, an unmet `@expect`), 2 usage or a parse error, 3 a file could not be read. It
sends real traffic: point it at a service you own, and use `--read-only` against anything shared.
