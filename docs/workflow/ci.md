# Snapshots in CI

With the `CI` environment variable set, as GitHub Actions, Azure Pipelines, GitLab and most other CI systems do,
snapshots are never accepted. A missing verified file fails the test, and `SNAPSHOT_ACCEPT=1` is ignored with a note
in the failure message:

```text
SNAPSHOT_ACCEPT is ignored because CI is set: snapshots are never accepted in CI.
```

## Getting the received files out of CI

Received files go to your artifacts folder when the build uses one (`UseArtifactsOutput`; the folder is `artifacts/`
unless `ArtifactsPath` says otherwise), so uploading it is enough:

```yaml
- uses: actions/upload-artifact@v7
  if: failure()
  with:
    name: received-snapshots
    path: artifacts/.snapshots/received/
    include-hidden-files: true # `.snapshots` starts with a dot, and upload-artifact skips those by default
```

Download that into the same place locally and `snap review` picks it up.

Without an artifacts folder they are in each test project's `obj/snapshots/received/`.

## Reporting in CI

`snap journey run`, `snap journey compare`, `snap http run`, `snap http compare`, `snap http load` and `snap process run`
report to the CI page as well as the log:

- `--junit <file>` writes a JUnit XML report that test reporters and most CI systems read. The file is written whatever
  the result, and a file that cannot be written ends an `snap http` or `snap process` command with exit code 3, since the
  artifact a workflow expects is missing.
- In a GitHub Actions job (`GITHUB_ACTIONS=true`), or with `--github-actions`, a failure is an `::error` annotation
  that shows on the pull request at the file and line, and the totals and each failure are appended to the step summary
  (`GITHUB_STEP_SUMMARY`). `--no-github-actions` turns both off. GitHub shows ten error annotations per step, so the
  eleventh failure becomes one warning that counts the rest. Annotations name the file relative to `GITHUB_WORKSPACE`; a file
  outside it, or a run with no workspace set, gets an annotation without a file.

For `snap http run` a test case is one request, or one `@each` case, named after its heading and grouped by the file's path
without `.http`:

| Result | JUnit | Annotation |
|---|---|---|
| a request that got its response and met its `@expect` lines | passed, with its time | none |
| an `@expect` or the run failing at a request | `failure` | `::error` at the file and the line of the problem |
| a request never reached because the run stopped at an earlier one | `skipped`, `not run: stopped at line N` | none |
| a request marked `# @known-fault` that showed its fault | `skipped`, `known fault: <reference>` | `::warning` at the `@known-fault` line |
| a transcript that differs from, or has no, verified file | a failed `transcript` case | `::error` on the file |
| a parse error | a failed `parse error at line N` case per error | `::error` at that line |
| a file that could not be read | a failed `run` case | `::error` |

A transcript that differs after a request failed is not reported twice: the failed request is the finding, and the partial
transcript would differ anyway. Reporting never changes an exit code, except for a JUnit file that cannot be written.

The other commands report like this:

| Command | JUnit case | Annotation |
|---|---|---|
| `snap http compare` | one `compare` case per file, failed when something differs that no rule explains | `::error` on the `.http` file |
| `snap http compare`, a stale rule | none | `::warning` at the rule's own line of the `.differences` file |
| `snap http load` | one case per file and request, its time the total of its requests, failed when a request failed | `::error` at the line of the first failure |
| `snap process run` | one case named by the snapshot's key, failed when the result differs from the verified one | `::error` on the `--snapshot` file |

Shed arrivals and error statuses are what a load run measures, so they are not failures: the load figures are in the step
summary only. The process case holds only what the snapshot shows, so a value redacted with `--redact-env` stays redacted
in the report. A stale rule only warns when the comparison did not prune.

```yaml
- run: snap http run 'tests/Shop.Tests/http/**/*.http' --env ci --junit artifacts/http.xml
```

## Showing the changes on the pull request

