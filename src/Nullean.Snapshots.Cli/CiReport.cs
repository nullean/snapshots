using System.IO.Abstractions;
using Nullean.HttpFileParser;
using Nullean.Snapshots.Differences;
using Nullean.Snapshots.Http;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// What a command reports to CI besides its own output: a JUnit file (<c>--junit</c>) and, when <c>--github-actions</c> is on or
/// <c>GITHUB_ACTIONS</c> says so, annotations and the step summary. Collects <see cref="CheckResult"/>s while the command runs and
/// writes everything once at the end. Reporting never changes a result: only a JUnit file that cannot be written changes the exit
/// code, to <see cref="ExitCode.Io"/>, because the artifact the workflow expects is missing.
/// </summary>
internal sealed class CiReport(
	IFileSystem fileSystem,
	string root,
	TextWriter output,
	TextWriter error,
	Func<string, string?> getVariable,
	string? junit,
	bool? githubActions,
	ReportSpec spec,
	string suite
)
{
	private readonly List<CheckResult> _results = [];

	/// <summary>Annotations and the step summary are on: as asked for, else when the process runs in a GitHub Actions job.</summary>
	public bool GitHubActions => githubActions ?? (getVariable("GITHUB_ACTIONS") == "true");

	/// <summary>Whether anything is reported, so a command can skip building results nobody reads.</summary>
	public bool Active => junit is not null || GitHubActions;

	public void Add(IEnumerable<CheckResult> results) => _results.AddRange(results);

	/// <summary>Writes the reports and returns the exit code: <paramref name="exit"/>, or <see cref="ExitCode.Io"/> when the JUnit file could not be written.</summary>
	public int Finish(int exit, string? target = null, string? details = null)
	{
		if (junit is not null)
		{
			try
			{
				JUnitReport.Write(fileSystem, fileSystem.Path.GetFullPath(fileSystem.Path.Combine(root, junit)), JUnitReport.Render(suite, _results));
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				error.WriteLine($"Error: {junit}: {e.Message}");
				exit = Math.Max(exit, ExitCode.Io);
			}
		}

		if (!GitHubActions || _results.Count == 0)
			return exit;
		foreach (var line in GitHubActionsReport.Annotations(spec, _results, getVariable("GITHUB_WORKSPACE")))
			output.WriteLine(line);
		StepSummaryFile.Append(fileSystem, getVariable("GITHUB_STEP_SUMMARY"), GitHubActionsReport.Summary(spec, target, _results, details));
		return exit;
	}
}

/// <summary>The checks of <c>snap http</c> commands: one case per request, per <c>@each</c> case, and per file-level finding.</summary>
internal static class HttpChecks
{
	public static ReportSpec Spec { get; } = new("Requests", "Request", "requests");

	public static ReportSpec CompareSpec { get; } = new("Comparisons", "Comparison", "comparisons");

	public static ReportSpec ProcessSpec { get; } = new("Processes", "Process", "processes");

	/// <summary>The name of a file's check group: its path relative to the root, without <c>.http</c>.</summary>
	public static string ClassName(string display) => display.EndsWith(".http", StringComparison.OrdinalIgnoreCase) ? display[..^".http".Length] : display;

	private static CheckResult Make(string display, string full, string name, CheckStatus status, TimeSpan elapsed) =>
		new(ClassName(display), name, status, elapsed) { File = display, AnnotationPath = full };

	/// <summary>
	/// A run of one file: a passed case per request that got its response, a failed one per failure, a skipped one per request never
	/// reached or that showed a known fault (which also warns at its directive), and a failed <c>transcript</c> case when the
	/// transcript differs from the verified one and no request failed (the failure is the finding then, and a partial transcript
	/// differs anyway).
	/// </summary>
	public static IEnumerable<CheckResult> Run(string display, string full, HttpTranscript recorded, SnapshotResult compared)
	{
		var results = new List<CheckResult>();
		if (recorded.Detail is { } detail)
		{
			var stoppedAt = detail.Cases.Where(c => c.Failure is not null).Select(c => c.Failure!.Line).DefaultIfEmpty(0).Last();
			foreach (var run in detail.Cases)
			{
				var elapsed = run.Elapsed ?? TimeSpan.Zero;
				if (run.Failure is { } failure)
					results.Add(Failed(display, full, run.Name, failure.Line, failure.Message, elapsed));
				else if (run.KnownFault is { } fault)
					results.Add(Make(display, full, run.Name, CheckStatus.Skipped, elapsed) with
					{
						SkipReason = $"known fault: {fault.Reference}",
						Warnings =
						[
							new CheckWarning("Known fault", $"{run.Name} @known-fault {fault.Reference}: {string.Join("; ", fault.Problems)}", full, fault.Line)
						],
					});
				else if (run.NotRun)
					results.Add(Make(display, full, run.Name, CheckStatus.Skipped, TimeSpan.Zero) with
					{
						SkipReason = stoppedAt > 0 ? $"not run: stopped at line {stoppedAt}" : "not run",
					});
				else
					results.Add(Make(display, full, run.Name, CheckStatus.Passed, elapsed));
			}
		}
		else
		{
			// A transcript that was not recorded by a run: all that is known is what failed.
			foreach (var failure in recorded.Failures)
				results.Add(Failed(display, full, failure.Request, failure.Line, failure.Message, TimeSpan.Zero));
			if (recorded.Failures.Count == 0)
				results.Add(Make(display, full, "run", CheckStatus.Passed, TimeSpan.Zero));
		}

		if (recorded.Failures.Count == 0 && !compared.Passed)
		{
			var message = compared.FailureMessage ?? "The transcript differs.";
			results.Add(Make(display, full, "transcript", CheckStatus.Failed, TimeSpan.Zero) with
			{
				Problem = new CheckProblem("transcript differs", message, message)
			});
		}

		return results;
	}

