using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Nullean.Snapshots.Cli;
using Nullean.Snapshots.Images;

namespace Nullean.Snapshots.Cli.Tests;

public partial class ReportTests : IDisposable
{
	private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\repo" : "/repo";

	// Shapes only, none is a real credential.
	private const string Token = "ghp_0123456789abcdefghijABCDEFGHIJ012345";

	private readonly MockFileSystem _fs = new();
	private readonly StringWriter _out = new();
	private readonly StringWriter _err = new();
	private readonly Dictionary<string, string?> _env = [];

	public void Dispose()
	{
		_out.Dispose();
		_err.Dispose();
		GC.SuppressFinalize(this);
	}

	private string P(params string[] parts) => _fs.Path.Combine([Root, .. parts]);

	private string Received(params string[] parts) => P([".artifacts", ".snapshots", "received", "Acme.Tests", .. parts]);

	private string Verified(params string[] parts) => P(["tests", "Acme.Tests", ".snapshots", .. parts]);

	private SnapCli Cli(string? root = null) => new(_fs, root ?? Root, _out, _err, _env);

	public ReportTests()
	{
		_fs.AddFile(P("tests", "Acme.Tests", "Acme.Tests.csproj"), new("<Project />"));
		_fs.AddFile(Received(ReceivedMarker.FileName), new("project=Acme.Tests\nverified=../../../../tests/Acme.Tests/.snapshots\n"));
	}

	private void Text(string name, string verified, string received)
	{
		if (verified.Length > 0)
			_fs.AddFile(Verified("Rendering", $"{name}.verified.txt"), new(verified));
		_fs.AddFile(Received("Rendering", $"{name}.received.txt"), new(received));
	}

	private string Page() => _fs.File.ReadAllText(P("report.html"));

	[Test]
	public async Task WithNothingPendingNoReportIsWrittenAndItIsNotAFailure()
	{
		(await Cli().ReportAsync("report.html", images: true, redact: null)).Should().Be(ExitCode.Ok);

		_fs.File.Exists(P("report.html")).Should().BeFalse("a report that says nothing changed is noise");
		_out.ToString().Should().Contain("No pending snapshots: no report written.");
	}

	[Test]
	public async Task WritesTheDiffOfEachPendingSnapshotAndNamesHowToAcceptIt()
	{
		Text("Table", "a\nb\nc\n", "a\n<B onclick=x>\nc\n");
		Text("List", "", "new\n");

		(await Cli().ReportAsync("report.html", images: true, redact: null)).Should().Be(ExitCode.Ok);

		var page = Page();
		page.Should().Contain("2 snapshots differ: 1 changed, 1 new");
		page.Should().Contain("Acme.Tests/Rendering/Table").And.Contain("Acme.Tests/Rendering/List");
		page.Should().Contain("&lt;B onclick=x&gt;").And.NotContain("<B onclick");
		page.Should().Contain("<span class=\"l del\">-b</span>").And.Contain("<span class=\"l add\">+new</span>");
		page.Should().Contain("snap accept Acme.Tests/Rendering/Table");
		_out.ToString().Should().Contain("Wrote report.html: 2 changed snapshot(s).");
	}

	[Test]
	public async Task ItNeedsAFileToWriteTo()
	{
		Text("Table", "a\n", "b\n");

		(await Cli().ReportAsync(html: null, images: true, redact: null)).Should().Be(ExitCode.Usage);

		_err.ToString().Should().Contain("Pass --html <file>");
	}

	[Test]
	public async Task MasksCredentialsInTheTextBeforeTheyAreWritten()
	{
		_env["DEPLOY_TOKEN"] = "an-env-token-value";
		Text("Headers", "authorization: Bearer old\n", $"authorization: Bearer new\nx-github: {Token}\nenv: an-env-token-value\n");

		(await Cli().ReportAsync("report.html", images: true, redact: null)).Should().Be(ExitCode.Ok);

		var page = Page();
		page.Should().NotContain(Token).And.NotContain("Bearer new").And.NotContain("an-env-token-value");
		page.Should().Contain("x-github: ***").And.Contain("env: ***");
		page.Should().Contain("4 values were masked", "the old header, the new one, the token and the variable: the page says how many, never which");
		_out.ToString().Should().NotContain(Token, "the command's own output is not a way around the mask");
	}

	[Test]
	public async Task ACustomPatternIsMaskedToo()
	{
		Text("Ids", "id acme-1\n", "id acme-1234\n");

		(await Cli().ReportAsync("report.html", images: true, redact: ["acme-[0-9]{4}"])).Should().Be(ExitCode.Ok);

		Page().Should().NotContain("acme-1234").And.Contain("id <mark>***</mark>");
	}

