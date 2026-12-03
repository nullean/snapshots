using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Browser.Console;

/// <summary>What a run shows GitHub Actions: annotations on the journey that failed, log groups, and the step summary. The text is <see cref="GitHubActionsReport"/>'s.</summary>
internal static class GitHubActions
{
	/// <summary>GitHub shows at most ten error annotations per step; past that a run adds one warning that says how many are not shown.</summary>
	internal const int MaxAnnotations = GitHubActionsReport.MaxAnnotations;

	/// <summary>More failures than this are folded into log groups, so a run with many does not bury the totals.</summary>
	internal const int ExpandedFailures = GitHubActionsReport.ExpandedFailures;

	/// <summary>True when the process runs inside a GitHub Actions job.</summary>
	public static bool Detected => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

	/// <summary>The data of a workflow command: <c>%</c>, carriage return and newline are escaped.</summary>
	internal static string Escape(string data) => GitHubActionsReport.Escape(data);

	/// <summary>A property of a workflow command: as data, and <c>:</c> and <c>,</c> too.</summary>
	internal static string EscapeProperty(string value) => GitHubActionsReport.EscapeProperty(value);

	/// <summary>
	/// One error annotation per failed journey, at the failing step when there is one, and a warning for those past the limit; a
	/// warning for each journey that passed only on a retry. Skipped journeys have none.
	/// </summary>
	internal static IReadOnlyList<string> Annotations(IReadOnlyList<JourneyOutcome> outcomes) =>
		GitHubActionsReport.Annotations(JourneyReports.Spec(null), JourneyReports.ToChecks(outcomes), Environment.GetEnvironmentVariable("GITHUB_WORKSPACE"));

	/// <summary>Opens a log group. A title is one line.</summary>
	internal static string Group(string title) => GitHubActionsReport.Group(title);

	internal const string EndGroup = GitHubActionsReport.EndGroup;

	/// <summary>The summary of a run: totals, what was skipped, the journeys that ran, and each failure.</summary>
	internal static string Summary(Uri? site, IReadOnlyList<JourneyOutcome> outcomes, string? rerun) =>
		GitHubActionsReport.Summary(JourneyReports.Spec(rerun), site?.ToString(), JourneyReports.ToChecks(outcomes));
}
