using AwesomeAssertions;
using CsCheck;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Tests.Reporting;

public class WordDiffTests
{
	[Test]
	public void OnlyTheWordsThatChangedAreMarked()
	{
		var (removed, added) = WordDiff.Mark("Hello, Kibana!", "Hi, Kibana!");

		removed.Should().Be("<mark>Hello</mark>, Kibana!");
		added.Should().Be("<mark>Hi</mark>, Kibana!");
	}

	[Test]
	public void AnAppendedPhraseIsOneMark()
	{
		var (removed, added) = WordDiff.Mark("Welcome to the demo.", "Welcome to the demo, enjoy.");

		removed.Should().Be("Welcome to the demo.");
		added.Should().Be("Welcome to the demo<mark>, enjoy</mark>.");
	}

	[Test]
	public void LinesThatShareNoWordAreNotMarked()
	{
		var (removed, added) = WordDiff.Mark("alpha beta", "gamma delta");

		removed.Should().Be("alpha beta");
		added.Should().Be("gamma delta");
	}

	[Test]
	public void MarkupInALineIsEncodedAroundTheMarks()
	{
		var (removed, added) = WordDiff.Mark("<td>Kibana</td>", "<td>kibana</td>");

		removed.Should().Be("&lt;td&gt;<mark>Kibana</mark>&lt;/td&gt;");
		added.Should().Be("&lt;td&gt;<mark>kibana</mark>&lt;/td&gt;");
	}

	[Test]
	public void ALongLineIsLeftWithoutMarks()
	{
		var line = string.Join(' ', Enumerable.Range(0, 500));

		WordDiff.Mark(line, line + " x").Added.Should().NotContain("<mark>");
	}

	[Test]
	public void AnyTwoLinesKeepTheirTextAndOnlyOurMarks() =>
		Gen
			.String[Gen.Char["<>&\"' ab1;=x"], 0, 30]
			.Select(Gen.String[Gen.Char["<>&\"' ab1;=x"], 0, 30])
			.Sample((a, b) =>
			{
				var (removed, added) = WordDiff.Mark(a, b);

				string Plain(string html) => System.Net.WebUtility.HtmlDecode(html.Replace("<mark>", "").Replace("</mark>", ""));

				return Plain(removed) == a && Plain(added) == b && !removed.Replace("<mark>", "").Replace("</mark>", "").Contains('<');
			});
}
