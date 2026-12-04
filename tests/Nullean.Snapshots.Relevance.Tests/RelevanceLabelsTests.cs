using AwesomeAssertions;
using Nullean.Judy.Judging;
using Nullean.Judy.Running;

namespace Nullean.Snapshots.Relevance.Tests;

public class RelevanceLabelsTests
{
	/// <summary>The set rates /good only; the target returns /other, which a model may have graded.</summary>
	private const string Set = "name: s\nk: 3\nqueries:\n  - {q: q, id: q, ratings: {/good: 3}}\n";

	private static DelegateTarget Target(params string[] ids) =>
		new("app", (_, _) => Task.FromResult(new SearchOutcome([.. ids.Select(id => new Hit(id, null, null, null))], null)));

	private static LlmLabel Label(string doc, int grade, LabelStatus status) =>
		new("q", doc, grade, "model", "v1", $"key-{doc}", "because", null, null, status);

	/// <summary>Runs the set from a temp folder, with the given LLM labels written next to it (none when <paramref name="labels"/> is null).</summary>
	private static async Task<RelevanceReport> RunAsync(RelevanceLabels mode, ISearchTarget target, params LlmLabel[]? labels)
	{
		var dir = Path.Combine(Path.GetTempPath(), "relevance-labels-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);
		try
		{
			var set = Path.Combine(dir, "s.judgements.yaml");
			await File.WriteAllTextAsync(set, Set);
			if (labels is { Length: > 0 })
				new JudgeCache(labels).Save(JudgeCache.PathFor(set));
			return await RelevanceRun.RunAsync(set, target, labels: mode);
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	private static int? FirstRank(RelevanceReport report) => report.Results.Items.Single().FirstRelevantRank;

	[Test]
	public async Task Human_labels_only_is_the_default_and_ignores_the_llm_file()
	{
		var report = await RunAsync(RelevanceLabels.Human, Target("/other"), Label("/other", 3, LabelStatus.Approved));

		FirstRank(report).Should().BeNull();
		report.Results.Labels.Should().Be("human");
		report.Results.HumanScorecard.Should().BeNull();
	}

	[Test]
	public async Task An_approved_label_turns_a_miss_into_a_hit_and_keeps_the_human_numbers_beside_it()
	{
		var report = await RunAsync(RelevanceLabels.Approved, Target("/other"), Label("/other", 3, LabelStatus.Approved));

		FirstRank(report).Should().Be(1);
		report.Results.Labels.Should().Be("human+llm");
		report.Results.Scorecard["success@1"].Should().Be(1);
		report.Results.HumanScorecard.Should().NotBeNull();
		report.Results.HumanScorecard!["success@1"].Should().Be(0);
	}

	[Test]
	public async Task A_pending_label_does_not_count_when_only_approved_ones_do()
	{
		var report = await RunAsync(RelevanceLabels.Approved, Target("/other"), Label("/other", 3, LabelStatus.Pending));

		FirstRank(report).Should().BeNull();
		report.Results.Labels.Should().Be("human");
	}

	[Test]
	public async Task A_pending_label_counts_when_all_labels_do()
	{
		var report = await RunAsync(RelevanceLabels.All, Target("/other"), Label("/other", 3, LabelStatus.Pending));

		FirstRank(report).Should().Be(1);
		report.Results.Labels.Should().Be("human+llm");
	}

	[Test]
	[Arguments(RelevanceLabels.Approved)]
	[Arguments(RelevanceLabels.All)]
	public async Task A_rejected_label_never_counts(RelevanceLabels mode)
	{
		var report = await RunAsync(mode, Target("/other"), Label("/other", 3, LabelStatus.Rejected));

		FirstRank(report).Should().BeNull();
		report.Results.Labels.Should().Be("human");
	}

	[Test]
	[Arguments(RelevanceLabels.Approved)]
	[Arguments(RelevanceLabels.All)]
	public async Task A_human_rating_wins_over_a_model_grade(RelevanceLabels mode)
	{
		var report = await RunAsync(mode, Target("/good"), Label("/good", 0, LabelStatus.Approved));

		FirstRank(report).Should().Be(1);
	}

	[Test]
	[Arguments(RelevanceLabels.Approved)]
	[Arguments(RelevanceLabels.All)]
	public async Task Without_an_llm_file_the_run_is_the_human_one(RelevanceLabels mode)
	{
		var report = await RunAsync(mode, Target("/other"), labels: null);

		FirstRank(report).Should().BeNull();
		report.Results.Labels.Should().Be("human");
		report.Results.HumanScorecard.Should().BeNull();
	}
}
