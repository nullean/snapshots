using AwesomeAssertions;
using Nullean.Judy.Model;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

namespace Nullean.Snapshots.Relevance.Tests;

public class RelevanceSnapshotTests
{
	private const int Queries = 20;

	/// <summary>Twenty queries, each with one relevant page, so the paired test has the power to call a uniform drop real.</summary>
	private static JudgementSet Set(int queries = Queries) =>
		JudgementSet.Parse(
			"name: s\nk: 10\nqueries:\n" + string.Concat(Enumerable.Range(0, queries).Select(i => $"  - {{q: q{i}, id: q{i}, ratings: {{/rel{i}: 3}}}}\n"))
		);

	/// <summary>Runs the set against a target that puts each query's relevant page at the rank <paramref name="rank"/> gives it (0 means not returned).</summary>
	private static async Task<ResultsData> RunAsync(Func<int, int> rank, int queries = Queries, bool failing = false, JudgementSet? set = null)
	{
		set ??= Set(queries);
		var target = new DelegateTarget("app", (request, _) =>
		{
			if (failing && request.QueryId == "q0")
				throw new InvalidOperationException("the cluster is down at 10.0.0.7");
			var i = int.Parse(request.QueryId![1..]);
			var hits = Enumerable.Range(1, 3).Select(r => new Hit(r == rank(i) ? $"/rel{i}" : $"/other{r}", null, null, null)).ToList();
			return Task.FromResult(new SearchOutcome(hits, """{"query":{"match":{"title":"x"}}}"""));
		});
		var run = await SetRunner.RunAsync(set, target, IdNormalizer.None, new RunOptions { Attempts = 1 }, CancellationToken.None);
		var card = Scorecard.Compute(set, run, LabelBook.Create(set, IdNormalizer.None, null, false));
		return ResultsData.From(run, card, "human");
	}

	private static SnapshotComparison Compare(ResultsData verified, ResultsData actual, RelevanceDetail detail = RelevanceDetail.Ranks) =>
		RelevanceSnapshot.Format.Compare(RelevanceSnapshot.Render(verified, detail), RelevanceSnapshot.Render(actual, detail));

	private static string Lines(SnapshotComparison c) => string.Join("\n", c.Differences.SelectMany(d => d));

	[Test]
	public async Task The_same_run_matches()
	{
		var run = await RunAsync(_ => 1);

		Compare(run, run).IsMatch.Should().BeTrue();
	}

	[Test]
	public async Task One_query_moving_a_rank_is_a_diff_by_query_and_is_tolerated()
	{
		var before = await RunAsync(_ => 1);
		var after = await RunAsync(i => i == 3 ? 2 : 1);

		var comparison = Compare(before, after);

		comparison.IsMatch.Should().BeFalse();
		comparison.Tolerated.Should().BeTrue();
		Lines(comparison).Should().Contain("q3");
		comparison.Summary.Should().Contain("Each query is [first, ndcg@10]").And.Contain("ndcg@10").And.Contain("1 worse").And.Contain("Tolerated");
	}

	[Test]
	public async Task A_drop_on_every_query_is_a_real_regression_and_fails()
	{
		var before = await RunAsync(_ => 1);
		var after = await RunAsync(_ => 5 > 3 ? 3 : 1);

		var comparison = Compare(before, after);

		comparison.Tolerated.Should().BeFalse();
		comparison.Summary.Should().Contain("real regression").And.Contain("20 worse");
	}

	[Test]
	public async Task A_uniform_improvement_is_tolerated_for_review()
	{
		var before = await RunAsync(_ => 3);
		var after = await RunAsync(_ => 1);

		var comparison = Compare(before, after);

		comparison.IsMatch.Should().BeFalse();
		comparison.Tolerated.Should().BeTrue();
		comparison.Summary.Should().Contain("20 better");
	}

	[Test]
	public async Task A_change_to_the_set_is_never_tolerated()
	{
		var before = await RunAsync(_ => 1);
		var after = await RunAsync(_ => 1, queries: Queries + 1);

		var comparison = Compare(before, after);

		comparison.Tolerated.Should().BeFalse();
		comparison.Summary.Should().Contain("added or removed");
	}

	[Test]
	public async Task A_failed_search_is_never_tolerated()
	{
		var before = await RunAsync(_ => 1);
		var after = await RunAsync(_ => 1, failing: true);

		var comparison = Compare(before, after);

		comparison.Tolerated.Should().BeFalse();
		comparison.Summary.Should().Contain("1 searches failed");
	}

	[Test]
	public async Task A_scorecard_only_snapshot_tolerates_nothing()
	{
		var before = await RunAsync(_ => 1);
		var after = await RunAsync(i => i == 3 ? 2 : 1);

		var comparison = Compare(before, after, RelevanceDetail.Scorecard);

		comparison.IsMatch.Should().BeFalse();
		comparison.Tolerated.Should().BeFalse();
		comparison.Summary.Should().Contain("scorecard only");
	}

	[Test]
	public async Task The_snapshot_holds_no_request_hash_and_no_error_text()
	{
		var run = await RunAsync(_ => 1, failing: true);

		var text = RelevanceSnapshot.Render(run, RelevanceDetail.Ranks);

		text.Should().NotContain("request").And.NotContain("10.0.0.7");
		text.Should().Contain("q0: [~, 0, failed]");
	}

