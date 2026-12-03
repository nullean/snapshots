using System.IO.Abstractions;
using Nullean.Argh;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// <c>snap process run</c>: runs a program with an explicit argument list and compares what it did (exit code, stdout,
/// stderr) with the verified snapshot named by <c>--snapshot</c>, as a test would. It writes received files like a test,
/// but never accepts and never writes the run manifest.
/// </summary>
/// <param name="fileSystem">The file system, a mock in tests.</param>
/// <param name="root">The folder <c>--snapshot</c> and <c>--cwd</c> are relative to.</param>
/// <param name="output">Where results go.</param>
/// <param name="error">Where usage errors go.</param>
/// <param name="run">Runs the command; the process runner in the CLI, a fake in tests.</param>
/// <param name="getVariable">Reads environment variables.</param>
internal sealed class ProcessCli(
	IFileSystem fileSystem,
	string root,
	TextWriter output,
	TextWriter error,
	Func<ProcessCommand, CancellationToken, Task<ProcessResult>> run,
	Func<string, string?> getVariable
)
{
	private readonly string _root = fileSystem.Path.TrimEndingDirectorySeparator(fileSystem.Path.GetFullPath(root));

	public async Task<int> RunAsync(
		IReadOnlyList<string> command,
		string? snapshot,
		double timeoutSeconds,
		string? cwd,
		IReadOnlyList<string>? environment,
		string? variant,
		CancellationToken cancellationToken,
		bool inheritEnvironment = false,
		IReadOnlyList<string>? redactEnvironment = null,
		int maxOutput = 1_000_000,
		string? junit = null,
		bool? githubActions = null,
		IReadOnlyList<string>? allowCommand = null
	)
	{
		if (command.Count == 0)
		{
			error.WriteLine("Error: name the command to run, after '--': snap process run --snapshot <file> -- <command> [args...].");
			return ExitCode.Usage;
		}

		if (string.IsNullOrWhiteSpace(snapshot))
		{
			error.WriteLine("Error: --snapshot names where the result is pinned, such as tests/Shop.Tests/process/tls12.process.");
			return ExitCode.Usage;
		}

		if (!JourneyCli.TryCheckVariant(variant, out var problem))
		{
			error.WriteLine(problem);
			return ExitCode.Usage;
		}

		if (!(timeoutSeconds > 0) || timeoutSeconds > TimeSpan.MaxValue.TotalSeconds / 2)
		{
			error.WriteLine($"Error: --timeout '{timeoutSeconds}' must be a positive number of seconds.");
			return ExitCode.Usage;
		}

		if (maxOutput <= 0)
		{
			error.WriteLine($"Error: --max-output '{maxOutput}' must be a positive number of characters.");
			return ExitCode.Usage;
		}

		var redact = new List<string>();
		foreach (var name in redactEnvironment ?? [])
		{
			if (getVariable(name) is { Length: > 0 } secret)
				redact.Add(secret);
			else
				error.WriteLine($"Warning: --redact-env {name} is not set, so nothing is redacted for it.");
		}

		var variables = new Dictionary<string, string?>(StringComparer.Ordinal);
		foreach (var variable in environment ?? [])
		{
			var equals = variable.IndexOf('=', StringComparison.Ordinal);
			if (equals <= 0)
			{
				error.WriteLine($"Error: --env '{variable}' is not name=value.");
				return ExitCode.Usage;
			}

			variables[variable[..equals]] = variable[(equals + 1)..];
		}

		if (getVariable(SnapshotEnvironment.AcceptVariable) is { Length: > 0 })
			error.WriteLine(
				$"{SnapshotEnvironment.AcceptVariable} is ignored: 'snap process run' never accepts. Review with 'snap review' or accept with 'snap accept'."
			);

		var projects = new SnapshotProjectResolver(fileSystem);
		var engine = new SnapshotEngine(
			fileSystem,
			k => k == SnapshotEnvironment.AcceptVariable ? null : getVariable(k),
			() => null,
			(site, _) => JourneyCli.WithArtifactsReceived(fileSystem, projects.FromCallerFile(site.FilePath))
		);
		var file = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(_root, snapshot));
		if (allowCommand is { Count: > 0 } && !allowCommand.Any(pattern => CommandMatches(pattern, command[0])))
			return RefuseCommand(file, command[0], allowCommand, junit, githubActions);

		var started = System.Diagnostics.Stopwatch.GetTimestamp();
		var result = await run(
			new ProcessCommand(command[0], [.. command.Skip(1)])
			{
				Timeout = TimeSpan.FromSeconds(timeoutSeconds),
				WorkingDirectory = cwd is null ? null : fileSystem.Path.GetFullPath(fileSystem.Path.Combine(_root, cwd)),
				Environment = variables.Count == 0 ? null : variables,
				InheritEnvironment = inheritEnvironment,
				Redact = redact,
				MaxOutput = maxOutput,
			},
			cancellationToken
		).ConfigureAwait(false);
		var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
		SnapshotResult compared;
		try
		{
			compared = engine.MatchFile(result.Render(), ProcessSnapshot.Format, file, null, null, variant);
		}
		catch (ArgumentException e)
		{
			error.WriteLine($"Error: --snapshot: {e.Message}");
			return ExitCode.Usage;
		}

		// Redaction happened in the result the snapshot was rendered from, so what is reported is as redacted as what is printed.
		var report = new CiReport(fileSystem, _root, output, error, getVariable, junit, githubActions, HttpChecks.ProcessSpec, "snap process run");
		report.Add([HttpChecks.Process(fileSystem.Path.GetRelativePath(_root, file).Replace('\\', '/'), file, compared, elapsed)]);
		var exit = ExitCode.Ok;
		if (compared.Passed)
			output.WriteLine($"ok   {compared.Key}");
		else
		{
			output.WriteLine(compared.FailureMessage);
			output.WriteLine();
			exit = ExitCode.Pending;
		}

		return report.Finish(exit);
	}

	/// <summary>
	/// Whether <paramref name="command"/>, exactly as given on the command line, matches an <c>--allow-command</c> pattern:
	/// the whole string, ordinally, where <c>*</c> stands for any characters. A name is matched as written and not
	/// resolved, so <c>dotnet</c> allows <c>dotnet</c> and not <c>./dotnet</c> or <c>/tmp/dotnet</c>.
	/// </summary>
	internal static bool CommandMatches(string pattern, string command)
	{
		var parts = pattern.Split('*');
		if (parts.Length == 1)
			return string.Equals(pattern, command, StringComparison.Ordinal);
		if (!command.StartsWith(parts[0], StringComparison.Ordinal) || !command.EndsWith(parts[^1], StringComparison.Ordinal))
			return false;
		var at = parts[0].Length;
		var end = command.Length - parts[^1].Length;
		if (end < at)
			return false;
		for (var i = 1; i < parts.Length - 1; i++)
		{
			var found = command.IndexOf(parts[i], at, end - at, StringComparison.Ordinal);
			if (found < 0)
				return false;
			at = found + parts[i].Length;
		}

		return true;
	}

	/// <summary>The program is not on the allow-list: it is not run, the run fails and a report still names the refusal.</summary>
	private int RefuseCommand(string file, string command, IReadOnlyList<string> allowed, string? junit, bool? githubActions)
	{
		var message = $"not run: command '{command}' is not allowed (allowed: {string.Join(", ", allowed)})";
		error.WriteLine($"Error: {message}");
		var display = fileSystem.Path.GetRelativePath(_root, file).Replace('\\', '/');
		var report = new CiReport(fileSystem, _root, output, error, getVariable, junit, githubActions, HttpChecks.ProcessSpec, "snap process run");
		report.Add([HttpChecks.ProcessRefused(display, file, command, message)]);
		return report.Finish(ExitCode.Pending);
	}
}

