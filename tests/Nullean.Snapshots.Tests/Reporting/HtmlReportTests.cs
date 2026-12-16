using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using CsCheck;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Tests.Reporting;

public partial class HtmlReportTests
{
	private static readonly ReportProvenance Provenance = new(
		"0123456789abcdef0123456789abcdef01234567",
		"https://github.com/acme/shop/actions/runs/42",
		"1.2.3"
	);

	private static ChangeEntry Text(string key, string line, bool isNew = false) =>
		new(
			key,
			"txt",
			isNew,
			isNew ? null : "tests/A/.snapshots/X.verified.txt",
			".artifacts/.snapshots/received/A/X.received.txt",
			[isNew ? ["@@ line 1 @@", line] : ["@@ line 1 @@", "-old", line]],
			0,
			[],
			[]
		);

	private static ChangeReport Report(params ChangeEntry[] entries) => new(entries, [], 0, [], Provenance);

	// A 1x1 PNG, the smallest valid one.
	private static readonly byte[] Pixel = Convert.FromBase64String(
		"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="
	);

	[Test]
	public void ASmallReportMatchesItsSnapshot()
	{
		var report = new ChangeReport(
			[
				Text("A/Rendering/TableTests/Renders", "+<td>Kibana</td>"),
				Text("A/Rendering/ListTests/Renders", "+new", isNew: true),
				new ChangeEntry(
					"A/Charts/DrawTests/Draws",
					"png",
					false,
					"tests/A/.snapshots/Draws.verified.png",
					".artifacts/.snapshots/received/A/Draws.received.png",
					[],
					0,
					[new ChangeImage("verified", Pixel), new ChangeImage("received", Pixel), new ChangeImage("diff", Pixel)],
					["The zoom picture is left out."]
				),
			],
			["A/Late/Entry"],
			2,
			["A/Broken/One: access denied"],
			Provenance
		);

		// The page's own style and script, and the hashes the policy names them by, change with every tweak of either: what is
		// snapshotted is the markup around them. Their policy is checked on its own below.
		var page = HtmlReport.Render(report);
		page = StyleElement().Replace(page, "<style>(the page's style)</style>");
		page = ScriptElement().Replace(page, "<script>(the page's script)</script>");
		page = HashInPolicy().Replace(page, "sha256-(hash)");
		page = LogoSource().Replace(page, "src=\"(the logo)\"");
		page = ControlId().Replace(page, "$1(n)");
		page.Should().MatchSnapshot();
	}

	[Test]
	public void EverythingFromASnapshotIsEncoded()
	{
		const string hostile = "+</code></pre><script>alert(1)</script><img src=x onerror=alert(2)>&amp;\"'";
		var html = HtmlReport.Render(Report(Text("A/<b>Key</b>/X", hostile)));

		html.Should().Contain(Encoded(hostile));
		html.Should().NotContain("<img src=x");
		html.Should().NotContain("<b>Key</b>");
		ScriptTags(html).Should().Be(1, "the page's own script is the only one");
	}

	[Test]
	public void AnyTextInADiffStaysTextAndEndsUpEncoded() =>
		Gen.String[Gen.Char["<>&\"'/ ab;=x"], 0, 40].Sample(line =>
		{
			var html = HtmlReport.Render(Report(Text("A/B/C", "+" + line)));
			// The only markup in the page is ours: a '<' from the snapshot can only appear as &lt;.
			var encoded = WebUtility.HtmlEncode("+" + line);
			return html.Contains(encoded, StringComparison.Ordinal) && ScriptTags(html) == 1 && ImageTags(html) == 0;
		});

	[Test]
	public void AReceivedHtmlSnapshotIsShownAsSourceNeverRendered()
	{
		var html = HtmlReport.Render(Report(Text("A/Html/PageTests/Renders", "+<iframe src=\"https://example.com\"></iframe>")));

		html.Should().NotContain("<iframe");
		html.Should().Contain("&lt;iframe src=&quot;https://example.com&quot;&gt;&lt;/iframe&gt;");
	}

