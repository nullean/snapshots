using System.Globalization;
using System.Text;
using Nullean.Judy.Comparing;
using Nullean.Judy.Scoring;
using Nullean.Judy.Yaml;
using Nullean.Snapshots.Trees;
using Nullean.Snapshots.Yaml;

namespace Nullean.Snapshots.Relevance;

/// <summary>The relevance snapshot format and how a run is written into it.</summary>
public static class RelevanceSnapshot
{
	/// <summary>
	/// The format: a small YAML file stored as <c>.verified.yml</c>. The scorecard comes first, then one row per query, keyed by its id,
	/// whose positions are named once by a <c>columns</c> header, so a difference reads <c>$.results["salon chair"][0]</c>. A difference
	/// that is only noise is tolerated, see <see cref="Tolerance"/>.
	/// </summary>
	public static TreeSnapshotFormat Format { get; } = new RelevanceSnapshotFormat();

	/// <summary>The significance level of the paired test that decides whether a drop is a real regression.</summary>
	public const double Alpha = 0.05;

	/// <summary>The column of a query's row that holds the rank of its first relevant result.</summary>
	internal const string FirstColumn = "first";

	/// <summary>
	/// Writes a run as the text a relevance snapshot stores, with the amount of detail asked for. A query is one line,
	/// <c>salon chair: [2, 0.631]</c>: the rank of its first relevant result (<c>~</c> when there is none), the value of the main metric
	/// (the first <c>ndcg@k</c>, which is what the paired test compares), and <c>stale</c> or <c>failed</c> when that applies.
	/// </summary>
	public static string Render(ResultsData results, RelevanceDetail detail)
	{
		ArgumentNullException.ThrowIfNull(results);
		var scorecardOnly = detail == RelevanceDetail.Scorecard;

		Dictionary<string, double> Round(IReadOnlyDictionary<string, double> means) =>
			means.ToDictionary(m => m.Key, m => scorecardOnly ? Math.Round(m.Value, 3) : m.Value, StringComparer.Ordinal);

		var header = new YamlMap()
			.Add("set", results.Set)
			.Add("target", results.Target)
			.Add("k", results.K)
			.Add("labels", results.Labels)
			.Add("queries", results.Queries)
			.Add("scorable", results.Scorable)
			.Add("errors", results.Errors);
		if (results.Stale > 0)
			header.Add("stale", results.Stale);
		header.Add("scorecard", Means(Round(results.Scorecard)));
		if (results.HumanScorecard is not null)
			header.Add("scorecard_human", Means(Round(results.HumanScorecard)));

		var sb = new StringBuilder(YamlText.Write(header));
		if (results.ByTag.Count > 0)
		{
			_ = sb.Append("by_tag:\n");
			foreach (var (tag, means) in results.ByTag)
				_ = sb.Append("  ").Append(Scalar(tag)).Append(": ").Append(Flow(Round(means))).Append('\n');
		}

		if (scorecardOnly)
			return sb.ToString();

		var main = MainMetric(results.Scorecard.Keys);
		_ = sb.Append("columns: [").Append(main is null ? FirstColumn : $"{FirstColumn}, {Scalar(main)}").Append("]\nresults:\n");
		foreach (var item in results.Items)
		{
			_ = sb.Append("  ").Append(Scalar(item.Id)).Append(": [").Append(item.FirstRelevantRank?.ToString(CultureInfo.InvariantCulture) ?? "~");
			if (main is not null)
				_ = sb.Append(", ").Append(item.Metrics.TryGetValue(main, out var value) ? Number(value) : "~");
			// an error text follows the machine and the request, so a snapshot keeps only that the search failed
			var flag = item.Error is not null ? "failed" : item.Stale ? "stale" : null;
			if (flag is not null)
				_ = sb.Append(", ").Append(flag);
			_ = sb.Append("]\n");
		}

		if (detail == RelevanceDetail.Hits && results.Items.Any(i => i.Hits.Count > 0))
		{
			var hits = new YamlMap();
			foreach (var item in results.Items.Where(i => i.Hits.Count > 0))
			{
				var list = new YamlSeq();
				foreach (var hit in item.Hits)
					_ = list.Add(hit);
				_ = hits.Add(item.Id, list);
			}

			_ = sb.Append("hits:\n");
			foreach (var line in YamlText.Write(hits).Split('\n', StringSplitOptions.RemoveEmptyEntries))
				_ = sb.Append("  ").Append(line).Append('\n');
		}

		return sb.ToString();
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

		var metric = MainMetric(actual.Scorecard.Keys);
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

	/// <summary>The metric a snapshot keeps for every query and the paired test compares: the first <c>ndcg@k</c>, else the first metric.</summary>
	internal static string? MainMetric(IEnumerable<string> metrics)
	{
		var names = metrics.ToList();
		return names.FirstOrDefault(k => k.StartsWith("ndcg@", StringComparison.Ordinal)) ?? names.FirstOrDefault();
	}

	/// <summary>A string as YAML needs it written: plain when that reads back the same, else quoted.</summary>
	private static string Scalar(string text) => YamlText.Write(YamlScalar.Of(text)).TrimEnd('\n');

	private static string Number(double value) => Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture);

