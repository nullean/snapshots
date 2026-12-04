namespace Nullean.Snapshots.Relevance;

/// <summary>
/// Which labels score a <see cref="RelevanceRun"/>. <c>judy judge</c> has a model grade the results nobody rated and writes the grades to
/// <c>{set}.llm.yaml</c> next to the set; <c>judy review</c> then approves, rejects or overrides each one. Human ratings in the set always win.
/// </summary>
public enum RelevanceLabels
{
	/// <summary>The set's own ratings only. The default, and what a run did before there were LLM labels.</summary>
	Human,

	/// <summary>
	/// The set's ratings plus the LLM labels a person approved, which then count like human ratings. Nothing changes until someone has
	/// reviewed a label, so a gate cannot move on a grade nobody read.
	/// </summary>
	Approved,

	/// <summary>
	/// The set's ratings plus every LLM label that was not rejected, reviewed or not. An unreviewed model grade can move a gate, so use it
	/// to see where the numbers would go, not to guard a build.
	/// </summary>
	All,
}