	[Test]
	public async Task The_detail_decides_what_is_kept()
	{
		var run = await RunAsync(_ => 1);

		RelevanceSnapshot.Render(run, RelevanceDetail.Scorecard).Should().NotContain("columns").And.NotContain("q0:").And.NotContain("/rel0");
		RelevanceSnapshot.Render(run, RelevanceDetail.Ranks).Should().Contain("columns: [first, ndcg@10]").And.Contain("q0: [1, 1]").And.NotContain("/rel0");
		RelevanceSnapshot.Render(run, RelevanceDetail.Hits).Should().Contain("q0: [1, 1]").And.Contain("3 /rel0");
	}

	[Test]
	public async Task A_query_is_one_line_with_its_rank_and_the_main_metric()
	{
		var run = await RunAsync(i => i == 3 ? 2 : i == 4 ? 0 : 1);

		var text = RelevanceSnapshot.Render(run, RelevanceDetail.Ranks);

		text.Should().Contain("\n  q3: [2, 0.6309]\n").And.Contain("\n  q4: [~, 0]\n").And.Contain("\n  q5: [1, 1]\n");
		text.Should().NotContain("mode: ").And.NotContain("hits:").And.NotContain("metrics:");
	}

	[Test]
	public async Task A_stale_query_is_marked_in_its_row()
	{
		var set = JudgementSet.Parse(
			"name: s\nk: 10\nqueries:\n  - {q: gone, id: gone, ratings: {/missing: 3}}\n  - {q: here, id: here, ratings: {/rel: 3}}\n"
		);
		var target = new DelegateTarget("app", (_, _) => Task.FromResult(new SearchOutcome([new Hit("/other", null, null, null)], null)));
		var run = await SetRunner.RunAsync(
			set,
			target,
			IdNormalizer.None,
			new RunOptions { Attempts = 1, Presence = (urls, _) => Task.FromResult<IReadOnlySet<string>>(urls.Where(u => u != "/missing").ToHashSet()) },
			CancellationToken.None
		);
		var data = ResultsData.From(run, Scorecard.Compute(set, run, LabelBook.Create(set, IdNormalizer.None, null, false)), "human");

		var text = RelevanceSnapshot.Render(data, RelevanceDetail.Ranks);

		text.Should().Contain("gone: [~, 0, stale]").And.Contain("here: [~, 0]").And.Contain("stale: 1");
	}

	[Test]
	public async Task A_round_trip_keeps_the_run_and_quotes_what_yaml_needs_quoted()
	{
		var set = JudgementSet.Parse(
			"name: s\nk: 10\nqueries:\n  - {q: \"ES|QL\", id: \"ES|QL\", ratings: {/a: 3}}\n  - {q: \"why: does it? #1\", id: \"why: does it? #1\", ratings: {/b: 3}}\n  - {q: plain words, id: plain words, ratings: {/c: 3}}\n"
		);
		var target = new DelegateTarget(
			"app",
			(request, _) => Task.FromResult(new SearchOutcome([new Hit(request.QueryId == "plain words" ? "/c" : "/x", null, null, null)], null))
		);
		var run = await SetRunner.RunAsync(set, target, IdNormalizer.None, new RunOptions { Attempts = 1 }, CancellationToken.None);
		var data = ResultsData.From(run, Scorecard.Compute(set, run, LabelBook.Create(set, IdNormalizer.None, null, false)), "human");

		var text = RelevanceSnapshot.Render(data, RelevanceDetail.Ranks);
		var parsed = RelevanceSnapshotText.Parse(text);

		parsed.Data.Items.Select(i => i.Id).Should().Equal("ES|QL", "why: does it? #1", "plain words");
		parsed.Data.Items.Select(i => i.FirstRelevantRank).Should().Equal(null, null, 1);
		RelevanceSnapshot.Render(parsed.Data, RelevanceDetail.Ranks).Should().Be(text);
	}

	[Test]
	public async Task The_main_metric_is_what_the_verdict_reads()
	{
		var before = await RunAsync(_ => 1);
		var after = await RunAsync(i => i == 3 ? 2 : 1);

		var verified = RelevanceSnapshotText.Parse(RelevanceSnapshot.Render(before, RelevanceDetail.Ranks)).Data;
		var actual = RelevanceSnapshotText.Parse(RelevanceSnapshot.Render(after, RelevanceDetail.Ranks)).Data;
		var reason = RelevanceSnapshot.Tolerance(verified, actual, out var summary);

		reason.Should().BeNull();
		summary.Should().Contain("ndcg@10").And.Contain("1 worse");
	}

	[Test]
	public async Task A_snapshot_in_the_old_layout_is_not_tolerated_but_fails_as_a_difference()
	{
		var run = await RunAsync(_ => 1);
		var old = run.ToYaml();

		var comparison = RelevanceSnapshot.Format.Compare(old, RelevanceSnapshot.Render(run, RelevanceDetail.Ranks));

		comparison.IsMatch.Should().BeFalse();
		comparison.Tolerated.Should().BeFalse();
	}
}
