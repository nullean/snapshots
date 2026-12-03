using AwesomeAssertions;

namespace Nullean.Snapshots.Tests;

public class ToleratedDifferenceTests
{
	private const string Key = "Rendering/HtmlTests/RendersTable";

	/// <summary>A format that says whether a difference is tolerated, so the engine's handling is tested on its own.</summary>
	private sealed class Lenient(bool tolerated) : SnapshotFormat
	{
		public override string Name => "Lenient";

		public override string Extension => "txt";

		public override SnapshotComparison Compare(string verified, string actual) =>
			verified == actual ? SnapshotComparison.Match : new SnapshotComparison(false, [["line changed"]], Summary: "a small move") { Tolerated = tolerated };
	}

	private static SnapshotResult Match(TestProject p, string actual, bool tolerated) =>
		p.Engine.Match(actual, new Lenient(tolerated), p.Site(), null, null, null);

	[Test]
	public void A_tolerated_difference_passes_keeps_the_verified_file_and_writes_the_received_one()
	{
		var p = new TestProject();
		p.AddVerified(Key, "a\n");

		var result = Match(p, "b", tolerated: true);

		result.Passed.Should().BeTrue();
		result.FailureMessage.Should().BeNull();
		p.Read(p.VerifiedFile(Key)).Should().Be("a\n");
		p.Read(p.ReceivedFile(Key)).Should().Be("b\n");
	}

	[Test]
	public void The_note_says_what_differed_and_how_to_review_it()
	{
		var p = new TestProject();
		p.AddVerified(Key, "a\n");

		var result = Match(p, "b", tolerated: true);

		result.Note.Should().Contain("a small move").And.Contain("line changed").And.Contain("snap");
	}

	[Test]
	public void A_difference_that_is_not_tolerated_still_fails()
	{
		var p = new TestProject();
		p.AddVerified(Key, "a\n");

		var result = Match(p, "b", tolerated: false);

		result.Passed.Should().BeFalse();
		result.FailureMessage.Should().Contain("a small move");
		result.Note.Should().BeNull();
	}

	[Test]
	public void A_missing_verified_file_fails_even_for_a_format_that_tolerates()
	{
		var p = new TestProject();

		var result = Match(p, "b", tolerated: true);

		result.Passed.Should().BeFalse();
		result.FailureMessage.Should().Contain("is new");
	}

	[Test]
	public void A_later_match_removes_the_received_file_a_tolerated_run_left()
	{
		var p = new TestProject();
		p.AddVerified(Key, "a\n");
		Match(p, "b", tolerated: true);

		var result = Match(p, "a", tolerated: true);

		result.Passed.Should().BeTrue();
		result.Note.Should().BeNull();
		p.Fs.File.Exists(p.ReceivedFile(Key)).Should().BeFalse();
	}

	[Test]
	public void Accepting_writes_the_verified_file_and_leaves_no_note()
	{
		var p = new TestProject();
		p.Environment["SNAPSHOT_ACCEPT"] = "1";
		p.AddVerified(Key, "a\n");

		var result = Match(p, "b", tolerated: true);

		result.Passed.Should().BeTrue();
		result.Note.Should().BeNull();
		p.Read(p.VerifiedFile(Key)).Should().Be("b\n");
		p.Fs.File.Exists(p.ReceivedFile(Key)).Should().BeFalse();
	}
}
