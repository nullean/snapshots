---
name: nullean-snapshots-cli
description: >-
  Use when a Nullean.Snapshots test failed and you need to see, accept or reject the received snapshot, or check a
  `.journey` or `.http` file without a test run. `snap` is the command line tool for that.
---

# Nullean.Snapshots.Cli

The `snap` dotnet tool works on snapshot files only. Do not use it to decide whether a change is intended: read the
diff.

## The calls you need

```sh
snap status --json                 # pending snapshots; exits 1 when there are any
snap diff CatalogTests/Renders     # full key, unique suffix, or glob
snap accept CatalogTests/Renders   # only after reading the diff
snap reject --all                  # delete received files, keep verified
snap report --html changes.html    # one self-contained page of what changed, pictures included; nothing written when nothing changed
snap report --pr-artifact          # in a GitHub Actions pull request job: publish that page as a pull request artifact (needs pull-requests: write)
snap report --data report.json   # the report as data, for a fork's pull request; snap report-publish report.json publishes it from a workflow_run job
snap orphans                       # after a full test run
snap journey run 'tests/Shop.Tests/journeys/**/*.journey' --base-url http://localhost:5000/
snap http run 'tests/Shop.Tests/http/**/*.http' --env dev --var host=http://localhost:5000
snap process run --snapshot tests/Shop.Tests/process/tls12.process --timeout 30 -- openssl s_client -tls1_2   # run a program, pin exit code + stdout + stderr
snap journey compare 'journeys/**/*.journey' --baseline https://prod.example.com/ --target https://preview.example.com/
snap journey compare ... --html site.html          # the same page for a site comparison: journeys that differ, screenshots with baseline, target and diff; --pr-artifact publishes it as "site-compare"
snap journey compare ... --reuse-baseline --record 'journeys/known/{name}.differences'
snap http compare 'http/**/*.http' --baseline https://api.example.com --target https://api-preview.example.com
snap http load 'http/browse.http' --rps 20 --concurrency 8 --duration 30s --var host=http://localhost:5000   # p50/p90/p99/max, shed arrivals; not a snapshot
```

## Comparing two sites: `.differences`

`compare` runs a journey or `.http` file against a baseline and a target and fails only on differences no rule expects. Rules are in
`{file}.differences` next to the file (and `.differences` in any folder above it):

```text
include  //tests/shared.differences      # must exist; its rules are shared and never stale (before the first ##)
include? known/shop.differences          # may be missing: the differences of one preview, which --record fills

## snapshot -c -s nav                    # a section: the step's command, or the request as written; a glob
added   link "What's new"                # an accessibility node that appeared; removed / changed / ignore too
changed heading [level=1] "Docs" -> "Documentation"
added   text "GET {origin}/fonts/*.woff2 404"     # a line added to a read's text (removed text "..." for a line gone)
ignore  url                              # rules before any ## apply to every section
maybe added body $..debug                # may not match; .http targets: status, header NAME, body PATH, text
```

- A failure prints the rules that would explain it. `--record <file>` appends them to an `include?` file of the rules instead of
  failing; `{name}` in it is the file's name (one file of differences per journey). `--prune <file>` removes stale rules from it.
- A rule that explained nothing is stale and fails the run, except `maybe`, shared rules (`include`, folder files), and rules of an
  `include?` file whose heading this file's sections do not have.
- Values are `"quoted globs"` (`*`), `/regular expressions/` or one word. `--reuse-baseline` skips the baseline site if seeded.
- Docs: https://snapshots.nullean.net/workflow/expected-differences

## Gotchas

- Never accept automatically, never `accept --all` without reading every diff, and never in CI.
- A `(stale)` received file is older than the latest test run of its project: left over from an earlier run (after a mutation run and a
  revert it holds the mutated output). `accept --all` skips it; run the tests again, or `accept <key>` it, or `--include-stale`.
- `snap` with no command is `snap review`, which waits for key presses.
- `process run` takes the command after `--` (an argument list, no shell), pins a non-zero exit as part of the result, and exits 0 match, 1 differs, 2 usage; reduce unstable output in the command itself. The program does not inherit the environment (`--inherit-env` opts in; `--env name=value` passes one), values of secret-named variables and of `--redact-env NAME` are replaced with `<redacted>` in the output, and `--max-output` (default 1000000 characters) caps each stream. `--allow-command NAME` (repeatable, `*` is any characters) limits which program may start, matched as written after `--` and never resolved; any other fails the run with exit 1 without starting it.
- `journey run`, `journey compare`, `http run`, `http compare`, `http load` and `process run` take `--junit <file>` (a JUnit report; for `http run` a case per request and per `@each` case, for `http compare` a case per file, for `http load` a case per file and request, for `process run` one case; exit 3 when the file cannot be written) and `--github-actions` / `--no-github-actions` (`::error` annotations at the file and line, and the step summary; on by default when `GITHUB_ACTIONS=true`).
- `journey run`, `http run` and `process run` write received files but never accept, even with `SNAPSHOT_ACCEPT=1`.
- `journey run` exits 0 all match, 1 a diff, a failed step or all skipped, 2 usage, 3 no Chrome.
- `orphans --delete` after a filtered run deletes snapshots that are still used.
- `--root` sets the search folder; the current folder by default.

Docs: https://snapshots.nullean.net/workflow/snap