	[Test]
	public async Task AnInvalidPatternIsAUsageError()
	{
		Text("Ids", "a\n", "b\n");

		(await Cli().ReportAsync("report.html", images: true, redact: ["(unclosed"])).Should().Be(ExitCode.Usage);

		_fs.File.Exists(P("report.html")).Should().BeFalse();
		_err.ToString().Should().Contain("'(unclosed' is not a valid regular expression");
	}

	[Test]
	public async Task ASecretThatChangedLooksUnchangedSoNeitherValueIsShown()
	{
		_env["DEPLOY_TOKEN"] = "old-token-value";
		Text("Same", "k: old-token-value\n", "k: old-token-value\n");
		Text("Rotated", "k: old-token-value\n", "k: ***\n");

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().Contain("differ only in values masked in this report");
	}

	[Test]
	public async Task OnGitHubActionsEachMaskedValueIsRegisteredWithTheRunnerSoTheLogHidesItToo()
	{
		_env["GITHUB_ACTIONS"] = "true";
		Text("Headers", "a\n", $"{Token}\n");

		await Cli().ReportAsync("report.html", images: true, redact: null);

		_out.ToString().ReplaceLineEndings("\n").Split('\n').Should().Contain($"::add-mask::{Token}");
	}

	[Test]
	public async Task OffGitHubActionsNothingIsRegisteredWithARunner()
	{
		Text("Headers", "a\n", $"{Token}\n");

		await Cli().ReportAsync("report.html", images: true, redact: null);

		_out.ToString().Should().NotContain("::add-mask::");
	}

	[Test]
	public async Task StaleReceivedFilesAreOutputOfAnEarlierRunSoTheyAreLeftOut()
	{
		var start = new DateTime(2026, 11, 11, 12, 0, 0, DateTimeKind.Utc);
		_fs.AddFile(Received(RunManifest.FileName), new(RunManifest.Header(new DateTimeOffset(start))));
		Text("Old", "a\n", "mutated\n");
		_fs.File.SetLastWriteTimeUtc(Received("Rendering", "Old.received.txt"), start.AddHours(-1));
		Text("Fresh", "a\n", "b\n");
		_fs.File.SetLastWriteTimeUtc(Received("Rendering", "Fresh.received.txt"), start.AddMinutes(3));

		await Cli().ReportAsync("report.html", images: true, redact: null);

		var page = Page();
		page.Should().Contain("Acme.Tests/Rendering/Fresh").And.NotContain("Acme.Tests/Rendering/Old").And.NotContain("mutated");
		_out.ToString().Should().Contain("Left 1 stale received file(s) out of the report");
	}

	[Test]
	public async Task OnlyStaleFilesMeansNoReport()
	{
		var start = new DateTime(2026, 11, 11, 12, 0, 0, DateTimeKind.Utc);
		_fs.AddFile(Received(RunManifest.FileName), new(RunManifest.Header(new DateTimeOffset(start))));
		Text("Old", "a\n", "mutated\n");
		_fs.File.SetLastWriteTimeUtc(Received("Rendering", "Old.received.txt"), start.AddHours(-1));

		(await Cli().ReportAsync("report.html", images: true, redact: null)).Should().Be(ExitCode.Ok);

		_fs.File.Exists(P("report.html")).Should().BeFalse();
	}

	[Test]
	public async Task ALargeDiffIsCutAndSaysHowMuch()
	{
		Text("Big", "", string.Concat(Enumerable.Range(0, 1000).Select(i => $"line {i}\n")));

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().Contain("more diff lines are not shown").And.Contain("line 0").And.NotContain("line 999");
	}

	[Test]
	public async Task AFileTooLargeToDiffIsSaidNotRead()
	{
		_fs.AddFile(Received("Rendering", "Huge.received.txt"), new(new string('x', (int)Nullean.Snapshots.Reporting.ReportLimits.MaxTextBytes + 1)));

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().Contain("too large to show here");
	}

	[Test]
	public async Task WritesOutsideTheRootOnlyWhereAskedAndCreatesTheFolder()
	{
		Text("Table", "a\n", "b\n");

		(await Cli().ReportAsync(P("out", "deep", "report.html"), images: true, redact: null)).Should().Be(ExitCode.Ok);

		_fs.File.Exists(P("out", "deep", "report.html")).Should().BeTrue();
	}

