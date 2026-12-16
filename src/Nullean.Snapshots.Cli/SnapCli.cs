using System.IO.Abstractions;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nullean.ScopedFileSystem;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Cli;

/// <summary>Exit codes, as documented in the README.</summary>
internal static class ExitCode
{
	public const int Ok = 0;
	public const int Pending = 1;
	public const int Usage = 2;
	public const int Io = 3;
}

/// <summary>
/// What each <c>snap</c> command does, over an <see cref="IFileSystem"/> and two writers so tests can run it in
/// process. Reads and writes are scoped to <paramref name="root"/>.
/// </summary>
internal sealed class SnapCli(
	IFileSystem fileSystem,
	string root,
	TextWriter output,
	TextWriter error,
	IReadOnlyDictionary<string, string?>? environment = null,
	HttpMessageHandler? httpHandler = null
)
{
	private static readonly string[] AllowedHiddenFolders = [".snapshots", ".artifacts"];

	private readonly string _root = fileSystem.Path.TrimEndingDirectorySeparator(fileSystem.Path.GetFullPath(root));

	public int Status(bool json) =>
		Run(pending =>
		{
			if (json)
			{
				output.WriteLine(Json(pending));
				return pending.Count == 0 ? ExitCode.Ok : ExitCode.Pending;
			}

			if (pending.Count == 0)
			{
				output.WriteLine("No pending snapshots.");
				return ExitCode.Ok;
			}

			output.WriteLine($"{pending.Count} pending snapshot(s):");
			var width = pending.Max(p => p.Key.Length);
			foreach (var p in pending)
				output.WriteLine($"  {(p.IsNew ? "new    " : "changed")}  {p.Key.PadRight(width)}  .{p.Extension}{(p.Stale ? "  (stale)" : string.Empty)}");
			output.WriteLine("Review with 'snap diff <key>', then 'snap accept <key>' or 'snap reject <key>' (or --all).");
			if (pending.Any(p => p.Stale))
				output.WriteLine(StaleNote(pending.Count(p => p.Stale)));
			return ExitCode.Pending;
		});

	/// <summary>
	/// Writes a self-contained HTML page of what changed (<paramref name="html"/>) and, with <paramref name="prArtifact"/>, publishes it to
	/// the pull request the job runs for. The page has the diff of each pending text snapshot and the pictures of each image snapshot;
	/// nothing is written or published when no snapshot differs. Stale received files are left out: they are output of an earlier run.
	/// Credentials are masked first and pictures are re-encoded (see <see cref="ChangeReportBuilder"/>). The exit code is
	/// <see cref="ExitCode.Ok"/> whether or not there is a report, and a publish that GitHub refuses is a warning, never a failure: pending
	/// snapshots are what <c>snap status</c> reports, and a report is an extra.
	/// </summary>
	public async Task<int> ReportAsync(
		string? html,
		bool images,
		IReadOnlyList<string>? redact,
		bool prArtifact = false,
		string prArtifactName = "snapshots",
		bool dryRun = false,
		CancellationToken cancel = default
	)
	{
		if (string.IsNullOrWhiteSpace(html) && !prArtifact)
		{
			error.WriteLine("Pass --html <file> to write the report, --pr-artifact to publish it to the pull request, or both.");
			return ExitCode.Usage;
		}

		if (dryRun && !prArtifact)
		{
			error.WriteLine("--dry-run goes with --pr-artifact: it says what would be published without publishing.");
			return ExitCode.Usage;
		}

		if (prArtifact && !PullRequestArtifact.IsValidName(prArtifactName))
		{
			error.WriteLine(
				$"Error: '{prArtifactName}' is not a valid artifact name: it starts and ends with a letter or number and holds only letters, numbers, spaces, periods, hyphens and underscores."
			);
			return ExitCode.Usage;
		}

		var env = environment ?? new Dictionary<string, string?>();
		SecretMask mask;
		try
		{
			mask = new SecretMask(redact, env);
		}
		catch (ArgumentException e)
		{
			error.WriteLine("Error: " + e.Message);
			return ExitCode.Usage;
		}

		string? page = null;
		var changed = 0;
		var code = Run(context =>
		{
			var current = context.Pending.Where(p => !p.Stale).ToList();
			var stale = context.Pending.Count - current.Count;
			if (stale > 0)
				output.WriteLine($"Left {stale} stale received file(s) out of the report: they are output of an earlier run. Run the tests again.");
			if (current.Count == 0)
			{
				output.WriteLine("No pending snapshots: no report written.");
				return ExitCode.Ok;
			}

			env.TryGetValue("GITHUB_SERVER_URL", out var server);
			env.TryGetValue("GITHUB_REPOSITORY", out var repository);
			env.TryGetValue("GITHUB_RUN_ID", out var run);
			env.TryGetValue("GITHUB_SHA", out var commit);
			var runUrl = server is { Length: > 0 } && repository is { Length: > 0 } && run is { Length: > 0 }
				? $"{server}/{repository}/actions/runs/{run}"
				: null;
			var provenance = new ReportProvenance(commit, runUrl, ToolVersion());
			var report = new ChangeReportBuilder(context.Fs, _root, mask, images).Build(current, provenance);
			foreach (var warning in report.Warnings)
				error.WriteLine("Skipping " + warning);

			// A value the report masked is hidden from this job's log too, before anything else could print it.
			if (env.TryGetValue("GITHUB_ACTIONS", out var actions) && actions == "true")
			{
				foreach (var value in mask.LogMasks)
					output.WriteLine("::add-mask::" + Reporting.GitHubActionsReport.Escape(value));
			}

			page = HtmlReport.Render(report);
			changed = report.Entries.Count + report.OmittedKeys.Count;
			var summary = $"{report.Entries.Count + report.OmittedKeys.Count} changed snapshot(s){(mask.Count > 0 ? $", {mask.Count} value(s) masked" : "")}";
			if (string.IsNullOrWhiteSpace(html))
			{
				output.WriteLine($"Report built: {summary}.");
				return ExitCode.Ok;
			}

			var path = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(_root, html));
			try
			{
				AtomicFile.Write(fileSystem, path, page);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				error.WriteLine($"Error: {html}: {e.Message}");
				return ExitCode.Io;
			}

			output.WriteLine($"Wrote {html}: {summary}.");
			return ExitCode.Ok;
		});

		var published = false;
		if (code == ExitCode.Ok && page is not null && prArtifact)
			published = await PublishAsync(page, prArtifactName, env, dryRun, cancel).ConfigureAwait(false);
		if (code == ExitCode.Ok)
			WriteOutputs(env, changed, published);
		return code;
	}

	/// <summary>
	/// What a workflow step can read from <c>steps.&lt;id&gt;.outputs</c>: how many snapshots differ and whether a pull request artifact was
	/// published. Both are numbers or booleans, so nothing a snapshot holds reaches the runner's output file.
	/// </summary>
	private void WriteOutputs(IReadOnlyDictionary<string, string?> env, int changed, bool published)
	{
		if (!env.TryGetValue("GITHUB_OUTPUT", out var path) || string.IsNullOrWhiteSpace(path))
			return;
		try
		{
			fileSystem.File.AppendAllText(path, $"changed={changed}\npublished={(published ? "true" : "false")}\n", SnapshotText.Encoding);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			Warn($"The step outputs could not be written to GITHUB_OUTPUT: {e.Message}", env);
		}
	}

	/// <summary>Publishes the page, or says why it did not: every outcome but a refusal to even try is a line, never a failure.</summary>
	private async Task<bool> PublishAsync(string page, string name, IReadOnlyDictionary<string, string?> env, bool dryRun, CancellationToken cancel)
	{
		var target = PullRequestArtifact.Resolve(fileSystem, env, out var reason);
		if (target is null)
		{
			Warn($"No pull request artifact was published: {reason}.", env);
			return false;
		}

		if (dryRun)
		{
			output.WriteLine(
				$"Dry run: would publish '{name}' ({Encoding.UTF8.GetByteCount(page):N0} bytes) to {target.Repository}#{target.Number} at {target.HeadSha[..12]}."
			);
			return false;
		}

		if (!env.TryGetValue("GITHUB_TOKEN", out var token) || string.IsNullOrWhiteSpace(token))
		{
			Warn("No pull request artifact was published: GITHUB_TOKEN is not set. Pass it to the step with 'env: GITHUB_TOKEN: ${{ github.token }}'.", env);
			return false;
		}

		// No redirects: a redirect is the one way the token could be sent somewhere GITHUB_API_URL did not name.
		using var http = new HttpClient(httpHandler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
		var result = await PullRequestArtifact.PublishAsync(http, target, name, page, token, cancel).ConfigureAwait(false);
		if (result.Published)
			output.WriteLine(result.Message);
		else
			Warn($"No pull request artifact was published: {result.Message}.", env);
		return result.Published;
	}

	private void Warn(string message, IReadOnlyDictionary<string, string?> env)
	{
		if (env.TryGetValue("GITHUB_ACTIONS", out var actions) && actions == "true")
			output.WriteLine($"::warning title=snap report::{Reporting.GitHubActionsReport.Escape(message)}");
		else
			error.WriteLine("Warning: " + message);
	}

	private static string ToolVersion() =>
		typeof(SnapCli).Assembly.GetCustomAttributes(
			typeof(System.Reflection.AssemblyInformationalVersionAttribute),
			false
		) is [System.Reflection.AssemblyInformationalVersionAttribute v, ..] ? v.InformationalVersion.Split('+')[0] : "unknown";

	public int Diff(string pattern) =>
		Run((pending, fs) =>
		{
			if (Select(pending, [pattern], all: false) is not { } selected)
				return ExitCode.Usage;
			if (selected.Count > 1)
			{
				error.WriteLine($"'{pattern}' matches {selected.Count} snapshots; diff takes one:");
				foreach (var p in selected)
					error.WriteLine("  " + p.Key);
				return ExitCode.Usage;
			}

			if (selected[0].Stale)
				output.WriteLine(StaleNote(1));
			WriteDiff(fs, selected[0], color: false);
			return ExitCode.Ok;
		});

	public int Accept(IReadOnlyList<string> patterns, bool all, bool includeStale = false) =>
		Run((pending, fs) =>
		{
			if (Select(pending, patterns, all) is not { } selected)
				return ExitCode.Usage;
			// --all does not take a received file that an earlier run left behind: after a mutation run and a revert it holds the
			// mutated output, and accepting it would overwrite a good verified file. By key the person named it, so it is accepted.
			var left = all && !includeStale ? selected.Where(s => s.Stale).ToList() : [];
			if (left.Count > 0)
				selected = [.. selected.Where(s => !s.Stale)];
			else if (selected.Any(s => s.Stale))
				output.WriteLine(StaleNote(selected.Count(s => s.Stale)));
			foreach (var snapshot in selected.Where(s => s.Inline is null))
				AcceptOne(fs, snapshot);
			// An edit that cannot be made leaves its snapshot pending, so the command exits 1 as 'snap status' would.
			var failed = AcceptInline(fs, [.. selected.Where(s => s.Inline is not null)]);
			if (left.Count > 0)
			{
				output.WriteLine($"Left {left.Count} stale received file(s) alone, so --all does not accept output from an earlier run:");
				foreach (var snapshot in left)
					output.WriteLine("  " + snapshot.Key);
				output.WriteLine("Run the tests again, or accept them by key ('snap accept <key>'), or pass --include-stale.");
			}

			return failed == 0 && left.Count == 0 ? ExitCode.Ok : ExitCode.Pending;
		});

	/// <summary>Says what a stale received file is and what to do about it.</summary>
	private static string StaleNote(int count) =>
		$"{count} received file(s) are older than the latest test run of their project, which did not fail them again: they are left over from an earlier run " +
			"(changed code, a filtered run) and may hold output you do not want. Run the tests again before accepting them.";

	public int Reject(IReadOnlyList<string> patterns, bool all) =>
		Run((pending, fs) =>
		{
			if (Select(pending, patterns, all) is not { } selected)
				return ExitCode.Usage;
			foreach (var snapshot in selected)
				RejectOne(fs, snapshot);
			return ExitCode.Ok;
		});

	/// <summary>
	/// Walks through every pending snapshot: its diff, then accept, reject, skip or quit. Exits 1 when snapshots are
	/// left pending, 0 otherwise.
	/// </summary>
	public int Review(ISnapPrompt prompt, bool color, Func<byte[], bool, bool>? draw = null) =>
		Run((pending, fs) =>
		{
			if (pending.Count == 0)
			{
				output.WriteLine("No pending snapshots.");
				return ExitCode.Ok;
			}

			int accepted = 0, rejected = 0, left = pending.Count;
			// Inline snapshots are edited together once the walk is over: accepting one grows the file and moves the lines
			// the next one was recorded at.
			var inline = new List<PendingSnapshot>();
			for (var i = 0; i < pending.Count; i++)
			{
				var snapshot = pending[i];
				output.WriteLine();
				output.WriteLine(
					$"[{i + 1}/{pending.Count}] {(snapshot.IsNew ? "new" : "changed")}  {snapshot.Key}  .{snapshot.Extension}{(snapshot.Stale ? "  (stale: older than the latest test run)" : string.Empty)}"
				);
				WriteDiff(fs, snapshot, color, draw);
				var answer = Ask(prompt);
				if (answer == 'q')
					break;
				if (answer == 'a' && snapshot.Inline is not null)
				{
					inline.Add(snapshot);
				}
				else if (answer == 'a')
				{
					AcceptOne(fs, snapshot);
					accepted++;
					left--;
				}
				else if (answer == 'r')
				{
					RejectOne(fs, snapshot);
					rejected++;
					left--;
				}
			}

			if (inline.Count > 0)
			{
				output.WriteLine();
				var applied = inline.Count - AcceptInline(fs, inline);
				accepted += applied;
				left -= applied;
			}

			output.WriteLine();
			output.WriteLine($"{accepted} accepted, {rejected} rejected, {left} still pending.");
			return left == 0 ? ExitCode.Ok : ExitCode.Pending;
		});

	private static DateTime? StartedAt(string? started) =>
		DateTime.TryParse(
			started,
			System.Globalization.CultureInfo.InvariantCulture,
			System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
			out var when
		) ? when : null;

	/// <summary>
	/// Lists verified files the latest test run did not touch, per the run manifest each project's received folder
	/// keeps. Exits 1 when there are any; <paramref name="delete"/> removes them instead.
	/// </summary>
	public int Orphans(bool json, bool delete) =>
		Run(context =>
		{
			var orphans = new List<(ReceivedRoot Root, string Path, string? Started)>();
			foreach (var root in context.Roots)
			{
				var manifestPath = context.Fs.Path.Combine(root.Directory, RunManifest.FileName);
				if (!context.Fs.File.Exists(manifestPath))
				{
					error.WriteLine($"No run manifest for {root.Project}: run its tests to record which snapshots they use.");
					continue;
				}

				if (!context.Fs.Directory.Exists(root.VerifiedDirectory))
					continue;
				var (touched, started, partial) = RunManifest.Read(context.Fs.File.ReadAllText(manifestPath, SnapshotText.Encoding));
				if (partial is not null)
				{
					error.WriteLine($"The latest run of {root.Project} was partial ({partial}), so its orphans are unknown: run its whole suite to check.");
					continue;
				}

				var runStarted = StartedAt(started);
				foreach (var file in context
					.Fs
					.Directory
					.EnumerateFiles(root.VerifiedDirectory, "*", SearchOption.AllDirectories)
					.Order(StringComparer.Ordinal))
				{
					var name = context.Fs.Path.GetFileName(file);
					if (!name.Contains(SnapshotPath.VerifiedInfix, StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.Ordinal))
						continue;
					// A snapshot written after the run began (an accepted one, a new one) is not one the run left unused.
					if (
						!touched.Contains(SnapshotPath.Relative(context.Fs, root.VerifiedDirectory, file)) &&
						!(runStarted is { } at && context.Fs.File.GetLastWriteTimeUtc(file) >= at)
					)
						orphans.Add((root, file, started));
				}
			}

			if (json)
			{
				output.WriteLine(OrphansJson(orphans.Select(o => (o.Root.Project, o.Path))));
				return orphans.Count == 0 || delete ? Deleted(context.Fs, orphans.Select(o => o.Path), delete, quiet: true) : ExitCode.Pending;
			}

			if (orphans.Count == 0)
			{
				output.WriteLine("No orphaned snapshots.");
				return ExitCode.Ok;
			}

			foreach (var group in orphans.GroupBy(o => o.Root.Project))
			{
				var started = group.First().Started;
				output.WriteLine(
					$"{group.Key}: {group.Count()} verified file(s) the latest run{(started is null ? "" : $" (started {started})")} did not use:"
				);
				foreach (var orphan in group)
					output.WriteLine("  " + Relative(orphan.Path));
			}

			if (!delete)
			{
				output.WriteLine("Run the whole suite first: a filtered run leaves out the snapshots it skipped. 'snap orphans --delete' removes these.");
				return ExitCode.Pending;
			}

			return Deleted(context.Fs, orphans.Select(o => o.Path), delete, quiet: false);
		});

	private int Deleted(IFileSystem fs, IEnumerable<string> paths, bool delete, bool quiet)
	{
		if (!delete)
			return ExitCode.Ok;
		foreach (var path in paths)
		{
			fs.File.Delete(path);
			if (!quiet)
				output.WriteLine("deleted  " + Relative(path));
		}

		return ExitCode.Ok;
	}

	private static char Ask(ISnapPrompt prompt)
	{
		while (true)
		{
			var answer = prompt.Ask("[a]ccept, [r]eject, [s]kip, [q]uit? ");
			if (answer is null)
				return 'q';
			if (answer.Value is 'a' or 'r' or 's' or 'q')
				return answer.Value;
		}
	}

	private void WriteDiff(IFileSystem fs, PendingSnapshot snapshot, bool color, Func<byte[], bool, bool>? draw = null)
	{
		if (snapshot.Inline is { } inline)
		{
			WriteInlineDiff(snapshot, inline, color);
			return;
		}

		var bytes = fs.File.ReadAllBytes(snapshot.ReceivedPath);
		if (SnapshotPath.IsBinary(bytes))
		{
			WriteBinary(fs, snapshot, bytes.Length);
			if (draw is not null)
				DrawBinary(fs, snapshot, bytes, draw);
			return;
		}

		var received = SnapshotText.Normalize(SnapshotText.Encoding.GetString(bytes));
		var verified = snapshot.IsNew ? string.Empty : SnapshotText.Normalize(fs.File.ReadAllText(snapshot.VerifiedPath, SnapshotText.Encoding));
		output.WriteLine("--- " + (snapshot.IsNew ? "(new snapshot, no verified file)" : Relative(snapshot.VerifiedPath)));
		output.WriteLine("+++ " + Relative(snapshot.ReceivedPath));
		foreach (var hunk in LineDiff.Hunks(verified, received))
		{
			foreach (var line in hunk)
				output.WriteLine(color ? Colored(line) : line);
		}
	}

	/// <summary>An inline snapshot's diff: the literal in the test's source against the value the test produced.</summary>
	private void WriteInlineDiff(PendingSnapshot snapshot, InlineRecord record, bool color)
	{
		output.WriteLine($"--- {InlineLocation(snapshot)} ({(snapshot.IsNew ? "inline, new: no expected value" : "inline")})");
		output.WriteLine("+++ " + Relative(snapshot.ReceivedPath));
		var expected = SnapshotText.Normalize(record.Edit.Expected ?? string.Empty);
		foreach (var hunk in LineDiff.Hunks(expected, SnapshotText.Normalize(record.Edit.NewValue)))
		{
			foreach (var line in hunk)
				output.WriteLine(color ? Colored(line) : line);
		}
	}

	private string InlineLocation(PendingSnapshot snapshot) =>
		Relative(snapshot.VerifiedPath) + ":" + snapshot.Inline!.Edit.Line.ToString(System.Globalization.CultureInfo.InvariantCulture);

	/// <summary>
	/// Writes the accepted values into the literals of their test files, one write per file, and removes the received
	/// records of those that were. A snapshot whose literal cannot be rewritten (the file changed since the test ran, the
	/// expected value is not a plain literal, test cases disagree) stays pending with its reason on stderr. Returns how
	/// many stayed pending.
	/// </summary>
	private int AcceptInline(IFileSystem fs, IReadOnlyList<PendingSnapshot> snapshots)
	{
		var refused = 0;
		foreach (var file in snapshots.GroupBy(s => s.VerifiedPath, StringComparer.Ordinal))
		{
			var items = file.ToList();
			var errors = new string?[items.Count];
			if (!file.Key.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !fs.File.Exists(file.Key))
			{
				Array.Fill(errors, $"{Relative(file.Key)} is not a C# file that exists.");
			}
			else
			{
				var bytes = fs.File.ReadAllBytes(file.Key);
				var hash = InlineSnapshotSource.Hash(bytes);
				var text = InlineSnapshotSource.ReadText(bytes, out var bom);
				var changed = items.Select(i => i.Inline!.SourceHash is not null && i.Inline.SourceHash != hash).ToArray();
				var eligible = Enumerable.Range(0, items.Count).Where(i => !changed[i]).ToList();
				var rewrite = InlineSnapshotSource.Rewrite(text, [.. eligible.Select(i => items[i].Inline!.Edit)]);
				for (var i = 0; i < items.Count; i++)
					errors[i] = changed[i] ? "the file changed since the test ran; run the tests again." : rewrite.Errors[eligible.IndexOf(i)];
				if (errors.Any(e => e is null))
					AtomicFile.Write(fs, file.Key, InlineSnapshotSource.ToBytes(rewrite.Source, bom));
			}

			for (var i = 0; i < items.Count; i++)
			{
				if (errors[i] is { } reason)
				{
					refused++;
					error.WriteLine($"not accepted  {items[i].Key}  ({InlineLocation(items[i])}): {reason}");
					continue;
				}

				DeleteReceived(fs, items[i]);
				output.WriteLine($"accepted  {items[i].Key}  -> {InlineLocation(items[i])}");
			}
		}

		return refused;
	}

	/// <summary>A binary snapshot has no line diff: its paths, sizes and attachments (a diff image) instead.</summary>
	private void WriteBinary(IFileSystem fs, PendingSnapshot snapshot, long receivedLength)
	{
		output.WriteLine(
			"--- " +
				(snapshot.IsNew
					? "(new snapshot, no verified file)"
					: $"{Relative(snapshot.VerifiedPath)}  ({Bytes(fs.FileInfo.New(snapshot.VerifiedPath).Length)})")
		);
		output.WriteLine($"+++ {Relative(snapshot.ReceivedPath)}  ({Bytes(receivedLength)})");
		output.WriteLine("Binary snapshot: no line diff, open the files to compare.");
		foreach (var attachment in Attachments(fs, snapshot))
			output.WriteLine("    " + Relative(attachment));
	}

	/// <summary>
	/// Shows a PNG snapshot's picture where the terminal can: the zoom of its diff if the test wrote one, else the diff image, else
	/// (a new snapshot, or images of different sizes) the received image itself. Never anything else, and never a failure: drawing is
	/// a help to the reader.
	/// </summary>
	private void DrawBinary(IFileSystem fs, PendingSnapshot snapshot, byte[] received, Func<byte[], bool, bool> draw)
	{
		var attachments = Attachments(fs, snapshot);
		var zoom = attachments.FirstOrDefault(a => a.EndsWith("-zoom.png", StringComparison.Ordinal));
		var diff = attachments.FirstOrDefault(a => a.EndsWith("-diff.png", StringComparison.Ordinal));
		var picture = zoom ?? diff;
		var png = picture is null ? received : fs.File.ReadAllBytes(picture);
		if (!png.AsSpan().StartsWith(PngSignature))
			return;
		if (draw(png, zoom is not null && picture == zoom))
			output.WriteLine();
	}

	private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

	private static string Bytes(long length) => length.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " bytes";

	/// <summary>Files written next to the received file for it, such as <c>X.received-diff.png</c>.</summary>
	private static List<string> Attachments(IFileSystem fs, PendingSnapshot snapshot)
	{
		var directory = fs.Path.GetDirectoryName(snapshot.ReceivedPath)!;
		var name = fs.Path.GetFileName(snapshot.ReceivedPath);
		return [.. fs.Directory.EnumerateFiles(directory).Where(f => SnapshotPath.IsAttachmentOf(fs.Path.GetFileName(f), name)).Order(StringComparer.Ordinal)];
	}

	// Only the interactive review colours its output, and only on a terminal: messages and other commands stay plain.
	private static string Colored(string line) => line switch
	{
		['-', ..] => "\u001b[31m" + line + "\u001b[0m",
		['+', ..] => "\u001b[32m" + line + "\u001b[0m",
		['@', '@', ..] => "\u001b[36m" + line + "\u001b[0m",
		_ => line,
	};

	/// <summary>
	/// Text is normalised on the way in; a binary snapshot (a NUL in its first 8000 bytes, as git decides) is copied
	/// byte for byte, since normalising line endings would corrupt it.
	/// </summary>
	private void AcceptOne(IFileSystem fs, PendingSnapshot snapshot)
	{
		// An inline record is JSON about an edit; copying it over its target would destroy the test's source.
		if (snapshot.Inline is not null)
			throw new InvalidOperationException($"{snapshot.Key} is an inline snapshot; it is accepted with AcceptInline.");
		var bytes = fs.File.ReadAllBytes(snapshot.ReceivedPath);
		if (SnapshotPath.IsBinary(bytes))
			AtomicFile.Write(fs, snapshot.VerifiedPath, bytes.AsMemory());
		else
			AtomicFile.Write(fs, snapshot.VerifiedPath, SnapshotText.Normalize(SnapshotText.Encoding.GetString(bytes)));
		DeleteReceived(fs, snapshot);
		output.WriteLine($"accepted  {snapshot.Key}  -> {Relative(snapshot.VerifiedPath)}");
	}

	private void RejectOne(IFileSystem fs, PendingSnapshot snapshot)
	{
		DeleteReceived(fs, snapshot);
		output.WriteLine($"rejected  {snapshot.Key}");
	}

	private static void DeleteReceived(IFileSystem fs, PendingSnapshot snapshot)
	{
		foreach (var attachment in Attachments(fs, snapshot))
			fs.File.Delete(attachment);
		fs.File.Delete(snapshot.ReceivedPath);
	}

	private int Run(Func<IReadOnlyList<PendingSnapshot>, int> command) => Run((pending, _) => command(pending));

	private int Run(Func<IReadOnlyList<PendingSnapshot>, IFileSystem, int> command) => Run(context => command(context.Pending, context.Fs));

	private sealed record RunContext(IFileSystem Fs, IReadOnlyList<ReceivedRoot> Roots, IReadOnlyList<PendingSnapshot> Pending);

	/// <summary>
	/// Runs a command over the pending snapshots, through a file system scoped to the root: nothing outside it is read
	/// or written. A received folder whose marker points outside the root is skipped with a warning.
	/// </summary>
	private int Run(Func<RunContext, int> command)
	{
		try
		{
			if (!fileSystem.Directory.Exists(_root))
			{
				error.WriteLine($"Root '{_root}' does not exist.");
				return ExitCode.Usage;
			}

			var scoped = Scoped(_root);
			var discovery = new SnapshotDiscovery(scoped);
			var roots = new List<ReceivedRoot>();
			foreach (var found in discovery.FindRoots(_root))
			{
				if (IsSameOrInside(found.VerifiedDirectory, _root))
					roots.Add(found);
				else
					error.WriteLine($"Skipping {Relative(found.Directory)}: its verified folder {found.VerifiedDirectory} is outside {_root}. Pass --root.");
			}

			var pending = discovery.Find(roots, (file, why) => error.WriteLine($"Skipping {Relative(file)}: {why}"));
			return command(new RunContext(scoped, roots, [.. pending.Where(UsableInline)]));
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
		{
			error.WriteLine("Error: " + e.Message);
			return ExitCode.Io;
		}
	}

	/// <summary>An inline snapshot whose test file is outside the root is skipped with a warning, as a marker's verified folder is.</summary>
	private bool UsableInline(PendingSnapshot snapshot)
	{
		if (snapshot.Inline is null || IsSameOrInside(snapshot.VerifiedPath, _root))
			return true;
		error.WriteLine($"Skipping {snapshot.Key}: its test file {snapshot.VerifiedPath} is outside {_root}. Pass --root.");
		return false;
	}

	/// <summary>
	/// Picks the snapshots the patterns name: a full key, a unique suffix that starts at a <c>/</c>, or a glob
	/// (<c>*</c> within a segment, <c>**</c> across them) matched against the key or a suffix of it.
	/// </summary>
	internal IReadOnlyList<PendingSnapshot>? Select(IReadOnlyList<PendingSnapshot> pending, IReadOnlyList<string> patterns, bool all)
	{
		if (all)
		{
			if (patterns.Count > 0)
			{
				error.WriteLine("Pass keys or --all, not both.");
				return null;
			}

			return pending;
		}

		if (patterns.Count == 0)
		{
			error.WriteLine("Pass one or more keys, or --all. 'snap status' lists them.");
			return null;
		}

		var selected = new List<PendingSnapshot>();
		foreach (var pattern in patterns)
		{
			var matches = Matches(pending, pattern.Replace('\\', '/').Trim('/'));
			if (matches.Count == 0)
			{
				error.WriteLine($"No pending snapshot matches '{pattern}'. 'snap status' lists them.");
				return null;
			}

			if (!IsGlob(pattern) && matches.Select(m => m.Key).Distinct(StringComparer.Ordinal).Count() > 1)
			{
				error.WriteLine($"'{pattern}' is ambiguous; it matches:");
				foreach (var m in matches)
					error.WriteLine("  " + m.Key);
				return null;
			}

			selected.AddRange(matches.Where(m => !selected.Contains(m)));
		}

		return selected;
	}

	private static List<PendingSnapshot> Matches(IReadOnlyList<PendingSnapshot> pending, string pattern)
	{
		if (IsGlob(pattern))
		{
			var regex = new Regex("(^|/)" + Glob(pattern) + "$", RegexOptions.CultureInvariant);
			return [.. pending.Where(p => regex.IsMatch(p.Key))];
		}

		var exact = pending.Where(p => p.Key == pattern).ToList();
		return exact.Count > 0 ? exact : [.. pending.Where(p => p.Key.EndsWith("/" + pattern, StringComparison.Ordinal))];
	}

	internal static bool IsGlob(string pattern) => pattern.AsSpan().IndexOfAny('*', '?') >= 0;

	internal static string Glob(string pattern)
	{
		var regex = new StringBuilder();
		for (var i = 0; i < pattern.Length; i++)
		{
			switch (pattern[i])
			{
				case '*' when i + 1 < pattern.Length && pattern[i + 1] == '*':
					regex.Append(".*");
					i++;
					break;
				case '*':
					regex.Append("[^/]*");
					break;
				case '?':
					regex.Append("[^/]");
					break;
				default:
					regex.Append(Regex.Escape(pattern[i].ToString()));
					break;
			}
		}

		return regex.ToString();
	}

	private string Json(IReadOnlyList<PendingSnapshot> pending)
	{
		using var buffer = new MemoryStream();
		using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
		{
			json.WriteStartArray();
			foreach (var p in pending)
			{
				json.WriteStartObject();
				json.WriteString("key", p.Key);
				json.WriteString("ext", p.Extension);
				json.WriteString("state", p.IsNew ? "new" : "changed");
				if (p.IsNew || p.Inline is not null)
					json.WriteNull("verified");
				else
					json.WriteString("verified", Relative(p.VerifiedPath));
				json.WriteString("received", Relative(p.ReceivedPath));
				if (p.Stale)
					json.WriteBoolean("stale", true);
				if (p.Inline is not null)
					json.WriteString("source", InlineLocation(p));
				json.WriteEndObject();
			}

			json.WriteEndArray();
		}

		return Encoding.UTF8.GetString(buffer.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal);
	}

	private string OrphansJson(IEnumerable<(string Project, string Path)> orphans)
	{
		using var buffer = new MemoryStream();
		using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
		{
			json.WriteStartArray();
			foreach (var (project, path) in orphans)
			{
				json.WriteStartObject();
				json.WriteString("project", project);
				json.WriteString("verified", Relative(path));
				json.WriteEndObject();
			}

			json.WriteEndArray();
		}

		return Encoding.UTF8.GetString(buffer.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal);
	}

	private string Relative(string path) => SnapshotPath.Relative(fileSystem, _root, path);

	private ScopedFileSystem.ScopedFileSystem Scoped(string scopeRoot) =>
		new(
			fileSystem,
			new ScopedFileSystemOptions(scopeRoot)
			{
				AllowedHiddenFolderNames = AllowedHiddenFolders,
				AllowedHiddenFileNames = [ReceivedMarker.FileName, RunManifest.FileName],
			}
		);

	private bool IsSameOrInside(string path, string root)
	{
		var relative = fileSystem.Path.GetRelativePath(root, path);
		return relative == "." || (!relative.StartsWith("..", StringComparison.Ordinal) && !fileSystem.Path.IsPathRooted(relative));
	}
}