	[Test]
	public void TheContentSecurityPolicyAllowsOnlyThePagesOwnStyleAndScriptAndDataPictures()
	{
		var html = HtmlReport.Render(Report(Text("A/B/C", "+x")));

		var policy = WebUtility.HtmlDecode(PolicyAttribute().Match(html).Groups[1].Value);
		policy.Should().StartWith("default-src 'none'; img-src data:;").And.Contain("base-uri 'none'").And.Contain("form-action 'none'");
		policy.Should().NotContain("unsafe-inline").And.NotContain("unsafe-eval").And.NotContain("http");

		var style = StyleElement().Match(html).Groups[1].Value;
		var script = ScriptElement().Match(html).Groups[1].Value;
		policy.Should().Contain($"style-src 'sha256-{Sha256(style)}'").And.Contain($"script-src 'sha256-{Sha256(script)}'");
	}

	[Test]
	public void AFileIsLinkedOnlyUnderAnHttpsBranchAddress()
	{
		var entry = Text("A/B/C", "+x");

		string Page(string? blob) => HtmlReport.Render(Report(entry) with { Provenance = Provenance with { BlobUrl = blob } });

		Page("https://github.com/acme/shop/blob/main").Should().Contain("href=\"https://github.com/acme/shop/blob/main/tests/A/.snapshots/X.verified.txt\"");
		Page("http://github.com/acme/shop/blob/main").Should().NotContain(".snapshots/X.verified.txt\"");
		Page("javascript:alert(1)//").Should().NotContain("javascript:");
		Page(null).Should().NotContain("/blob/");
	}

	[Test]
	public void WhatChangedInsideALineIsMarkedInBothViews()
	{
		var entry = Text("A/B/C", "+Hi, Kibana!") with { Hunks = [["@@ line 1 @@", "-Hello, Kibana!", "+Hi, Kibana!", "-gone entirely", " same"]] };

		var html = HtmlReport.Render(Report(entry));

		html
			.Should()
			.Contain("<span class=\"l del\">-<mark>Hello</mark>, Kibana!</span>")
			.And
			.Contain("<span class=\"l add\">+<mark>Hi</mark>, Kibana!</span>");
		html.Should().Contain("<td class=\"del\"><mark>Hello</mark>, Kibana!</td><td class=\"add\"><mark>Hi</mark>, Kibana!</td>");
		html.Should().Contain("<span class=\"l del\">-gone entirely</span>", "a line nothing replaced is not an edit");
	}

	[Test]
	public void EveryFilterIsARadioButtonWithALabelAndARuleSoItWorksWithoutScript()
	{
		var html = HtmlReport.Render(Report(Text("A/B/C", "+x"), Text("A/B/D", "+y", isNew: true), Text("A/B/E", "+z") with { KindName = "json" }));
		var style = StyleElement().Match(html).Groups[1].Value;

		var radios = FilterRadio().Matches(html).Select(m => m.Groups[1].Value).ToList();
		radios.Should().BeEquivalentTo(["s-all", "s-changed", "s-new", "k-all", "k-0", "k-1"]);
		foreach (var id in radios)
		{
			html.Should().Contain($"<label for=\"{id}\">", "a radio without its label cannot be clicked");
			style.Should().Contain($"#{id}:checked~header label[for={id}]", "the checked option is marked");
		}

		style.Should().Contain("#s-new:checked~main .entry:not([data-state=new]){display:none}");
		style.Should().Contain("#k-1:checked~main .entry:not([data-kind=\"text\"]){display:none}");
		html
			.IndexOf("<input type=\"radio\" class=\"flt\"", StringComparison.Ordinal)
			.Should()
			.BeLessThan(html.IndexOf("<header>", StringComparison.Ordinal), "the rules reach the entries as later siblings");
	}

	[Test]
	public void AKindThatIsNotAPlainWordGetsNoFilterSoItCannotReachASelector()
	{
		var html = HtmlReport.Render(Report(
			Text("A/B/C", "+x") with { KindName = "a\"]{x" },
			Text("A/B/D", "+y") with { KindName = "ok" },
			Text("A/B/E", "+z") with { KindName = "fine" }
		));

		StyleElement().Match(html).Groups[1].Value.Should().NotContain("a\"]{x");
		FilterRadio().Matches(html).Select(m => m.Groups[1].Value).Should().Contain("k-1").And.NotContain("k-2");
	}

