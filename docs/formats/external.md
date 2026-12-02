# External processes

Run any other tool, such as a TLS scanner or a protocol conformance suite, and pin what it did like every other check:

```csharp
using Nullean.Snapshots;

var result = await ExternalSnapshot.RunAsync(new ExternalCommand("openssl", ["s_client", "-connect", "localhost:8443", "-tls1_2"])
{
    Timeout = TimeSpan.FromSeconds(30),
});

result.Render().Should().MatchSnapshot(ExternalSnapshot.Format);   // .verified.external
```

The command is a file name and a list of arguments, never one shell string: no shell runs, so nothing is split, quoted,
globbed or expanded, and an argument with spaces is one argument. `WorkingDirectory`, `Environment` (a `null` value
removes a variable) and `Input` (written to standard input, then closed) are the other options.

A snapshot is the command line, the exit code and the two streams, when they are not empty:

```text
## openssl s_client -connect localhost:8443 -tls1_2
exit: 0

--- stdout
Protocol  : TLSv1.2
```

- A non-zero exit code is part of the result, not an error: pin it, or fail on it yourself.
- When the timeout passes the process **and everything it started** are killed, and the snapshot says `status: timed out after 30s`
  with whatever was written until then. Cancelling the token kills it too and throws.
- A program that cannot start, such as a missing executable, is a result too (`status: could not start`), so a missing tool
  shows up as a snapshot difference.
- stdout and stderr are decoded as UTF-8, with line endings normalised.

## Keeping the output stable

The library captures; **you reduce.** Raw tool output is rarely the same twice (connection ids, timestamps, resolved
addresses), and the argument list is part of the snapshot, so keep secrets out of it. Pin a short summary of what you care about:

```csharp
ExternalSnapshot.Render(result, text => string.Join('\n', text.Split('\n').Where(l => l.StartsWith("Protocol", StringComparison.Ordinal))))
```

`reduce` runs on each stream. Scrubbers (`SnapshotOptions.Scrub`, `Scrubbers.Guids`) apply as for any snapshot.

## From the command line

`snap external run` does the same without a test, for a check that is not .NET code. `--snapshot` says where the result is
pinned (a path inside a test project; its name keys the verified file) and the command follows `--`:

```sh
snap external run --snapshot tests/Shop.Tests/external/tls12.external --timeout 30 -- openssl s_client -connect localhost:8443 -tls1_2
```

`--cwd`, `--env name=value` (repeatable) and `--variant` (`{name}.{variant}.verified.external`) are the other options. Like
`snap http run` it writes a received file for `snap review`, never accepts, and never writes the run manifest. Exit codes:
0 matches, 1 differs or is new, 2 usage. To reduce the output, run a wrapper script that prints the summary.
