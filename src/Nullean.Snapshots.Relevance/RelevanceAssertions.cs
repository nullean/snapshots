using AwesomeAssertions;
using AwesomeAssertions.Primitives;

namespace Nullean.Snapshots.Relevance;

/// <summary>Assertions on a <see cref="RelevanceReport"/>, for AwesomeAssertions.</summary>
public static class RelevanceAssertions
{
	/// <summary>
	/// Asserts that every gate of the judgement set that names this target holds. A failure shows judy's scorecard, the gates and the
	/// queries that found nothing, so the test log reads like <c>judy run</c>.
	/// </summary>
	/// <param name="assertions">Assertions on a <see cref="RelevanceReport"/>.</param>
	/// <param name="because">An optional reason, shown in the failure message.</param>
	public static AndConstraint<ObjectAssertions> PassItsGates(this ObjectAssertions assertions, string because = "")
	{
		ArgumentNullException.ThrowIfNull(assertions);
		var chain = assertions.CurrentAssertionChain;
		if (assertions.Subject is not RelevanceReport report)
		{
			SnapshotAssertions.FailUnless(chain, false, "Expected a RelevanceReport, such as RelevanceRun.RunAsync returns.");
			return new AndConstraint<ObjectAssertions>(assertions);
		}

		var failed = report.Gates.Where(g => !g.Passed).ToList();
		var reason = string.IsNullOrEmpty(because) ? "" : $" because {because}";
		SnapshotAssertions.FailUnless(chain, failed.Count == 0, $"{failed.Count} of {report.Gates.Count} gates failed{reason}:\n{report.Text}");
		return new AndConstraint<ObjectAssertions>(assertions);
	}

	/// <summary>
	/// Asserts that the run matches its verified snapshot, stored next to the judgement set under <c>.snapshots</c> as
	/// <c>{set}.{target}.verified.yml</c>. A difference that is only noise passes, writes the received file and prints a note; a real
	/// regression, a change to the set's queries or a failed search fails. See <see cref="RelevanceSnapshot.Tolerance"/>.
	/// </summary>
	/// <param name="assertions">Assertions on a <see cref="RelevanceReport"/>.</param>
	/// <param name="detail">How much of the run the snapshot keeps. Defaults to <see cref="RelevanceDetail.Ranks"/>.</param>
	/// <param name="options">Per-call snapshot options.</param>
	/// <param name="because">An optional reason, shown in the failure message.</param>
	public static AndConstraint<ObjectAssertions> MatchRelevanceSnapshot(
		this ObjectAssertions assertions,
		RelevanceDetail detail = RelevanceDetail.Ranks,
		SnapshotOptions? options = null,
		string because = ""
	)
	{
		ArgumentNullException.ThrowIfNull(assertions);
		var chain = assertions.CurrentAssertionChain;
		if (assertions.Subject is not RelevanceReport report)
		{
			SnapshotAssertions.FailUnless(chain, false, "Expected a RelevanceReport, such as RelevanceRun.RunAsync returns.");
			return new AndConstraint<ObjectAssertions>(assertions);
		}

		var result = Snapshot.MatchFile(
			RelevanceSnapshot.Render(report.Results, detail),
			RelevanceSnapshot.Format,
			report.SetPath,
			options,
			because,
			report.Target
		);
		SnapshotAssertions.FailUnless(chain, result.Passed, result.FailureMessage ?? string.Empty);
		if (result.Note is { } note)
			Console.Out.WriteLine(note);
		return new AndConstraint<ObjectAssertions>(assertions);
	}
}
