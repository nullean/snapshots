using System.IO.Abstractions;
using Nullean.Argh;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// <c>snap external run</c>: runs a program with an explicit argument list and compares what it did (exit code, stdout,
/// stderr) with the verified snapshot named by <c>--snapshot</c>, as a test would. It writes received files like a test,
/// but never accepts and never writes the run manifest.
/// </summary>
/// <param name="fileSystem">The file system, a mock in tests.</param>
/// <param name="root">The folder <c>--snapshot</c> and <c>--cwd</c> are relative to.</param>
/// <param name="output">Where results go.</param>
/// <param name="error">Where usage errors go.</param>
/// <param name="run">Runs the command; the process runner in the CLI, a fake in tests.</param>
/// <param name="getVariable">Reads environment variables.</param>
internal sealed class ExternalCli(
	IFileSystem fileSystem,
	string root,
	TextWriter output,
	TextWriter error,
	Func<ExternalCommand, CancellationToken, Task<ExternalResult>> run,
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
		CancellationToken cancellationToken
	)
	{
		if (command.Count == 0)
		{
			error.WriteLine("Error: name the command to run, after '--': snap external run --snapshot <file> -- <command> [args...].");
			return ExitCode.Usage;
		}

		if (string.IsNullOrWhiteSpace(snapshot))
		{
			error.WriteLine("Error: --snapshot names where the result is pinned, such as tests/Shop.Tests/external/tls12.external.");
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
				$"{SnapshotEnvironment.AcceptVariable} is ignored: 'snap external run' never accepts. Review with 'snap review' or accept with 'snap accept'."
			);

		var projects = new SnapshotProjectResolver(fileSystem);
		var engine = new SnapshotEngine(
			fileSystem,
			k => k == SnapshotEnvironment.AcceptVariable ? null : getVariable(k),
			() => null,
			(site, _) => JourneyCli.WithArtifactsReceived(fileSystem, projects.FromCallerFile(site.FilePath))
		);
		var file = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(_root, snapshot));
		var result = await run(
			new ExternalCommand(command[0], [.. command.Skip(1)])
			{
				Timeout = TimeSpan.FromSeconds(timeoutSeconds),
				WorkingDirectory = cwd is null ? null : fileSystem.Path.GetFullPath(fileSystem.Path.Combine(_root, cwd)),
				Environment = variables.Count == 0 ? null : variables,
			},
			cancellationToken
		).ConfigureAwait(false);
		SnapshotResult compared;
		try
		{
			compared = engine.MatchFile(result.Render(), ExternalSnapshot.Format, file, null, null, variant);
		}
		catch (ArgumentException e)
		{
			error.WriteLine($"Error: --snapshot: {e.Message}");
			return ExitCode.Usage;
		}

		if (compared.Passed)
			output.WriteLine($"ok   {compared.Key}");
		else
		{
			output.WriteLine(compared.FailureMessage);
			output.WriteLine();
			return ExitCode.Pending;
		}

		return ExitCode.Ok;
	}
}

/// <summary>Run an external program and pin what it did.</summary>
internal sealed class ExternalCommands
{
	/// <summary>The program and arguments after '--', which the parser cannot read; set by Program before it runs.</summary>
	internal static string[]? Trailing { get; set; }

	/// <summary>
	/// Run a program with an explicit argument list (no shell) and compare its exit code, stdout and stderr with the
	/// verified snapshot given by --snapshot, as a test does. Put the command after '--' (without it the command's own arguments cannot start with a dash): snap external run --snapshot
	/// tests/Shop.Tests/external/tls12.external -- openssl s_client -tls1_2. A non-zero exit code of the program is
	/// pinned, not a failure; output that varies run to run must be reduced by the command itself (for example a wrapper
	/// script that prints a summary). On the timeout the program's process tree is killed and the result says so. Writes
	/// received files for 'snap review'; never accepts. Exit codes: 0 matches, 1 differs, 2 usage.
	/// </summary>
	/// <param name="command">The program and its arguments, after '--'.</param>
	/// <param name="snapshot">Where the result is pinned: a path in a test project, relative to the root; its name keys the verified file, e.g. tests/Shop.Tests/external/tls12.external. Required.</param>
	/// <param name="timeout">Seconds the program may run before it is killed. Default: 60.</param>
	/// <param name="cwd">The folder to run the program in, relative to the root. Defaults to the root.</param>
	/// <param name="env">An environment variable for the program as name=value (repeatable).</param>
	/// <param name="variant">Compare with {name}.{variant}.verified.external, for output that differs per environment.</param>
	/// <param name="root">The folder --snapshot and --cwd are relative to. Defaults to the current folder.</param>
	public static async Task<int> Run(
		[Argument] string[] command,
		string? snapshot = null,
		double timeout = 60,
		string? cwd = null,
		string[]? env = null,
		string? variant = null,
		string? root = null
	)
	{
		var cli = new ExternalCli(
			new FileSystem(),
			root ?? Directory.GetCurrentDirectory(),
			Console.Out,
			Console.Error,
			ExternalSnapshot.RunAsync,
			Environment.GetEnvironmentVariable
		);
		return await cli.RunAsync(Trailing ?? command, snapshot, timeout, cwd, env, variant, CancellationToken.None).ConfigureAwait(false);
	}
}
