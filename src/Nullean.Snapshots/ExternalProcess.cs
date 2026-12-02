using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Nullean.Snapshots;

/// <summary>An external program to run: the executable and its arguments as a list, never one shell string.</summary>
/// <param name="FileName">The executable, looked up on the <c>PATH</c> when it has no directory.</param>
/// <param name="Arguments">Each argument as the program receives it. No shell runs, so no quoting, globbing or expansion applies.</param>
public sealed record ExternalCommand(string FileName, IReadOnlyList<string> Arguments)
{
	/// <summary>The folder to run in; the current folder when <see langword="null"/>.</summary>
	public string? WorkingDirectory { get; init; }

	/// <summary>Variables to set (or, with a <see langword="null"/> value, remove) on top of this process's environment.</summary>
	public IReadOnlyDictionary<string, string?>? Environment { get; init; }

	/// <summary>How long the program may run before its process tree is killed. Defaults to 60 seconds.</summary>
	public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

	/// <summary>Text to write to the program's standard input, which is closed after it. Nothing by default.</summary>
	public string? Input { get; init; }
}

/// <summary>What an external program did.</summary>
/// <param name="Command">The command that ran.</param>
/// <param name="ExitCode">The exit code; <see langword="null"/> when the program never started or was killed on its timeout.</param>
/// <param name="StandardOutput">Everything it wrote to standard output, decoded as UTF-8.</param>
/// <param name="StandardError">Everything it wrote to standard error, decoded as UTF-8.</param>
/// <param name="TimedOut">Whether the timeout killed it.</param>
/// <param name="StartFailure">Why it could not start, such as a missing executable; <see langword="null"/> when it started.</param>
public sealed record ExternalResult(
	ExternalCommand Command,
	int? ExitCode,
	string StandardOutput,
	string StandardError,
	bool TimedOut,
	string? StartFailure = null
)
{
	/// <summary>
	/// The result as snapshot text: the command line as a heading, the exit code (or why there is none), then stdout and
	/// stderr when they are not empty.
	/// </summary>
	/// <remarks>
	/// <code>
	/// ## openssl s_client -connect localhost:443 -tls1_2
	/// exit: 0
	///
	/// --- stdout
	/// Protocol  : TLSv1.2
	/// </code>
	/// Raw output of most tools carries timestamps, ids and addresses. Reduce it to what you mean to pin with
	/// <see cref="ExternalSnapshot.Render"/>, or scrub it with the snapshot options.
	/// </remarks>
	public string Render() => ExternalSnapshot.Render(this);
}

/// <summary>Runs a program and pins what it did like any other snapshot.</summary>
public static class ExternalSnapshot
{
	/// <summary>The <c>.external</c> format: plain text compared line by line.</summary>
	public static SnapshotFormat Format { get; } = new ExternalSnapshotFormat();

	/// <summary>
	/// Runs <paramref name="command"/> with its arguments as a list, captures stdout, stderr and the exit code, and
	/// returns them. A non-zero exit code is a result, not an error. When the timeout passes, the program and every
	/// process it started are killed and the result says so. Cancelling <paramref name="cancellationToken"/> kills them
	/// too and throws.
	/// </summary>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	public static async Task<ExternalResult> RunAsync(ExternalCommand command, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(command);
		ArgumentException.ThrowIfNullOrWhiteSpace(command.FileName);
		if (command.Timeout <= TimeSpan.Zero)
			throw new ArgumentException("The timeout must be positive.", nameof(command));

		var start = new ProcessStartInfo(command.FileName)
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			RedirectStandardInput = true,
			UseShellExecute = false,
			CreateNoWindow = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8,
		};
		foreach (var argument in command.Arguments)
			start.ArgumentList.Add(argument);
		if (command.WorkingDirectory is { Length: > 0 } directory)
			start.WorkingDirectory = directory;
		foreach (var (name, value) in command.Environment ?? new Dictionary<string, string?>())
		{
			if (value is null)
				start.Environment.Remove(name);
			else
				start.Environment[name] = value;
		}

		using var process = new Process { StartInfo = start };
		try
		{
			process.Start();
		}
		catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
		{
			return new ExternalResult(command, null, string.Empty, string.Empty, false, e.Message);
		}

		var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
		var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
		try
		{
			// A program that does not read its input may exit before this finishes writing: not a failure.
			if (command.Input is { } input)
				await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
			process.StandardInput.Close();
		}
		catch (IOException) { }

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(command.Timeout);
		var timedOut = false;
		try
		{
			await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			Kill(process);
			if (cancellationToken.IsCancellationRequested)
				throw;
			timedOut = true;
		}

		// Descendants that outlive the program can hold the pipes open: wait for them, but not forever.
		await Task.WhenAny(Task.WhenAll(output, error), Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None)).ConfigureAwait(false);
		var stdout = output.IsCompletedSuccessfully ? output.Result : string.Empty;
		var stderr = error.IsCompletedSuccessfully ? error.Result : string.Empty;
		return new ExternalResult(command, timedOut ? null : process.ExitCode, stdout, stderr, timedOut);
	}

	private static void Kill(Process process)
	{
		try
		{
			process.Kill(entireProcessTree: true);
			process.WaitForExit(TimeSpan.FromSeconds(5));
		}
		catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
		{
			// Already gone.
		}
	}

	/// <summary>Renders <paramref name="result"/> as snapshot text. See <see cref="ExternalResult.Render"/>.</summary>
	/// <param name="result">What the program did.</param>
	/// <param name="reduce">
	/// Turns each of stdout and stderr into the text to pin, such as a summary of the lines that matter; the output as it
	/// is when <see langword="null"/>.
	/// </param>
	public static string Render(ExternalResult result, Func<string, string>? reduce = null)
	{
		ArgumentNullException.ThrowIfNull(result);
		var text = new StringBuilder();
		text.Append("## ").Append(CommandLine(result.Command)).Append('\n');
		if (result.StartFailure is not null)
			text.Append("status: could not start\n");
		else if (result.TimedOut)
			text.Append(CultureInfo.InvariantCulture, $"status: timed out after {result.Command.Timeout.TotalSeconds:0.###}s\n");
		else
			text.Append(CultureInfo.InvariantCulture, $"exit: {result.ExitCode}\n");
		Section(text, "stdout", reduce is null ? result.StandardOutput : reduce(result.StandardOutput));
		Section(text, "stderr", reduce is null ? result.StandardError : reduce(result.StandardError));
		return text.ToString();
	}

	private static void Section(StringBuilder text, string name, string content)
	{
		content = content.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
		if (content.Length == 0)
			return;
		text.Append("\n--- ").Append(name).Append('\n').Append(content).Append('\n');
	}

	private static string CommandLine(ExternalCommand command) => string.Join(' ', new[] { command.FileName }.Concat(command.Arguments).Select(Quote));

	private static string Quote(string value) =>
		value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c is '"' or '\\')
			? value
			: "\"" + value
				.Replace("\\", "\\\\", StringComparison.Ordinal)
				.Replace("\"", "\\\"", StringComparison.Ordinal)
				.Replace("\n", "\\n", StringComparison.Ordinal)
				.Replace("\r", "\\r", StringComparison.Ordinal) + "\"";
}

internal sealed class ExternalSnapshotFormat : SnapshotFormat
{
	public override string Name => "External";

	public override string Extension => "external";

	public override SnapshotComparison Compare(string verified, string actual) =>
		string.Equals(verified, actual, StringComparison.Ordinal)
			? SnapshotComparison.Match
			: new SnapshotComparison(false, LineDiff.Hunks(verified, actual, LineDiff.DefaultContext));
}