	// A picture the report embeds is the one this tool encoded, not the file the test run wrote.

	private static byte[] Png(int width = 2, int height = 2, byte shade = 0x80) =>
		Nullean.Snapshots.Images.Png.Encode(new RgbaImage(width, height, [.. Enumerable.Repeat(shade, width * height * 4)]));

	/// <summary>A valid PNG with a text chunk and bytes after its end, the places a secret hides.</summary>
	private static byte[] PngWithBaggage(byte[] png)
	{
		var end = png.Length - 12;
		var data = Encoding.ASCII.GetBytes("Comment\0SECRETMETADATA");
		var chunk = new List<byte>();
		chunk.AddRange(BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(data.Length)));
		var typeAndData = Encoding.ASCII.GetBytes("tEXt").Concat(data).ToArray();
		chunk.AddRange(typeAndData);
		chunk.AddRange(
			BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(Nullean.Snapshots.Images.Png.Crc32.Compute(typeAndData)))
		);
		return [.. png[..end], .. chunk, .. png[end..], .. Encoding.ASCII.GetBytes("TRAILINGSECRET")];
	}

	private void Image(byte[] verified, byte[] received, params (string Suffix, byte[] Bytes)[] attachments)
	{
		_fs.AddFile(Verified("Charts", "Draws.verified.png"), new(verified));
		_fs.AddFile(Received("Charts", "Draws.received.png"), new(received));
		foreach (var (suffix, bytes) in attachments)
			_fs.AddFile(Received("Charts", $"Draws.received-{suffix}.png"), new(bytes));
	}

	private static IEnumerable<byte[]> Embedded(string page) => EmbeddedPicture().Matches(page).Select(m => Convert.FromBase64String(m.Groups[1].Value));

	[GeneratedRegex("src=\"data:image/png;base64,([A-Za-z0-9+/=]+)\"")]
	private static partial Regex EmbeddedPicture();

	[Test]
	public async Task AnImageSnapshotShowsItsPicturesAndTheDiffTheTestWrote()
	{
		Image(Png(shade: 0x10), Png(shade: 0xF0), ("diff", Png(shade: 0x80)), ("zoom", Png(shade: 0x90)));

		(await Cli().ReportAsync("report.html", images: true, redact: null)).Should().Be(ExitCode.Ok);

		var page = Page();
		page
			.Should()
			.Contain("class=\"l-diff\"")
			.And
			.Contain("class=\"l-zoom\"")
			.And
			.Contain("class=\"l-onion\"")
			.And
			.MatchRegex("class=\"vw m-zoom\" name=\"m\\d+\" id=\"m\\d+-zoom\" checked");
		Embedded(page).Should().HaveCount(4);
	}

	[Test]
	public async Task EveryEmbeddedPictureIsEncodedAgainSoNoMetadataOrTrailingBytesTravel()
	{
		var withBaggage = PngWithBaggage(Png());
		Encoding.ASCII.GetString(withBaggage).Should().Contain("SECRETMETADATA").And.Contain("TRAILINGSECRET", "the fixture does hide something");
		Image(withBaggage, withBaggage, ("diff", withBaggage));

		await Cli().ReportAsync("report.html", images: true, redact: null);

		var pictures = Embedded(Page()).ToList();
		pictures.Should().HaveCount(3);
		foreach (var picture in pictures)
		{
			var text = Encoding.ASCII.GetString(picture);
			text.Should().NotContain("SECRETMETADATA").And.NotContain("tEXt").And.NotContain("TRAILINGSECRET");
			Nullean.Snapshots.Images.Png.Decode(picture).Width.Should().Be(2, "it is still the picture");
		}
	}

	[Test]
	public async Task AFileThatIsNotAPngIsNotEmbedded()
	{
		Image(Png(), Encoding.ASCII.GetBytes("\0<script>alert(1)</script>"));

		await Cli().ReportAsync("report.html", images: true, redact: null);

		var page = Page();
		Embedded(page).Should().HaveCount(1, "only the verified picture is valid");
		page.Should().Contain("The received picture is not a PNG this tool can read").And.NotContain("<script>alert(1)");
	}

	[Test]
	public async Task NoImagesLeavesEveryPictureOutAndSaysSo()
	{
		Image(Png(), Png(shade: 0xF0), ("diff", Png()));

		await Cli().ReportAsync("report.html", images: false, redact: null);

		var page = Page();
		Embedded(page).Should().BeEmpty();
		page.Should().NotContain("data:image/png").And.Contain("--no-images");
	}

	[Test]
	public async Task APictureOverTheLimitIsLeftOutAndTheRestStay()
	{
		// Noise does not compress: a 700 x 700 one is over 1.5 MiB as a PNG.
		var noise = new byte[700 * 700 * 4];
		new Random(7).NextBytes(noise);
		Image(Png(), Png(shade: 0xF0), ("diff", Nullean.Snapshots.Images.Png.Encode(new RgbaImage(700, 700, noise))));

		await Cli().ReportAsync("report.html", images: true, redact: null);

		var page = Page();
		Embedded(page).Should().HaveCount(2);
		page.Should().Contain("The diff picture is").And.Contain("over the 1,536 KiB limit");
	}

	[Test]
	public async Task ASymlinkOutOfTheRootIsSkippedNotFollowed()
	{
		if (OperatingSystem.IsWindows())
			return; // creating a symlink needs a privilege a runner may not have
		var real = new FileSystem();
		var directory = real.Directory.CreateTempSubdirectory("snap-report-").FullName;
		try
		{
			var repo = real.Path.Combine(directory, "repo");
			var outside = real.Path.Combine(directory, "outside.txt");
			real.File.WriteAllText(outside, "TOPSECRET from outside the repository\n");
			var received = real.Path.Combine(repo, ".artifacts", ".snapshots", "received", "Acme.Tests");
			real.Directory.CreateDirectory(received);
			real.File.WriteAllText(
				real.Path.Combine(received, ReceivedMarker.FileName),
				"project=Acme.Tests\nverified=../../../../tests/Acme.Tests/.snapshots\n"
			);
			real.File.WriteAllText(real.Path.Combine(repo, "tests", "Acme.Tests", "Acme.Tests.csproj").EnsureDirectory(real), "<Project />");
			real.File.WriteAllText(real.Path.Combine(received, "Fine.received.txt"), "fine\n");
			real.File.CreateSymbolicLink(real.Path.Combine(received, "Link.received.txt"), outside);

			var cli = new SnapCli(real, repo, _out, _err, _env);

			(await cli.ReportAsync("report.html", images: true, redact: null)).Should().Be(ExitCode.Ok);

			var page = real.File.ReadAllText(real.Path.Combine(repo, "report.html"));
			page.Should().Contain("Acme.Tests/Fine").And.NotContain("TOPSECRET");
		}
		finally
		{
			real.Directory.Delete(directory, recursive: true);
		}
	}

	private void Typed(string name, string extension, string verified, string received)
	{
		_fs.AddFile(Verified("Data", $"{name}.verified.{extension}"), new(verified));
		_fs.AddFile(Received("Data", $"{name}.received.{extension}"), new(received));
	}

	[Test]
	public async Task AJsonSnapshotGetsATableOfItsTreeDifferences()
	{
		Typed("Items", "json", "{\n  \"meta\": {\n    \"name\": \"kibana\"\n  }\n}\n", "{\n  \"meta\": {\n    \"name\": \"Kibana\"\n  }\n}\n");

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().Contain("<table class=\"tree\">").And.Contain("<code>$.meta.name</code>").And.Contain("expected &quot;kibana&quot;");
	}

	[Test]
	public async Task AYamlSnapshotGetsATableToo()
	{
		Typed("Config", "yml", "a: 1\nb: two\n", "a: 1\nb: three\n");

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().Contain("<table class=\"tree\">").And.Contain("<code>$.b</code>");
	}

	[Test]
	public async Task AnApiChangeShowsItsVersionVerdictAboveTheChanges()
	{
		const string head = "assembly Lib\n\nnamespace Lib\n  class Widget\n";
		Typed("Api", "api", head + "    void Draw()\n    void Hide()\n", head + "    void Draw()\n");

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().Contain("<p class=\"verdict breaking\">Suggested version change: Major (1 breaking)</p>").And.Contain("removed void Hide()");
	}

	[Test]
	public async Task AFileTheFormatCannotReadStillHasItsLineDiff()
	{
		Typed("Broken", "json", "{\"a\":1}\n", "{not json\n");

		(await Cli().ReportAsync("report.html", images: true, redact: null)).Should().Be(ExitCode.Ok);

		Page().Should().NotContain("<table class=\"tree\">").And.Contain("{not json");
	}

	[Test]
	public async Task ASecretInAJsonDifferenceIsMaskedInTheTable()
	{
		Typed("Secrets", "json", "{\"k\": \"x\"}\n", $"{{\"k\": \"{Token}\"}}\n");

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().Contain("<table class=\"tree\">").And.NotContain(Token);
	}

	[Test]
	public async Task EveryChangedTextSnapshotCanBeReadSideBySide()
	{
		Text("Table", "one\ntwo\nthree\n", "one\n2\ntwo-and-a-half\nthree\n");

		await Cli().ReportAsync("report.html", images: true, redact: null);

		var page = Page();
		page.Should().Contain("<div class=\"difview\">").And.Contain("class=\"vw vs\"").And.Contain("Side by side").And.Contain("<table class=\"diff sbs\">");
		page.Should().Contain("<td class=\"del\">two</td><td class=\"add\">2</td>").And.Contain("<td class=\"empty\"></td><td class=\"add\">");
		page.Should().Contain("<td class=\"ctx\">one</td><td class=\"ctx\">one</td>");
	}

	[Test]
	public async Task TheHeaderCarriesTheAnimatedMarkAsAnImageSoThePolicyNeedsNoStyleForIt()
	{
		Text("Table", "a\n", "b\n");

		await Cli().ReportAsync("report.html", images: true, redact: null);

		var page = Page();
		page.Should().Contain("<img class=\"logo\" alt=\"snapshots\"").And.Contain("data:image/svg+xml;base64,");
		page.Should().NotContain("<svg", "an inline svg would carry its own <style>, which the policy does not allow");
	}

	[Test]
	public async Task AVerifiedPathLinksToItsFileOnTheBranchTheTestsRanOn()
	{
		Text("Table", "a\n", "b\n");
		_env["GITHUB_SERVER_URL"] = "https://github.com";
		_env["GITHUB_REPOSITORY"] = "acme/shop";
		_env["GITHUB_HEAD_REF"] = "feature/cart";
		_env["GITHUB_WORKSPACE"] = Root;

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page()
			.Should()
			.Contain("<a href=\"https://github.com/acme/shop/blob/feature/cart/tests/Acme.Tests/.snapshots/Rendering/Table.verified.txt\"")
			.And
			.NotContain("blob/feature/cart/.artifacts", "a received file is not in the repository");
	}

	[Test]
	public async Task APullRequestFromAForkLinksToTheForksBranch()
	{
		Text("Table", "a\n", "b\n");
		_env["GITHUB_SERVER_URL"] = "https://github.com";
		_env["GITHUB_REPOSITORY"] = "acme/shop";
		_env["GITHUB_EVENT_NAME"] = "pull_request";
		_env["GITHUB_EVENT_PATH"] = "/event.json";
		_fs.AddFile("/event.json", new("""{"pull_request":{"head":{"ref":"fix-it","repo":{"full_name":"ada/shop"}}}}"""));

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().Contain("https://github.com/ada/shop/blob/fix-it/tests/Acme.Tests/");
	}

	[Test]
	public async Task ThePageNamesThePullRequestsHeadCommitAndNotTheMergeCommit()
	{
		Text("Table", "a\n", "b\n");
		_env["GITHUB_EVENT_NAME"] = "pull_request";
		_env["GITHUB_EVENT_PATH"] = "/event.json";
		_env["GITHUB_SHA"] = "aaaaaaaaaaaaaaaa";
		_fs.AddFile("/event.json", new("""{"pull_request":{"number":3,"head":{"sha":"bbbbbbbbbbbbbbbb","ref":"x"}}}"""));

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().Contain("bbbbbbbbbbbb").And.NotContain("aaaaaaaaaaaa");
	}

	[Test]
	public async Task APushNamesTheCommitTheJobRanFor()
	{
		Text("Table", "a\n", "b\n");
		_env["GITHUB_SHA"] = "cccccccccccccccc";

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().Contain("cccccccccccc");
	}

	[Test]
	public async Task WithoutAGitHubEnvironmentPathsAreNotLinked()
	{
		Text("Table", "a\n", "b\n");

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().NotContain("<a href=");
	}

	[Test]
	public async Task AServerThatIsNotHttpsGetsNoLinks()
	{
		Text("Table", "a\n", "b\n");
		_env["GITHUB_SERVER_URL"] = "javascript:alert(1)//";
		_env["GITHUB_REPOSITORY"] = "acme/shop";
		_env["GITHUB_SHA"] = "0123456789abcdef";

		await Cli().ReportAsync("report.html", images: true, redact: null);

		Page().Should().NotContain("<a href=").And.NotContain("javascript:");
	}
}

internal static class PathExtensions
{
	public static string EnsureDirectory(this string file, IFileSystem fs)
	{
		fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(file)!);
		return file;
	}
}
