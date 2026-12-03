using System.Globalization;
using System.Text;

namespace Nullean.Snapshots.Reporting;

/// <summary>What a run shows GitHub Actions: annotations on the checks that failed, log groups, and the step summary.</summary>
internal static class GitHubActionsReport
{
	/// <summary>GitHub shows at most ten error annotations per step; past that a run adds one warning that says how many are not shown.</summary>
	internal const int MaxAnnotations = 10;

	/// <summary>More failures than this are folded into log groups, so a run with many does not bury the totals.</summary>
	internal const int ExpandedFailures = 3;

	/// <summary>A run of at most this many checks lists every one in the summary table; a longer one lists the failures.</summary>
	internal const int ListedChecks = 10;

	/// <summary>The data of a workflow command: <c>%</c>, carriage return and newline are escaped.</summary>
	internal static string Escape(string data) =>
		data.Replace("%", "%25", StringComparison.Ordinal).Replace("\r", "%0D", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal);

	/// <summary>A property of a workflow command: as data, and <c>:</c> and <c>,</c> too.</summary>
	internal static string EscapeProperty(string value) =>
		Escape(value).Replace(":", "%3A", StringComparison.Ordinal).Replace(",", "%2C", StringComparison.Ordinal);

	/// <summary>
	/// The path an annotation attaches to: a relative path as it is, with <c>/</c>; an absolute one relative to
	/// <paramref name="workspace"/>; <c>null</c> for one outside it or when there is no workspace.
	/// </summary>
	internal static string? AnnotationFile(string path, string? workspace)
	{
		if (!Path.IsPathRooted(path))
			return path.Replace('\\', '/');
		if (workspace is not { Length: > 0 })
			return null;
		var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)) + Path.DirectorySeparatorChar;
		var full = Path.GetFullPath(path);
		return full.StartsWith(root, StringComparison.Ordinal) ? Path.GetRelativePath(root, full).Replace('\\', '/') : null;
	}

	/// <summary>
	/// One error annotation per failed check, at the failing line when there is one, and a warning for those past the limit; a
	/// warning for each check that passed only on a retry, and for each warning a check carries. Skipped checks have none.
	/// </summary>
	internal static IReadOnlyList<string> Annotations(ReportSpec spec, IReadOnlyList<CheckResult> results, string? workspace)
	{
		var failed = results.Where(r => r.Failed).ToList();
		var lines = failed.Take(MaxAnnotations).Select(r => Annotation(r, r.Problem, "error", $"{spec.Noun} failed: {r.Id}", workspace)).ToList();
		if (failed.Count > MaxAnnotations)
			lines.Add(
				$"::warning title={EscapeProperty(spec.Heading)}::{Escape($"{failed.Count - MaxAnnotations} more failed {spec.Plural} have no annotation: see the step summary.")}"
			);
		lines.AddRange(
			results
				.Where(r => r.Flaky)
				.Take(MaxAnnotations)
				.Select(r => Annotation(r, r.EarlierAttempts[0], "warning", $"{spec.Noun} flaky: {r.Id} passed on attempt {r.Attempts}", workspace))
		);
		lines.AddRange(results.SelectMany(r => r.Warnings).Take(MaxAnnotations).Select(w => Warning(w, workspace)));
		return lines;
	}

	private static string Annotation(CheckResult result, CheckProblem? problem, string level, string title, string? workspace)
	{
		var properties = new List<string>();
		if ((result.AnnotationPath ?? result.File) is { } path && AnnotationFile(path, workspace) is { } file)
		{
			properties.Add($"file={EscapeProperty(file)}");
			if (problem?.Line is { } line)
				properties.Add($"line={line.ToString(CultureInfo.InvariantCulture)}");
		}
		properties.Add($"title={EscapeProperty(title)}");
		var message = problem is null ? "" : problem.Command is { } command ? $"{command}\n{problem.Message}" : problem.Message;
		if (problem is not null)
			foreach (var fact in problem.Facts.Where(f => f.InAnnotation))
				message += $"\n{fact.Label}: {fact.Value}";
		return $"::{level} {string.Join(',', properties)}::{Escape(message)}";
	}

	private static string Warning(CheckWarning warning, string? workspace)
	{
		var properties = new List<string>();
		if (warning.File is { } path && AnnotationFile(path, workspace) is { } file)
		{
			properties.Add($"file={EscapeProperty(file)}");
			if (warning.Line is { } line)
				properties.Add($"line={line.ToString(CultureInfo.InvariantCulture)}");
		}
		properties.Add($"title={EscapeProperty(warning.Title)}");
		return $"::warning {string.Join(',', properties)}::{Escape(warning.Message)}";
	}

	/// <summary>Opens a log group. A title is one line.</summary>
	internal static string Group(string title) => $"::group::{title.ReplaceLineEndings(" ")}";

	internal const string EndGroup = "::endgroup::";

	/// <summary>
	/// The summary: one line of totals, one line for what was skipped, the checks that ran (every one when there are few, the
	/// failures when there are many), and each failure with its step, error, facts and rerun command. <paramref name="details"/>,
	/// when there is any, follows the totals as a text block: what a run measured that a pass or fail does not say.
	/// </summary>
	internal static string Summary(ReportSpec spec, string? target, IReadOnlyList<CheckResult> results, string? details = null)
	{
		var passed = results.Count(r => r.Passed);
		var failed = results.Where(r => r.Failed).ToList();
		var flaky = results.Where(r => r.Flaky).ToList();
		var skipped = results.Where(r => r.Skipped).ToList();
		var text = new StringBuilder();
		_ = text.AppendLine(target is null ? $"### {spec.Heading}" : $"### {spec.Heading} against {target}").AppendLine();
		_ = text.AppendLine(
			CultureInfo.InvariantCulture,
			$"✅ **{passed} passed**{(flaky.Count > 0 ? $" (⚠️ {flaky.Count} flaky)" : "")} · {(failed.Count > 0 ? $"❌ **{failed.Count} failed**" : "0 failed")} · ⊘ {skipped.Count} skipped"
		);
		if (details is { Length: > 0 })
			_ = text.AppendLine().AppendLine("```text").AppendLine(details.Replace("```", "'''", StringComparison.Ordinal).TrimEnd()).AppendLine("```");
		if (skipped.Count > 0)
			_ = text.AppendLine().AppendLine(SkippedLine(skipped));

		var ran = results.Where(r => !r.Skipped).ToList();
		var listed = ran.Count <= ListedChecks ? ran : [.. failed, .. flaky];
		if (listed.Count > 0)
		{
			_ = text.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"| {spec.Noun} | Result | Time |").AppendLine("|---|---|---|");
			foreach (var result in listed)
				_ = text.AppendLine(
					CultureInfo.InvariantCulture,
					$"| `{result.Id}` | {(result.Flaky ? $"⚠️ flaky, passed on attempt {result.Attempts}" : result.Passed ? "passed" : "**failed**")} | {result.Elapsed.TotalSeconds:0.0}s |"
				);
		}

		foreach (var result in failed)
			_ = text.AppendLine().Append(FailureSection(result, result.Problem, "❌", spec.RerunOf(result)));
		foreach (var result in flaky)
			_ = text.AppendLine().Append(
				FailureSection(
					result,
					result.EarlierAttempts[0],
					"⚠️",
					spec.RerunOf(result),
					$"{result.Id} (flaky: attempt 1 failed, attempt {result.Attempts} passed)"
				)
			);
		return text.ToString();
	}

	/// <summary>Skipped checks on one line: each by name when there are few, otherwise counted per reason.</summary>
	private static string SkippedLine(List<CheckResult> skipped) =>
		skipped.Count <= 3
			? "⊘ Skipped " + string.Join(", ", skipped.Select(r => $"`{r.Id}` ({r.SkipReason})"))
			: $"⊘ Skipped {skipped.Count}: " + string.Join(
				", ",
				skipped.GroupBy(r => r.SkipReason).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} ({g.Count()})")
			);

	private static string FailureSection(CheckResult result, CheckProblem? problem, string icon, string? rerun, string? heading = null)
	{
		var text = new StringBuilder();
		_ = text.AppendLine(CultureInfo.InvariantCulture, $"#### {icon} {heading ?? result.Id}").AppendLine();
		if (problem is { Command: { } command, Line: { } line })
			_ = text.AppendLine(CultureInfo.InvariantCulture, $"`{result.File}:{line}`: `{command}`").AppendLine();
		var message = problem?.Message ?? "";
		_ = text.AppendLine("```text").AppendLine(message.Replace("```", "'''", StringComparison.Ordinal).TrimEnd()).AppendLine("```");
		var facts = new List<string>();
		if (problem is not null)
			facts.AddRange(problem.Facts.Select(f => f.Code ? $"{f.Label}: `{f.Value}`" : $"{f.Label}: {f.Value}"));
		if (rerun is not null)
			facts.Add($"Rerun: `{rerun}`");
		if (facts.Count > 0)
			_ = text.AppendLine().AppendLine(string.Join(" · ", facts));
		return text.ToString();
	}
}
