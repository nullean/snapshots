using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Nullean.Snapshots;

/// <summary>An external program to run: the executable and its arguments as a list, never one shell string.</summary>
/// <param name="FileName">The executable, looked up on the <c>PATH</c> when it has no directory.</param>
/// <param name="Arguments">Each argument as the program receives it. No shell runs, so no quoting, globbing or expansion applies.</param>
public sealed record ProcessCommand(string FileName, IReadOnlyList<string> Arguments)
{
	/// <summary>The folder to run in; the current folder when <see langword="null"/>.</summary>
	public string? WorkingDirectory { get; init; }

	/// <summary>
	/// Variables to set (or, with a <see langword="null"/> value, remove). The program starts with a small baseline
	/// (<c>PATH</c>, <c>HOME</c>, the temp folders, the locale and, on Windows, the system folders) plus these, not with this
	/// process's environment: see <see cref="InheritEnvironment"/>.
	/// </summary>
	public IReadOnlyDictionary<string, string?>? Environment { get; init; }

	/// <summary>
	/// Whether the program gets this process's whole environment. <see langword="false"/> by default, so a CI token or a cloud
	/// key in the environment is not visible to the program, and cannot end up in a snapshot or a log, unless it is passed in
	/// <see cref="Environment"/>.
	/// </summary>
	public bool InheritEnvironment { get; init; }

	/// <summary>
	/// Values to replace with <c>&lt;redacted&gt;</c> in the command line, stdout and stderr. The values of
	/// <see cref="Environment"/> entries whose names look like secrets (token, secret, password, key, auth, credential, cookie,
	/// session) are redacted too, as are those of the same kind of variables in this process's environment when
	/// <see cref="InheritEnvironment"/> is set.
	/// </summary>
	public IReadOnlyList<string>? Redact { get; init; }

	/// <summary>
	/// The most characters kept of each of stdout and stderr; the rest is read and dropped, and the snapshot says so.
	/// Defaults to 1,000,000.
	/// </summary>
	public int MaxOutput { get; init; } = 1_000_000;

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
public sealed record ProcessResult(
	ProcessCommand Command,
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
	/// <see cref="ProcessSnapshot.Render"/>, or scrub it with the snapshot options.
	/// </remarks>
	public string Render() => ProcessSnapshot.Render(this);
}

/// <summary>Runs a program and pins what it did like any other snapshot.</summary>
public static class ProcessSnapshot
{
	/// <summary>The <c>.process</c> format: plain text compared line by line.</summary>
	public static SnapshotFormat Format { get; } = new ProcessSnapshotFormat();

	/// <summary>
	/// Runs <paramref name="command"/> with its arguments as a list, captures stdout, stderr and the exit code, and
	/// returns them. A non-zero exit code is a result, not an error. When the timeout passes, the program and every
	/// process it started are killed and the result says so. Cancelling <paramref name="cancellationToken"/> kills them
	/// too and throws.
	/// </summary>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	public static async Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(command);
		ArgumentException.ThrowIfNullOrWhiteSpace(command.FileName);
		if (command.Timeout <= TimeSpan.Zero)
			throw new ArgumentException("The timeout must be positive.", nameof(command));
		if (command.MaxOutput <= 0)
			throw new ArgumentException("MaxOutput must be positive.", nameof(command));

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
		if (!command.InheritEnvironment)
		{
			start.Environment.Clear();
			foreach (var name in BaselineVariables)
				if (System.Environment.GetEnvironmentVariable(name) is { } inherited)
					start.Environment[name] = inherited;
		}

		foreach (var (name, value) in command.Environment ?? new Dictionary<string, string?>())
		{
			if (value is null)
				start.Environment.Remove(name);
			else
				start.Environment[name] = value;
		}

		var secrets = SecretValues(command);
		var shown = command with { Arguments = [.. command.Arguments.Select(a => RedactText(a, secrets))] };
		using var process = new Process { StartInfo = start };
		try
		{
			process.Start();
		}
		catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
		{
			return new ProcessResult(shown, null, string.Empty, string.Empty, false, RedactText(e.Message, secrets));
		}

		var output = ReadCappedAsync(process.StandardOutput, command.MaxOutput);
		var error = ReadCappedAsync(process.StandardError, command.MaxOutput);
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
		var stdout = output.IsCompletedSuccessfully ? Finish(output.Result, command.MaxOutput, secrets) : string.Empty;
		var stderr = error.IsCompletedSuccessfully ? Finish(error.Result, command.MaxOutput, secrets) : string.Empty;
		return new ProcessResult(shown, timedOut ? null : process.ExitCode, stdout, stderr, timedOut);
	}

