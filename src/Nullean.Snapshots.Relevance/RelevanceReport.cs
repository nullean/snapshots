using Nullean.Judy.Scoring;

namespace Nullean.Snapshots.Relevance;

/// <summary>A judgement set run against a target, scored, with its gates evaluated.</summary>
public sealed class RelevanceReport
{
	/// <summary>The judgement set file, as a full path.</summary>
	public required string SetPath { get; init; }

	/// <summary>The target's name.</summary>
	public required string Target { get; init; }

	/// <summary>The scored run: the data <c>judy run</c> writes to <c>{set}.{target}.results.yaml</c>.</summary>
	public required ResultsData Results { get; init; }

	/// <summary>The gates that name this target, each with its result.</summary>
	public required IReadOnlyList<GateResult> Gates { get; init; }

	/// <summary>The queries with no relevant result in the top k, whose search did not fail. Stale ones are included and marked.</summary>
	public required IReadOnlyList<ResultItem> Misses { get; init; }

	/// <summary>The scorecard as plain text, as <c>judy run</c> prints it, with the gates and the misses.</summary>
	public string Text => Nullean.Judy.Reporting.ReportWriter.Text(Results, Gates, Misses);
}
