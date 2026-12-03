using System.IO.Abstractions;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Browser.Console;

/// <summary>Journey outcomes in the words of the shared reports (<see cref="JUnitReport"/>, <see cref="GitHubActionsReport"/>).</summary>
internal static class JourneyReports
{
	/// <summary>What journey reports call things; <paramref name="rerun"/> is the command that reruns one journey, with <c>{id}</c> standing for it.</summary>
	public static ReportSpec Spec(string? rerun) => new("Journeys", "Journey", "journeys") { Rerun = rerun };

	public static IReadOnlyList<CheckResult> ToChecks(IEnumerable<JourneyOutcome> outcomes) => [.. outcomes.Select(ToCheck)];

	// The id is split on its last slash into the class name and the name, as a journey's id is a path.
	public static CheckResult ToCheck(JourneyOutcome outcome)
	{
		var id = outcome.File.Id;
		var slash = id.LastIndexOf('/');
		return new CheckResult(
			slash < 0 ? "" : id[..slash],
			slash < 0 ? id : id[(slash + 1)..],
			outcome.Skipped ? CheckStatus.Skipped : outcome.Passed ? CheckStatus.Passed : CheckStatus.Failed,
			outcome.Elapsed
		)
		{
			Id = id,
			File = outcome.File.Display ?? outcome.File.Path,
			SkipReason = outcome.SkipReason,
			Problem = outcome.Failed ? ToProblem(outcome) : null,
			EarlierAttempts = [.. outcome.EarlierAttempts.Select(ToProblem)],
		};
	}

	private static CheckProblem ToProblem(JourneyOutcome outcome)
	{
		var failure = outcome.Transcript?.Failure;
		var facts = new List<CheckFact>();
		if (failure?.Url is { Length: > 0 } url)
			facts.Add(new CheckFact("Page", url, InAnnotation: true));
		if (failure?.ScreenshotPath is { } screenshot)
			facts.Add(new CheckFact("Screenshot", screenshot, Code: true));
		var message = outcome.Error ?? failure?.Message ?? outcome.Compared?.FailureMessage ?? "The transcript differs.";
		var (title, detail) = outcome.Error is { } error
			? ("journey did not run", error)
			: failure is not null
				? (failure.Command, failure.Describe(outcome.File.Id))
				: outcome.Compared is { Passed: false } compared ? ("transcript differs", compared.FailureMessage ?? "") : ("failed", "");
		return new CheckProblem(title, detail, message) { Command = outcome.Error is null ? failure?.Command : null, Line = failure?.Line, Facts = facts, };
	}

	/// <summary>Writes the JUnit report of a run, the real file system's way: it throws when the file cannot be written.</summary>
	public static void WriteJUnit(string path, string suite, IReadOnlyList<JourneyOutcome> outcomes) =>
		JUnitReport.Write(new FileSystem(), path, JUnitReport.Render(suite, ToChecks(outcomes)));

	/// <summary>Appends the summary of a run to <paramref name="path"/>, when there is one.</summary>
	public static void AppendSummary(string? path, Uri? site, IReadOnlyList<JourneyOutcome> outcomes, string? rerun) =>
		StepSummaryFile.Append(new FileSystem(), path, GitHubActions.Summary(site, outcomes, rerun));
}
