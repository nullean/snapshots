using System.Globalization;
using Nullean.Judy.Comparing;
using Nullean.Judy.Scoring;
using Nullean.Snapshots.Trees;
using Nullean.Snapshots.Yaml;

namespace Nullean.Snapshots.Relevance;

/// <summary>The relevance snapshot format and how a run is written into it.</summary>
public static class RelevanceSnapshot
{
	/// <summary>
	/// The format: judy's results YAML, stored as <c>.verified.yml</c>, with the queries compared by their id so a difference reads
	/// <c>$.results["salon chair"].first</c>. A difference that is only noise is tolerated, see <see cref="Tolerance"/>.
	/// </summary>
	public static TreeSnapshotFormat Format { get; } = new RelevanceSnapshotFormat();

	/// <summary>The significance level of the paired test that decides whether a drop is a real regression.</summary>
	public const double Alpha = 0.05;

	/// <summary>Writes a run as the text a relevance snapshot stores, with the amount of detail asked for.</summary>
	public static string Render(ResultsData results, RelevanceDetail detail)
	{
		ArgumentNullException.ThrowIfNull(results);
		var scorecardOnly = detail == RelevanceDetail.Scorecard;

		Dictionary<string, double> Round(IReadOnlyDictionary<string, double> means) =>
			means.ToDictionary(m => m.Key, m => scorecardOnly ? Math.Round(m.Value, 3) : m.Value, StringComparer.Ordinal);

		var items = scorecardOnly
			? []
			: results
				.Items
				.Select(
					i =>
						i with
						{
							// the request hash follows the request's text, and an error message follows the machine: neither belongs in a snapshot
							RequestHash = null,
							Error = i.Error is null ? null : "failed",
							Hits = detail == RelevanceDetail.Hits ? i.Hits : [],
						}
				)
				.ToList();
		return new ResultsData
		{
			Set = results.Set,
			Target = results.Target,
			K = results.K,
			Labels = results.Labels,
			Queries = results.Queries,
			Scorable = results.Scorable,
			Errors = results.Errors,
			Stale = results.Stale,
			Scorecard = Round(results.Scorecard),
			HumanScorecard = results.HumanScorecard is null ? null : Round(results.HumanScorecard),
			ByTag = [.. results.ByTag.Select(t => new KeyValuePair<string, IReadOnlyDictionary<string, double>>(t.Key, Round(t.Value)))],
			Items = items,
		}.ToYaml();
	}

	/// <summary>
	/// Why a difference does or does not fail, as the format decides it. Returns null when the difference is tolerated, or the reason it
	/// fails. Exposed for tests and for tools that explain a failure.
	/// </summary>
	/// <param name="verified">The accepted run.</param>
	/// <param name="actual">The new run.</param>
	/// <param name="summary">A line with the metric, the move and the paired test, when there was something to compare.</param>
	public static string? Tolerance(ResultsData verified, ResultsData actual, out string? summary)
	{
		ArgumentNullException.ThrowIfNull(verified);
		ArgumentNullException.ThrowIfNull(actual);
		summary = null;
		if ((verified.Items.Count == 0 && verified.Queries > 0) || (actual.Items.Count == 0 && actual.Queries > 0))
			return "the snapshot holds the scorecard only, so there is no per-query data to tell noise from a regression";
		if (verified.Set != actual.Set || verified.Target != actual.Target || verified.K != actual.K || verified.Labels != actual.Labels)
			return "the set, target, depth or labels changed";
		if (
			!verified
				.Items
				.Select(i => i.Id)
				.Order(StringComparer.Ordinal)
				.SequenceEqual(actual.Items.Select(i => i.Id).Order(StringComparer.Ordinal), StringComparer.Ordinal)
		)
			return "queries were added or removed: a change to the judgement set is accepted on purpose";
		if (!verified.Scorecard.Keys.Order(StringComparer.Ordinal).SequenceEqual(actual.Scorecard.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal))
			return "the metrics changed";
		if (actual.Errors > 0)
			return $"{actual.Errors} searches failed";

		var metric = actual.Scorecard.Keys.FirstOrDefault(k => k.StartsWith("ndcg@", StringComparison.Ordinal)) ?? actual.Scorecard.Keys.FirstOrDefault();
		if (metric is null)
			return "there is no metric to compare";
		Comparison comparison;
		try
		{
			comparison = Comparison.Compute(verified, actual, metric);
		}
		catch (InvalidOperationException e)
		{
			return e.Message;
		}

		var inv = CultureInfo.InvariantCulture;
		var p = comparison.PValue is { } value ? $", p = {value.ToString("0.####", inv)}" : "";
		summary = $"{metric} {comparison.BaselineMean.ToString("0.000", inv)} → {comparison.CandidateMean.ToString("0.000", inv)} " +
			$"({(comparison.MeanDelta >= 0 ? "+" : "-")}{Math.Abs(comparison.MeanDelta).ToString("0.000", inv)}): " +
			$"{comparison.Wins} better, {comparison.Losses} worse, {comparison.Ties} same{p}";
		return comparison is { MeanDelta: < 0, PValue: { } significance } && significance < Alpha ? "the drop is a real regression, not noise" : null;
	}
}

internal sealed class RelevanceSnapshotFormat() : TreeSnapshotFormat(null)
{
	public override string Name => "Relevance";

	public override string Extension => "yml";

	public override Node Parse(string text) => ReKey(YamlSnapshot.Parse(text));

	public override SnapshotComparison Compare(string verified, string actual)
	{
		var comparison = base.Compare(verified, actual);
		if (comparison.IsMatch)
			return comparison;
		ResultsData before;
		ResultsData after;
		try
		{
			before = ResultsData.Parse(verified);
			after = ResultsData.Parse(actual);
		}
		catch (FormatException)
		{
			return comparison;
		}

		var reason = RelevanceSnapshot.Tolerance(before, after, out var summary);
		var verdict = reason is null ? "Tolerated: the move is within noise. The received file is written; run snap review to accept it." : $"Fails: {reason}.";
		return comparison with { Summary = summary is null ? verdict : summary + "\n" + verdict, Tolerated = reason is null };
	}

	/// <summary>Turns the <c>results</c> list into a map keyed by query id, so a difference is reported by query and a reordering is not a difference.</summary>
	private static Node ReKey(Node root)
	{
		if (root is not MapNode map)
			return root;
		var entries = new List<KeyValuePair<ScalarNode, Node>>();
		foreach (var (key, value) in map.Entries)
			entries.Add(new(key, key.Canonical == "results" && value is SeqNode seq && ByQuery(seq) is { } keyed ? keyed : value));
		return map with { Entries = entries };
	}

	private static MapNode? ByQuery(SeqNode seq)
	{
		var entries = new List<KeyValuePair<ScalarNode, Node>>();
		HashSet<string> seen = [with(StringComparer.Ordinal)];
		foreach (var item in seq.Items)
		{
			if (item is not MapNode query || query.Entries.FirstOrDefault(e => e.Key.Canonical == "id").Value is not ScalarNode id || !seen.Add(id.Canonical))
				return null;
			entries.Add(new(ScalarNode.String(id.Canonical, id.Span), query with { Entries = [.. query.Entries.Where(e => e.Key.Canonical != "id")] }));
		}

		return new MapNode(entries, seq.Span);
	}
}
