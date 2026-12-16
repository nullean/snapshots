using System.IO.Abstractions.TestingHelpers;
using System.Xml.Linq;
using AwesomeAssertions;
using Nullean.Snapshots.Cli;
using Nullean.Snapshots.Tests;

namespace Nullean.Snapshots.Http.Tests;

/// <summary>What 'snap http compare' and 'snap http load' report to CI.</summary>
public class HttpCliCompareLoadReportTests
{
	private static string Catalog(bool badge) =>
		$$$"""
		## GET {{host}}/api/catalog
		status: 200 OK
		content-type: application/json; charset=utf-8

		{
		  "items": [
		    {
		{{{(badge ? "      \"badge\": \"string\",\n" : string.Empty)}}}      "price": 1.0,
		      "sku": "string"
		    }
		  ]
		}

		""".Replace("\r\n", "\n", StringComparison.Ordinal);

	private static string Relative(string path) => Path.GetRelativePath(TestProject.Root, path).Replace('\\', '/');

	private abstract class Base
	{
		public TestProject P { get; } = new();
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();
		public Dictionary<string, string?> Env { get; } = [];

		public string Junit => P.Fs.Path.Combine(P.Project.Directory, "out", "junit.xml");

		public string Summary => P.Fs.Path.Combine(P.Project.Directory, "summary.md");

		public XElement Report() => XDocument.Parse(P.Fs.File.ReadAllText(Junit)).Root!;

		public string Output => Out.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);

		public IEnumerable<string> Annotations => Output.Split('\n').Where(l => l.StartsWith("::", StringComparison.Ordinal));