	private static string Flow(IReadOnlyDictionary<string, double> means) =>
		"{" + string.Join(", ", means.Select(m => $"{Scalar(m.Key)}: {Number(m.Value)}")) + "}";

	private static YamlMap Means(IReadOnlyDictionary<string, double> values)
	{
		var map = new YamlMap();
		foreach (var (name, value) in values)
			_ = map.Add(name, value);
		return map;
	}
}

internal sealed class RelevanceSnapshotFormat() : TreeSnapshotFormat(null)
{
	public override string Name => "Relevance";

	public override string Extension => "yml";

	public override Node Parse(string text) => YamlSnapshot.Parse(text);

	public override SnapshotComparison Compare(string verified, string actual)
	{
		var comparison = base.Compare(verified, actual);
		if (comparison.IsMatch)
			return comparison;
		RelevanceSnapshotText before;
		RelevanceSnapshotText after;
		try
		{
			before = RelevanceSnapshotText.Parse(verified);
			after = RelevanceSnapshotText.Parse(actual);
		}
		catch (FormatException)
		{
			return comparison;
		}

		var reason = RelevanceSnapshot.Tolerance(before.Data, after.Data, out var summary);
		var verdict = reason is null ? "Tolerated: the move is within noise. The received file is written; run snap review to accept it." : $"Fails: {reason}.";
		var rows = after.Columns.Count > 0 ? $"Each query is [{string.Join(", ", after.Columns)}].\n" : "";
		return comparison with { Summary = rows + (summary is null ? verdict : summary + "\n" + verdict), Tolerated = reason is null };
	}
}

/// <summary>A snapshot read back: the run it describes, with the main metric as the only per-query metric, and the names of the row positions.</summary>
internal sealed record RelevanceSnapshotText(ResultsData Data, IReadOnlyList<string> Columns)
{
	/// <exception cref="FormatException">The text is not a relevance snapshot.</exception>
	public static RelevanceSnapshotText Parse(string yaml)
	{
		var root = YamlText.Parse(yaml).AsMap("The snapshot") ?? throw new FormatException("The snapshot is empty.");

		string Need(string key) => root[key].AsString(key) ?? throw new FormatException($"The snapshot has no '{key}'.");

		int NeedInt(string key) => root[key].AsInt(key) ?? throw new FormatException($"The snapshot has no '{key}'.");

		var columns = (root["columns"].AsSeq("columns")?.Items ?? []).Select(
			c => c.AsString("A column") ?? throw new FormatException("A column has no name.")
		).ToList();
		var hits = new Dictionary<string, List<string>>(StringComparer.Ordinal);
		foreach (var (id, node) in root["hits"].AsMap("hits")?.Entries ?? [])
			hits[id] = [.. node.AsStringList($"hits.{id}")];

		var items = new List<ResultItem>();
		foreach (var (id, node) in root["results"].AsMap("results")?.Entries ?? [])
		{
			var row = node.AsSeq($"results.{id}")?.Items ?? throw new FormatException($"The row of '{id}' is empty.");
			int? first = null;
			Dictionary<string, double> metrics = [with(StringComparer.Ordinal)];
			for (var i = 0; i < Math.Min(row.Count, columns.Count); i++)
			{
				if (columns[i] == RelevanceSnapshot.FirstColumn)
					first = row[i].AsInt($"results.{id}.{columns[i]}");
				else if (row[i].AsDouble($"results.{id}.{columns[i]}") is { } number)
					metrics[columns[i]] = number;
			}

			var flag = row.Count > columns.Count ? row[columns.Count].AsString($"results.{id}") : null;
			items.Add(
				new ResultItem(
					id,
					id,
					null,
					flag == "failed" ? "failed" : null,
					first,
					metrics,
					hits.TryGetValue(id, out var marks) ? marks : [],
					null,
					flag == "stale"
				)
			);
		}

		var tags = new List<KeyValuePair<string, IReadOnlyDictionary<string, double>>>();
		foreach (var (tag, node) in root["by_tag"].AsMap("by_tag")?.Entries ?? [])
			tags.Add(new(tag, ReadMeans(node, $"by_tag.{tag}")));

		var data = new ResultsData
		{
			Set = Need("set"),
			Target = Need("target"),
			K = NeedInt("k"),
			Labels = Need("labels"),
			Queries = NeedInt("queries"),
			Scorable = NeedInt("scorable"),
			Errors = NeedInt("errors"),
			Stale = root["stale"].AsInt("stale") ?? 0,
			Scorecard = ReadMeans(root["scorecard"], "scorecard"),
			HumanScorecard = root["scorecard_human"] is { } human ? ReadMeans(human, "scorecard_human") : null,
			ByTag = tags,
			Items = items,
		};
		return new RelevanceSnapshotText(data, columns);
	}

	private static Dictionary<string, double> ReadMeans(YamlNode? node, string what)
	{
		Dictionary<string, double> result = [with(StringComparer.Ordinal)];
		foreach (var (name, value) in node.AsMap(what)?.Entries ?? [])
		{
			if (value.AsDouble($"{what}.{name}") is { } number)
				result[name] = number;
		}

		return result;
	}
}
