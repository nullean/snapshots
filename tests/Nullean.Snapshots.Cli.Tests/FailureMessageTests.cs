using AwesomeAssertions;

namespace Nullean.Snapshots.Cli.Tests;

public class FailureMessageTests
{
	private const string Message =
		"""
		Journey differs between baseline and target: tests/Acme.Tests/journeys/shop.journey
		2 unexplained difference(s):
		$[1].tree[0].children[2] unexpected in actual
		$[3].screenshot differs
		Rules that would explain them:
		  ignore $[1].tree[0]
		Baseline: a.md
		Target: b.md
		""";

	[Test]
	public void TheConsoleMessageIsCutIntoItsParts()
	{
		var m = FailureMessage.Parse(Message);

		m.IsStructured.Should().BeTrue();
		m.Source.Should().Be("tests/Acme.Tests/journeys/shop.journey");
		m.Summary.Should().Be("2 difference(s) no rule explains");
		m.Differences.Should().Equal("$[1].tree[0].children[2] unexpected in actual", "$[3].screenshot differs");
		m.Sections.Should().ContainSingle().Which.Lines.Should().Equal("ignore $[1].tree[0]");
	}

	[Test]
	public void AMessageItDoesNotKnowIsLeftWhole() => FailureMessage.Parse("something else entirely").IsStructured.Should().BeFalse();

	[Test]
	public void TheStepOfADifferenceComesFromItsPath()
	{
		FailureMessage.StepOf("$[3].screenshot differs").Should().Be(3);
		FailureMessage.StepOf("$.tree").Should().BeNull();
	}
}
