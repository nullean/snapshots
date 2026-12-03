using AwesomeAssertions;
using Nullean.Judy.Running;
using Nullean.Snapshots.TUnit;

namespace Nullean.Snapshots.Relevance.Tests;

public class FruitTests
{
	private static readonly Dictionary<string, string[]> Answers = new(StringComparer.Ordinal)
	{
		["yellow fruit"] = ["/banana", "/lemon", "/pear"],
		["citrus"] = ["/lemon", "/orange", "/lime"],
		["red fruit"] = ["/cherry", "/apple", "/plum"],
		["tropical"] = ["/mango", "/banana", "/kiwi"],
	};

	private static DelegateTarget App() =>
		new("fruit-app", (request, _) => Task.FromResult(new SearchOutcome([.. Answers[request.Query].Select(id => new Hit(id, null, null, null))], null)));

	[Test]
	[RelevanceFiles]
	public async Task The_fruit_set_holds_its_gates_and_matches_its_snapshot(SnapshotFile file)
	{
		var report = await RelevanceRun.RunAsync(file.Path, App());

		report.Should().PassItsGates();
		report.Should().MatchRelevanceSnapshot();
	}

	[Test]
	public async Task A_gate_that_does_not_hold_fails_with_judys_report()
	{
		var broken = new DelegateTarget("fruit-app", (_, _) => Task.FromResult(new SearchOutcome([new Hit("/nothing", null, null, null)], null)));
		var report = await RelevanceRun.RunAsync("relevance/fruit.judgements.yaml", broken);

		var act = () => report.Should().PassItsGates();

		act.Should().Throw<Exception>().Which.Message.Should().Contain("gates failed").And.Contain("FAIL").And.Contain("success@1");
	}

	[Test]
	public void The_assertions_say_what_they_expected_for_another_subject()
	{
		var act = () => new object().Should().PassItsGates();

		act.Should().Throw<Exception>().Which.Message.Should().Contain("RelevanceReport");
	}
}