	private const string Redacted = "<redacted>";

	// What a program needs to find its tools and temp files, none of it a secret.
	private static readonly string[] BaselineVariables =
	[
		"PATH",
		"HOME",
		"USERPROFILE",
		"TMPDIR",
		"TMP",
		"TEMP",
		"LANG",
		"LC_ALL",
		"LC_CTYPE",
		"TZ",
		"SystemRoot",
		"SystemDrive",
		"ComSpec",
		"PATHEXT",
		"windir",
	];

	private static readonly string[] SecretNameParts =
	[
		"TOKEN",
		"SECRET",
		"PASSWORD",
		"PASSWD",
		"PASSPHRASE",
		"CREDENTIAL",
		"APIKEY",
		"API_KEY",
		"PRIVATE_KEY",
		"AUTH",
		"BEARER",
		"COOKIE",
		"SESSION"
	];

	private static bool LooksSecret(string name) =>
		name.EndsWith("KEY", StringComparison.OrdinalIgnoreCase) || SecretNameParts.Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase));

	// Longest first, so a secret that contains another is replaced whole. Values shorter than 4 characters found by name are
	// skipped: replacing "1" would wreck the output and hide nothing.
	private static List<string> SecretValues(ProcessCommand command)
	{
		var values = new HashSet<string>(StringComparer.Ordinal);
		foreach (var value in command.Redact ?? [])
			if (!string.IsNullOrEmpty(value))
				values.Add(value);
		foreach (var (name, value) in command.Environment ?? new Dictionary<string, string?>())
			if (value is { Length: >= 4 } && LooksSecret(name))
				values.Add(value);
		if (command.InheritEnvironment)
			foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
				if (entry.Key is string name && entry.Value is string { Length: >= 4 } value && LooksSecret(name))
					values.Add(value);
		return [.. values.OrderByDescending(v => v.Length)];
	}

	private static string RedactText(string text, List<string> secrets)
	{
		foreach (var secret in secrets)
			text = text.Replace(secret, Redacted, StringComparison.Ordinal);
		return text;
	}

	// Reads the whole stream so the program never blocks on a full pipe, but keeps only the first max characters.
	private static async Task<(string Text, bool Truncated)> ReadCappedAsync(TextReader reader, int max)
	{
		var kept = new StringBuilder();
		var truncated = false;
		var buffer = new char[8192];
		int read;
		while ((read = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false)) > 0)
		{
			var take = Math.Min(read, max - kept.Length);
			kept.Append(buffer, 0, take);
			truncated |= take < read;
		}

		return (kept.ToString(), truncated);
	}

	// A secret cut in two by the limit would leave its first half: drop as many characters as the longest secret has, then redact.
	private static string Finish((string Text, bool Truncated) read, int max, List<string> secrets)
	{
		var text = read.Text;
		if (read.Truncated && secrets.Count > 0)
			text = text[..Math.Max(0, text.Length - (secrets[0].Length - 1))];
		text = RedactText(text, secrets);
		return read.Truncated ? text + "\n[output truncated at " + max.ToString(CultureInfo.InvariantCulture) + " characters]" : text;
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

	/// <summary>Renders <paramref name="result"/> as snapshot text. See <see cref="ProcessResult.Render"/>.</summary>
	/// <param name="result">What the program did.</param>
	/// <param name="reduce">
	/// Turns each of stdout and stderr into the text to pin, such as a summary of the lines that matter; the output as it
	/// is when <see langword="null"/>.
	/// </param>
	public static string Render(ProcessResult result, Func<string, string>? reduce = null)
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

	private static string CommandLine(ProcessCommand command) => string.Join(' ', new[] { command.FileName }.Concat(command.Arguments).Select(Quote));

	private static string Quote(string value) =>
		value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c is '"' or '\\')
			? value
			: "\"" + value
				.Replace("\\", "\\\\", StringComparison.Ordinal)
				.Replace("\"", "\\\"", StringComparison.Ordinal)
				.Replace("\n", "\\n", StringComparison.Ordinal)
				.Replace("\r", "\\r", StringComparison.Ordinal) + "\"";
}

internal sealed class ProcessSnapshotFormat : SnapshotFormat
{
	public override string Name => "Process";

	public override string Extension => "process";

	public override SnapshotComparison Compare(string verified, string actual) =>
		string.Equals(verified, actual, StringComparison.Ordinal)
			? SnapshotComparison.Match
			: new SnapshotComparison(false, LineDiff.Hunks(verified, actual, LineDiff.DefaultContext));
}