/// <summary>Run an external program and pin what it did.</summary>
internal sealed class ProcessCommands
{
	/// <summary>The program and arguments after '--', which the parser cannot read; set by Program before it runs.</summary>
	internal static string[]? Trailing { get; set; }

	/// <summary>
	/// Run a program with an explicit argument list (no shell) and compare its exit code, stdout and stderr with the
	/// verified snapshot given by --snapshot, as a test does. Put the command after '--' (without it the command's own arguments cannot start with a dash): snap process run --snapshot
	/// tests/Shop.Tests/process/tls12.process -- openssl s_client -tls1_2. A non-zero exit code of the program is
	/// pinned, not a failure; output that varies run to run must be reduced by the command itself (for example a wrapper
	/// script that prints a summary). On the timeout the program's process tree is killed and the result says so. Writes
	/// received files for 'snap review'; never accepts. Exit codes: 0 matches, 1 differs, 2 usage.
	/// </summary>
	/// <param name="command">The program and its arguments, after '--'.</param>
	/// <param name="snapshot">Where the result is pinned: a path in a test project, relative to the root; its name keys the verified file, e.g. tests/Shop.Tests/process/tls12.process. Required.</param>
	/// <param name="timeout">Seconds the program may run before it is killed. Default: 60.</param>
	/// <param name="cwd">The folder to run the program in, relative to the root. Defaults to the root.</param>
	/// <param name="env">An environment variable for the program as name=value (repeatable).</param>
	/// <param name="variant">Compare with {name}.{variant}.verified.process, for output that differs per environment.</param>
	/// <param name="root">The folder --snapshot and --cwd are relative to. Defaults to the current folder.</param>
	/// <param name="inheritEnv">Give the program this process's whole environment. By default it gets only PATH, HOME, the temp folders and the locale, plus --env, so secrets in the environment are not visible to it.</param>
	/// <param name="redactEnv">Replace the value of this environment variable of this process with &lt;redacted&gt; in the command line, stdout and stderr (repeatable). Values of variables named like secrets (token, secret, password, key, auth) passed with --env, or inherited with --inherit-env, are always redacted.</param>
	/// <param name="maxOutput">The most characters kept of each of stdout and stderr. Default: 1000000.</param>
	/// <param name="junit">Write a JUnit XML report here: one test case, failed when the result differs from the snapshot. It holds only what the snapshot shows, so redacted values stay redacted. A report that cannot be written ends the run with exit code 3.</param>
	/// <param name="githubActions">Print a GitHub Actions ::error annotation on the --snapshot file and append a step summary to $GITHUB_STEP_SUMMARY. On by default when GITHUB_ACTIONS is true; --no-github-actions turns it off.</param>
	/// <param name="allowCommand">The program the run may start (repeatable): the name exactly as written after '--', where * stands for any characters, such as dotnet or node* . Any other program is not run, and the run fails with exit code 1. Without it every program may run. A name is not resolved, so dotnet does not allow ./dotnet.</param>
	public static async Task<int> Run(
		[Argument] string[] command,
		string? snapshot = null,
		double timeout = 60,
		string? cwd = null,
		string[]? env = null,
		string? variant = null,
		string? root = null,
		bool inheritEnv = false,
		string[]? redactEnv = null,
		int maxOutput = 1_000_000,
		string? junit = null,
		bool? githubActions = null,
		string[]? allowCommand = null
	)
	{
		var cli = new ProcessCli(
			new FileSystem(),
			root ?? Directory.GetCurrentDirectory(),
			Console.Out,
			Console.Error,
			ProcessSnapshot.RunAsync,
			Environment.GetEnvironmentVariable
		);
		return await cli.RunAsync(
			Trailing ?? command,
			snapshot,
			timeout,
			cwd,
			env,
			variant,
			CancellationToken.None,
			inheritEnv,
			redactEnv,
			maxOutput,
			junit,
			githubActions,
			allowCommand
		).ConfigureAwait(false);
	}
}
