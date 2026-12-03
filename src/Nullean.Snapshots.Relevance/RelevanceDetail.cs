namespace Nullean.Snapshots.Relevance;

/// <summary>How much of a run a relevance snapshot keeps. More detail shows more in a diff, and gives the tolerance rule more to work with.</summary>
public enum RelevanceDetail
{
	/// <summary>
	/// The scorecard only, rounded to three decimals. There is no per-query data, so no difference is tolerated: any change in the
	/// rounded scores fails until it is accepted.
	/// </summary>
	Scorecard,

	/// <summary>
	/// The scorecard and, for each query, the rank of its first relevant result and the main metric, on one line. This is the default: a moved rank
	/// is a diff by query, and the paired test can tell noise from a regression.
	/// </summary>
	Ranks,

	/// <summary>Everything in <see cref="Ranks"/> plus the returned documents of every query, with their grades.</summary>
	Hits,
}