	[Test]
	public void ThePageLoadsNothingFromTheNetwork()
	{
		var html = HtmlReport.Render(Report(Text("A/B/C", "+x"), Text("A/B/D", "+y", isNew: true)));

		// The only href is the link to the run; there is no src but a data: picture, no @import and no url().
		NotDataSource().Count(html).Should().Be(0);
		html.Should().NotContain("@import").And.NotContain("url(").And.NotContain("<link").And.NotContain("<iframe");
		Href()
			.Matches(html)
			.Select(m => m.Groups[1].Value)
			.Should()
			.OnlyContain(h => h.StartsWith("https://github.com/acme/shop/actions/runs/", StringComparison.Ordinal));
	}

	[Test]
	public void ARunUrlThatIsNotHttpsIsNotALink()
	{
		var report = Report(Text("A/B/C", "+x")) with { Provenance = Provenance with { RunUrl = "javascript:alert(1)" } };

		HtmlReport.Render(report).Should().NotContain("javascript:").And.NotContain("<a ");
	}

	[Test]
	public void EachPictureIsInThePageOnce()
	{
		var entry = new ChangeEntry(
			"A/B/C",
			"png",
			false,
			"v.png",
			"r.png",
			[],
			0,
			[new ChangeImage("verified", Pixel), new ChangeImage("received", Pixel)],
			[]
		);

		var html = HtmlReport.Render(Report(entry));

		ImageTags(html).Should().Be(2, "swipe and onion skin are CSS over the same two pictures");
	}

	[Test]
	public void TheDigestChangesWithWhatTheReportShows()
	{
		var one = Report(Text("A/B/C", "+x"));

		one.Digest().Should().Be(Report(Text("A/B/C", "+x")).Digest()).And.MatchRegex("^[0-9a-f]{64}$");
		one.Digest().Should().NotBe(Report(Text("A/B/C", "+y")).Digest());
		one.Digest().Should().NotBe(Report(Text("A/B/D", "+x")).Digest());
	}

	[Test]
	public void AReportWithNothingInItIsEmpty()
	{
		Report().IsEmpty.Should().BeTrue();
		Report(Text("A/B/C", "+x")).IsEmpty.Should().BeFalse();
		(Report() with { OmittedKeys = ["A/B/C"] }).IsEmpty.Should().BeFalse();
	}

	private static string Encoded(string text) => WebUtility.HtmlEncode(text);

	private static int ScriptTags(string html) => ScriptStart().Count(html);

	private static int ImageTags(string html) => ImageStart().Count(html) - LogoSource().Count(html);

	[GeneratedRegex("<style>(.*?)</style>", RegexOptions.Singleline)]
	private static partial Regex StyleElement();

	[GeneratedRegex("<script>(.*?)</script>", RegexOptions.Singleline)]
	private static partial Regex ScriptElement();

	[GeneratedRegex("sha256-[A-Za-z0-9+/=]+")]
	private static partial Regex HashInPolicy();

	[GeneratedRegex("http-equiv=\"Content-Security-Policy\" content=\"([^\"]*)\"")]
	private static partial Regex PolicyAttribute();

	[GeneratedRegex("\\bsrc=\"(?!data:image/(?:png|svg\\+xml);base64,)")]
	private static partial Regex NotDataSource();

	[GeneratedRegex("href=\"([^\"]*)\"")]
	private static partial Regex Href();

	[GeneratedRegex("<script", RegexOptions.IgnoreCase)]
	private static partial Regex ScriptStart();

	// The id of a view switch is where it is in the page: it changes with anything above it.
	[GeneratedRegex(@"(?<=[\s""])([vm])\d+(?=[-""])")]
	private static partial Regex ControlId();

	[GeneratedRegex("src=\"data:image/svg\\+xml;base64,[A-Za-z0-9+/=]+\"")]
	private static partial Regex LogoSource();

	[GeneratedRegex("<input type=\"radio\" class=\"flt\" name=\"[a-z]+\" id=\"([^\"]+)\"")]
	private static partial Regex FilterRadio();

	[GeneratedRegex("<img", RegexOptions.IgnoreCase)]
	private static partial Regex ImageStart();

	private static string Sha256(string text) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