GitHub's [pull request artifacts](https://docs.github.com/en/pull-requests/reference/pull-request-artifacts) (public preview) add an
**Artifacts** tab to a pull request that shows a page you publish, tied to the commit it describes. `snap report --pr-artifact` publishes
the [report](snap.md#a-page-of-the-changes) of what your snapshots changed there, so a reviewer sees the diffs and the before and after
pictures without downloading anything. Turn the preview on for your account first (profile picture, **Feature preview**,
**Pull Request Artifacts**), and give the job a token that can write to the pull request:

```yaml
permissions:
  contents: read
  pull-requests: write

steps:
  - run: dotnet test
  - if: ${{ !cancelled() }}
    run: snap report --pr-artifact
    env:
      GITHUB_TOKEN: ${{ github.token }}
```

- **Only when something differs.** With no pending snapshot nothing is published and no request is made: a green run adds no "no changes" page.
  Each version is tied to the head commit, and the pull request's list shows the versions of the current head, so a fix that makes the tests pass
  stops showing the old report.
- **A run that finds nothing removes the earlier report.** An old version stays on the pull request, marked *Outdated*, after a push that fixes
  the tests. When a run with `--pr-artifact` (or the action) finds nothing that differs, it deletes the artifact it published under that name,
  as long as the pull request is open and still at that commit. Nothing is said when there was none. A `workflow_run` job does the same when
  the run uploaded no data file. This needs the same `pull-requests: write` as publishing, and `--dry-run` only says what it would remove.
- **One name per report.** The artifact is `snapshots` unless `--pr-artifact-name` says otherwise, and publishing again under a name saves a new
  version of it. Give each leg of a matrix its own name (`--pr-artifact-name "snapshots-${{ matrix.os }}"`).
- **A refusal is a warning, never a failure.** No token, a token without `pull-requests: write`, a repository without the preview, GitHub not
  reachable: the step prints why (an annotation on GitHub Actions) and exits 0. `--dry-run` shows what would be published without publishing, and
  needs no token. Add `--html <file>` to write the page too, for `actions/upload-artifact`.
- **What it checks before it sends.** The pull request must be open and still at the commit the job ran for (a newer push publishes its own report),
  and its base must be this repository. The token comes from `GITHUB_TOKEN` in the environment, never from an argument, is sent only to the
  host of `GITHUB_API_URL` and only over https, and follows no redirect.
- **Not from `pull_request_target`, and not from a fork's pull request.** A `pull_request_target` job holds a token that can write while running the
  pull request's code, so `snap report` refuses it. A fork's `pull_request` token is read-only, so there is nothing to publish with.

### Site comparisons

`snap journey compare` and `snap http compare` take the same options: `--html <file>`, `--pr-artifact` (the artifact is named `site-compare`), `--pr-artifact-name`,
`--redact`, `--dry-run` and, for journeys, `--no-images`. Give the two commands different names when one job runs both. Its page shows the journeys that differ with the rules that would explain them, and each screenshot
that differs beside the other site's, with the diff and the zoom. It is built even when the comparison fails, which is when it is wanted, and
nothing is built or published when nothing differs. The same guards apply, since both commands share the publishing code.

### As a GitHub Action

The same step is an action in this repository. On a Linux runner with Docker it runs `snap` from the container image `ghcr.io/nullean/snap` (the
native binary on distroless, so no .NET SDK and no wait for NuGet after a release); anywhere else, or when the image cannot be pulled, it installs
the dotnet tool. It reads the received snapshots the test step left in the workspace, and publishes the report. If neither can be had it prints a
warning and builds no report: a report never fails the build.

```yaml
permissions:
  contents: read
  pull-requests: write

steps:
  - uses: actions/checkout@v6
  - run: dotnet test
  - if: ${{ !cancelled() }}
    uses: nullean/snapshots@v0
```

| Input | Default | |
|---|---|---|
| `name` | `snapshots` | The artifact name. Use one per matrix leg. |
| `root` | `.` | The folder to look for received snapshots from. |
| `html` | | Also write the report here, for `actions/upload-artifact`. |
| `images` | `true` | `false` leaves pictures out: they cannot be masked. |
| `redact` | | Regular expressions, one per line, masked on top of the built-in masks. |
| `publish` | `true` | `false` only writes `html`. |
| `dry-run` | `false` | Say what would be published and publish nothing. |
| `token` | `github.token` | Needs `pull-requests: write`. |
| `version` | the action's own version | The `snap` version: an image tag (`0.27.0`, `0.27`, `0`) or a tool version. For `@v0` it is `0`, for a commit it is the latest. |
| `image` | `ghcr.io/nullean/snap` | The container image. Empty always installs the dotnet tool. |
| `snap-path` | | An existing `snap` to use instead of the image or the tool. |
| `data` | | Write the report as data here (`mode: report`), or the data file to publish (`mode: publish-data`). See [pull requests from forks](#pull-requests-from-forks). |
| `mode` | `report` | `publish-data` publishes a fork's data from a `workflow_run` workflow. |

The outputs are `changed` (how many snapshots differ; `0` publishes nothing) and `published` (`true` when an artifact was published).
`@v0` follows every 0.x release and `@v0.25` stays on one minor; before 1.0 a minor release can break, so pin a commit SHA with a version comment
for a workflow you do not want to change under you, as this repository's own workflows do.

## Line endings

Snapshots are compared after normalising line endings, so a Windows checkout with CRLF passes. To keep the working
tree consistent too, add this to `.gitattributes`:

```text
*.verified.* text eol=lf
```

## Windows

Three things differ on a Windows runner, and only the first is handled for you:

- **Snapshot text.** Line endings are normalised before comparing (above), so a CRLF checkout of a verified file passes.
- **Text your test reads from source.** A raw string literal in a `.cs` file takes that file's line endings, so on a Windows checkout with
  `core.autocrlf` a fixture written inline is CRLF. The snapshot of what you produce from it is still normalised, but the fixture itself is
  not: anything that depends on its exact text, such as character offsets in a parser's error message, differs from Linux and macOS. Keep source files LF:

  ```text
  *.cs text eol=lf
  ```

  (A multi-line string passed as a test argument is read as `\n` for the file-name hash, so cases keep their names.)
- **Paths.** Absolute paths, drive letters from an in-memory file system and JSON-escaped backslashes are for a scrubber:
  `Scrubbers.Path(root, "{repo}")` and `Scrubbers.TempDirectory()`, or `Scrubbers.Path("C:/docs", "/docs")` for a mock file system's
  `C:\docs\...`. See [scrubbing](../formats/index.md#scrubbing-volatile-values).

### Pull requests from forks

A fork's `pull_request` job gets a read-only token, so it cannot publish, and `pull_request_target` would give a write token to a job that
runs the fork's code, which `snap` refuses. The way through is two workflows, and the part that writes never runs the fork's code.

1. **The test workflow** runs as before, but hands over *data*, not a page. `snap report --data report.json` writes what changed as JSON, and only
   when something did. Upload it with `actions/upload-artifact` and do not try to publish:

   ```yaml
   - run: dotnet test
   - if: ${{ !cancelled() }}
     uses: nullean/snapshots@v0
     with:
       publish: ${{ github.event.pull_request.head.repo.full_name == github.repository }}
       data: report.json
   - if: ${{ !cancelled() && hashFiles('report.json') != '' }}
     uses: actions/upload-artifact@v7
     with:
       name: snapshot-report
       path: report.json
   ```

2. **A `workflow_run` workflow** in the base repository downloads that file and publishes it. It checks out nothing:

   ```yaml
   on:
     workflow_run:
       workflows: [ci]
       types: [completed]

   permissions:
     actions: read
     contents: read
     pull-requests: write

   jobs:
     publish:
       if: ${{ github.event.workflow_run.event == 'pull_request' }}
       runs-on: ubuntu-latest
       steps:
         - uses: actions/download-artifact@v8
           continue-on-error: true # no artifact means nothing differed
           with:
             name: snapshot-report
             run-id: ${{ github.event.workflow_run.id }}
             github-token: ${{ github.token }}
         - uses: nullean/snapshots@v0
           with:
             mode: publish-data
             data: report.json
   ```

`snap report-publish` treats the file as input from a stranger. It masks the text and re-encodes every picture again, applies the limits again, and
renders the page itself, so the escaping, the content policy and the masks are the ones of the version you installed in the trusted workflow, not
the fork's. The pull request is the one GitHub names for the run: the event lists it, or for a fork, which it never does, GitHub is asked which open
pull request of this repository is at the commit the run tested, and exactly one must be. The file says which pull request and commit it was made for,
and is refused when that is not the same. It is also refused when the event is not a `workflow_run` of a pull request, and, as everywhere, a
refusal is a warning and exit 0.

What the file can still do is show a misleading page: the fork controls what its tests print, and so what the report says, under your repository's
name. Whoever reviews the pull request should read the artifact as they would read the fork's logs.