		public void InActions() => (Env["GITHUB_ACTIONS"], Env["GITHUB_WORKSPACE"], Env["GITHUB_STEP_SUMMARY"]) = ("true", TestProject.Root, Summary);
	}

	private sealed class CompareRun : Base
	{
		public CompareRun(string? rules)
		{
			P.Fs.AddFile(HttpFile, new MockFileData("GET {{host}}/api/catalog\n"));
			if (rules is not null)
				P.Fs.AddFile(RulesFile, new MockFileData(rules));
		}

		public string HttpFile => P.Fs.Path.Combine(P.Project.Directory, "http", "shop.http");

		public string RulesFile => P.Fs.Path.Combine(P.Project.Directory, "http", "shop.differences");

		public Task<int> Invoke(string? junit = null, bool? githubActions = null, SiteReportOptions? page = null) =>
			new HttpCli(
				P.Fs,
				P.Project.Directory,
				Out,
				Err,
				(file, options, _) => Task.FromResult(
					new HttpTranscript(file, Catalog(options.Variables["host"].Contains("preview", StringComparison.Ordinal)), null)
				),
				k => Env.GetValueOrDefault(k)
			).CompareAsync(
				["http/shop.http"],
				"http://prod.test/",
				"http://preview.test/",
				CancellationToken.None,
				junit: junit,
				githubActions: githubActions,
				page: page
			);
	}

	[Test]
	public async Task AComparisonThatDiffersWithoutARuleIsOneFailedCaseAndAnAnnotation()
	{
		var run = new CompareRun(null);
		run.InActions();

		var exit = await run.Invoke(junit: "out/junit.xml");

		exit.Should().Be(ExitCode.Pending);
		var report = run.Report();
		report.Attribute("name")!.Value.Should().Be("snap http compare");
		var testcase = report.Elements("testcase").Should().ContainSingle().Which;
		testcase.Attribute("classname")!.Value.Should().Be("http/shop");
		testcase.Attribute("name")!.Value.Should().Be("compare");
		testcase.Element("failure")!.Value.Should().Contain("added body $.items[*].badge");
		var annotation = run.Annotations.Should().ContainSingle().Which;
		annotation.Should().StartWith($"::error file={Relative(run.HttpFile)},");
		annotation.Should().Contain("title=Comparison failed%3A http/shop");
		run.P.Fs.File.ReadAllText(run.Summary).Should().Contain("### Comparisons against http://preview.test/").And.Contain("1 failed");
	}

	[Test]
	public async Task AStaleRuleWarnsAtItsOwnLineOfTheDifferencesFile()
	{
		var run = new CompareRun("## *catalog\nadded body $.items[*].badge\nremoved body $.items[*].legacy\n");
		run.InActions();

		var exit = await run.Invoke(junit: "out/junit.xml");

		exit.Should().Be(ExitCode.Pending);
		var warning = run.Annotations.Should().ContainSingle(a => a.StartsWith("::warning", StringComparison.Ordinal)).Which;
		warning.Should().Contain($"file={Relative(run.RulesFile)},line=3").And.Contain("title=Stale rule").And.Contain("removed body $.items[*].legacy");
	}

	[Test]
	public async Task AnExplainedComparisonIsAPassedCaseWithNoAnnotations()
	{
		var run = new CompareRun("## *catalog\nadded body $.items[*].badge\n");
		run.InActions();

		var exit = await run.Invoke(junit: "out/junit.xml");

		exit.Should().Be(ExitCode.Ok);
		run.Report().Attribute("failures")!.Value.Should().Be("0");
		run.Annotations.Should().BeEmpty();
	}

	private sealed class LoadRun : Base
	{
		public HttpLoadResult Result { get; set; } = new(new HttpLoadOptions(), 0, [], [], TimeSpan.Zero);

		public LoadRun()
		{
			P.Fs.AddFile(File("shop.http"), new MockFileData("GET {{host}}/a\n"));
			P.Fs.AddFile(File("basket.http"), new MockFileData("GET {{host}}/b\n"));
		}

		public string File(string name) => P.Fs.Path.Combine(P.Project.Directory, "http", name);

		public Task<int> Invoke(string? junit = null, bool? githubActions = null) =>
			new HttpCli(
				P.Fs,
				P.Project.Directory,
				Out,
				Err,
				(file, _, _) => Task.FromResult(new HttpTranscript(file, "", null)),
				k => Env.GetValueOrDefault(k),
				(_, _, _) => Task.FromResult(Result)
			).LoadAsync(["http/*.http"], 5, 2, "3s", CancellationToken.None, junit: junit, githubActions: githubActions);
	}

	private static HttpLoadRequest Ok(int arrival, string file, string request, int ms) =>
		new(arrival, file, request, 200, TimeSpan.FromMilliseconds(ms), null);

	[Test]
	public async Task ALoadRunHasOneCasePerRequestWithTheirTotalTimeAndAFailureAtItsLine()
	{
		var run = new LoadRun();
		run.InActions();
		var options = new HttpLoadOptions { Rps = 5, Concurrency = 2, Duration = TimeSpan.FromSeconds(3) };
		var shop = run.File("shop.http");
		var basket = run.File("basket.http");
		run.Result = new HttpLoadResult(
			options,
			4,
			[
				Ok(0, shop, "GET {{host}}/a", 100),
				Ok(2, shop, "GET {{host}}/a", 300),
				new HttpLoadRequest(1, basket, "GET {{host}}/b", null, TimeSpan.FromMilliseconds(5), "GET {{host}}/b: refused") { Line = 1 },
			],
			[],
			TimeSpan.FromSeconds(3)
		);

		var exit = await run.Invoke(junit: "out/junit.xml");

		exit.Should().Be(1);
		var cases = run.Report().Elements("testcase").ToList();
		cases
			.Select(c => (c.Attribute("classname")!.Value, c.Attribute("name")!.Value, c.Attribute("time")!.Value, c.Element("failure") is not null))
			.Should()
			.Equal(("http/shop", "GET {{host}}/a", "0.4", false), ("http/basket", "GET {{host}}/b", "0.005", true));
		var annotation = run.Annotations.Should().ContainSingle().Which;
		annotation.Should().Contain($"file={Relative(basket)},line=1").And.Contain("refused");
		annotation.Split("GET {{host}}/b").Should().HaveCount(3, "the request is named by the title and the command, not again by the error");
		run.P.Fs.File.ReadAllText(run.Summary).Should().Contain("```text").And.Contain("1 failed");
	}

	[Test]
	public async Task ShedArrivalsAreInTheSummaryOnlyAndAreNotFailures()
	{
		var run = new LoadRun();
		run.InActions();
		var options = new HttpLoadOptions { Rps = 5, Concurrency = 1, Duration = TimeSpan.FromSeconds(1) };
		var shop = run.File("shop.http");
		run.Result = new HttpLoadResult(
			options,
			2,
			[Ok(0, shop, "GET {{host}}/a", 10)],
			[new HttpLoadShed(1, shop, TimeSpan.FromMilliseconds(500))],
			TimeSpan.FromSeconds(1)
		);

		var exit = await run.Invoke(junit: "out/junit.xml");

		exit.Should().Be(0);
		run.Report().Attribute("failures")!.Value.Should().Be("0");
		run.Report().Attribute("tests")!.Value.Should().Be("1");
		run.Annotations.Should().BeEmpty();
		run.P.Fs.File.ReadAllText(run.Summary).Should().Contain("shed");
	}

	[Test]
	public async Task ADifferenceNoRuleExplainsIsOnThePageAndAnExplainedOneIsNot()
	{
		var failing = new CompareRun(null);
		var options = new SiteReportOptions("report.html", false, "site-compare", false, false, null, new Dictionary<string, string?>());

		(await failing.Invoke(page: options)).Should().Be(1);

		var page = failing.P.Fs.File.ReadAllText(failing.P.Fs.Path.Combine(failing.P.Project.Directory, "report.html"));
		page.Should().Contain("data-kind=\"http\"").And.Contain("added body $.items[*].badge").And.Contain("<span class=\"key\">http/shop.http</span>");

		var explained = new CompareRun("## *catalog\nadded body $.items[*].badge\n");

		(await explained.Invoke(page: options)).Should().Be(0);

		explained.P.Fs.File.Exists(explained.P.Fs.Path.Combine(explained.P.Project.Directory, "report.html")).Should().BeFalse();
		explained.Output.Should().Contain("No differences: no report written.");
	}

	[Test]
	public async Task ADryRunWithoutPrArtifactIsAUsageErrorBeforeAnythingRuns()
	{
		var run = new CompareRun(null);
		var options = new SiteReportOptions("r.html", false, "site-compare", true, false, null, new Dictionary<string, string?>());

		(await run.Invoke(page: options)).Should().Be(ExitCode.Usage);

		run.Err.ToString().Should().Contain("--dry-run goes with --pr-artifact");
	}
}
