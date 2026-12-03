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