	/// <summary>One failed case per problem of a file that could not be parsed, at the line of the problem (an environment file's problems at its own file).</summary>
	public static IEnumerable<CheckResult> ParseErrors(string display, string full, HttpFileParseException exception, Func<string, string> relative) =>
		exception.Errors.Select(
			e =>
				Make(display, full, $"parse error at line {e.Line}", CheckStatus.Failed, TimeSpan.Zero) with
				{
					File = relative(e.Path),
					AnnotationPath = e.Path,
					Problem = new CheckProblem("parse error", $"{relative(e.Path)}:{e.Line}: {e.Message}", e.Message) { Line = e.Line },
				}
		);

	/// <summary>A failed case for a file that could not be read, or whose rules could not be used.</summary>
	public static CheckResult NotRead(string display, string full, string message, string name = "run") =>
		Make(display, full, name, CheckStatus.Failed, TimeSpan.Zero) with { Problem = new CheckProblem("did not run", message, message) };

	/// <summary>
	/// A comparison of one file against two sites: one <c>compare</c> case, failed when something differs that no rule expects (or a rule
	/// is stale, or a request stopped a run). Stale rules also warn at their own line of the <c>.differences</c> file, which is where
	/// they are fixed.
	/// </summary>
	public static CheckResult Compare(string display, string full, SiteComparisonResult result, TimeSpan elapsed)
	{
		var check = Make(display, full, "compare", result.Passed ? CheckStatus.Passed : CheckStatus.Failed, elapsed);
		var stale = result.Pruned == 0
			? result
				.Application
				.Stale
				.Select(rule => new CheckWarning("Stale rule", $"This rule no longer explains a difference: {rule.Text}", rule.Where.File, rule.Where.Line))
			: [];
		var message = result.FailureMessage ?? "The target differs from the baseline.";
		return check with { Problem = result.Passed ? null : new CheckProblem("differs from the baseline", message, message), Warnings = [.. stale], };
	}

	/// <summary>
	/// A load run: one case per file and request, its time the total of its requests, failed when any of them failed (at the line of the
	/// first failure). Shed arrivals and error statuses are what a load run measures, so they are not failures.
	/// </summary>
	public static IEnumerable<CheckResult> Load(HttpLoadResult load, Func<string, string> display)
	{
		foreach (var group in load.Requests.GroupBy(r => (r.File, r.Request)))
		{
			var name = display(group.Key.File);
			var elapsed = TimeSpan.FromTicks(group.Sum(r => r.Elapsed.Ticks));
			var failures = group.Where(r => r.Failed).ToList();
			var check = Make(name, group.Key.File, group.Key.Request, failures.Count == 0 ? CheckStatus.Passed : CheckStatus.Failed, elapsed);
			if (failures.Count == 0)
			{
				yield return check;
				continue;
			}

			var first = failures[0];
			// The error names the request, which the problem's command already does.
			var error = first.Error!.StartsWith($"{group.Key.Request}: ", StringComparison.Ordinal)
				? first.Error[(group.Key.Request.Length + 2)..]
				: first.Error;
			var message = failures.Count == 1 ? error : $"{error}\n({failures.Count} of {group.Count()} requests failed)";
			yield return check with
			{
				Problem = new CheckProblem(group.Key.Request, $"{name}:{first.Line}: {message}", message) { Command = group.Key.Request, Line = first.Line },
			};
		}
	}

	/// <summary>A <c>snap process run</c> result as one case named by the snapshot's key, at the <c>--snapshot</c> path; failed when the result differs from the verified one.</summary>
	public static CheckResult Process(string display, string full, SnapshotResult compared, TimeSpan elapsed)
	{
		var key = string.IsNullOrEmpty(compared.Key) ? ClassName(display) : compared.Key;
		var check = new CheckResult("process", key, compared.Passed ? CheckStatus.Passed : CheckStatus.Failed, elapsed)
		{
			File = display,
			AnnotationPath = full
		};
		var message = compared.FailureMessage ?? "The result differs from the snapshot.";
		return compared.Passed ? check : check with { Problem = new CheckProblem("differs from the snapshot", message, message) };
	}

	/// <summary>A <c>snap process run</c> whose program is not on the <c>--allow-command</c> list: one failed case, at the <c>--snapshot</c> path, that never ran.</summary>
	public static CheckResult ProcessRefused(string display, string full, string command, string message) =>
		new("process", command, CheckStatus.Failed, TimeSpan.Zero)
		{
			File = display,
			AnnotationPath = full,
			Problem = new CheckProblem("command not allowed", message, message)
		};

	private static CheckResult Failed(string display, string full, string name, int line, string message, TimeSpan elapsed) =>
		Make(display, full, name, CheckStatus.Failed, elapsed) with
		{
			Problem = new CheckProblem(name, $"{display}:{line}: {name}\n{message}", message) { Command = name, Line = line },
		};
}
