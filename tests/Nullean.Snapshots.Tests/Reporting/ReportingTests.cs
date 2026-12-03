using System.IO.Abstractions.TestingHelpers;
using AwesomeAssertions;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Tests.Reporting;

public class ReportingTests
{
	private static readonly ReportSpec Spec = new("Requests", "Request", "requests") { Rerun = "snap run {id}" };

	private static CheckResult Passed(string id, double seconds = 1) => new("", id, CheckStatus.Passed, TimeSpan.FromSeconds(seconds)) { File = id + ".http" };

	private static CheckResult Failed(string id, string message = "boom", int? line = 3, string? command = "GET /x") =>
		new("", id, CheckStatus.Failed, TimeSpan.FromSeconds(2))
		{
			File = id + ".http",
			Problem = new CheckProblem(command ?? "failed", $"{id}.http:{line}: {command}\n{message}", message) { Command = command, Line = line },
		};

	[Test]
	public void JUnitIsOneCasePerCheckWithTheVerdictFirstAndTheEarlierAttemptsAfterIt()
	{
		var flaky = new CheckResult("a", "flaky", CheckStatus.Passed, TimeSpan.FromMilliseconds(1500))
		{
			EarlierAttempts = [new CheckProblem("step", "a/flaky:2: step\nslow", "slow")],
		};
		var rerun = new CheckResult("a/b", "stuck", CheckStatus.Failed, TimeSpan.FromSeconds(3))
		{
			Problem = new CheckProblem("step", "last", "last"),
			EarlierAttempts = [new CheckProblem("step", "first", "first")],
		};
		var skipped = new CheckResult("", "off", CheckStatus.Skipped, TimeSpan.Zero) { SkipReason = "known fault: #12" };

		var xml = JUnitReport.Render("suite", [flaky, rerun, skipped, Passed("ok", 0.0004)]);

		xml.Should().Be(
			"""
			<?xml version="1.0" encoding="utf-8"?>
			<testsuite name="suite" tests="4" failures="1" skipped="1" time="4.5">
			  <testcase classname="a" name="flaky" time="1.5">
			    <flakyFailure message="step">a/flaky:2: step
			slow</flakyFailure>
			  </testcase>
			  <testcase classname="a/b" name="stuck" time="3">
			    <failure message="step">last</failure>
			    <rerunFailure message="step">first</rerunFailure>
			  </testcase>
			  <testcase classname="" name="off" time="0">
			    <skipped message="known fault: #12" />
			  </testcase>
			  <testcase classname="" name="ok" time="0" />
			</testsuite>
			""".ReplaceLineEndings(
				Environment.NewLine
			)
		);
	}

	[Test]
	public void JUnitEscapesWhatXmlNeedsEscaped()
	{
		var result = new CheckResult("c<l>", "n&\"m\"", CheckStatus.Failed, TimeSpan.Zero) { Problem = new CheckProblem("a \"q\" <b>", "x < y && z > w", "") };

		var xml = JUnitReport.Render("s&s", [result]);

		xml.Should().Contain("name=\"s&amp;s\"").And.Contain("classname=\"c&lt;l&gt;\"").And.Contain("name=\"n&amp;&quot;m&quot;\"");
		xml.Should().Contain("message=\"a &quot;q&quot; &lt;b&gt;\"").And.Contain(">x &lt; y &amp;&amp; z &gt; w</failure>");
	}

	[Test]
	public void JUnitIsWrittenWithoutAByteOrderMarkAndTheFolderIsCreated()
	{
		var fs = new MockFileSystem();

		JUnitReport.Write(fs, fs.Path.Combine(fs.Path.GetFullPath("."), "out", "deep", "r.xml"), JUnitReport.Render("s", [Passed("a")]));

		var bytes = fs.File.ReadAllBytes(fs.Path.Combine(fs.Path.GetFullPath("."), "out", "deep", "r.xml"));
		bytes[..5].Should().Equal("<?xml"u8.ToArray());
	}

	[Test]
	public void AnErrorAnnotationNamesTheFileTheLineAndTheCommand()
	{
		var lines = GitHubActionsReport.Annotations(Spec, [Failed("api/users", "expected 200, got 500")], null);

		lines.Should().Equal("::error file=api/users.http,line=3,title=Request failed%3A api/users::GET /x%0Aexpected 200, got 500");
	}

	[Test]
	public void AFactFlaggedForTheAnnotationIsAddedToIt()
	{
		var result = Failed("p") with
		{
			Problem = new CheckProblem("t", "d", "m")
			{
				Facts = [new CheckFact("Page", "http://x/", InAnnotation: true), new CheckFact("Shot", "a.png", Code: true)]
			},
		};

		GitHubActionsReport.Annotations(Spec, [result], null).Should().Equal("::error file=p.http,title=Request failed%3A p::m%0APage: http://x/");
	}

	[Test]
	public void OnlyTenErrorsAreAnnotatedAndTheRestAreCountedInOneWarning()
	{
		var results = Enumerable.Range(1, 12).Select(i => Failed("r" + i)).ToList();

		var lines = GitHubActionsReport.Annotations(Spec, results, null);

		lines.Should().HaveCount(11);
		lines.Count(l => l.StartsWith("::error ", StringComparison.Ordinal)).Should().Be(10);
		lines[^1].Should().Be("::warning title=Requests::2 more failed requests have no annotation: see the step summary.");
	}

	[Test]
	public void AFlakyCheckIsAWarningAtTheLineOfItsFirstFailure()
	{
		var flaky = new CheckResult("", "f", CheckStatus.Passed, TimeSpan.FromSeconds(1))
		{
			File = "f.http",
			EarlierAttempts = [new CheckProblem("t", "d", "slow") { Line = 7, Command = "GET /f" }],
		};

		GitHubActionsReport
			.Annotations(Spec, [flaky], null)
			.Should()
			.Equal("::warning file=f.http,line=7,title=Request flaky%3A f passed on attempt 2::GET /f%0Aslow");
	}

	[Test]
	public void AWarningOfACheckIsAnAnnotationAtItsOwnLineAndSkippedChecksHaveNoOtherAnnotation()
	{
		var known = new CheckResult("", "k", CheckStatus.Skipped, TimeSpan.Zero)
		{
			File = "k.http",
			SkipReason = "known fault",
			Warnings = [new CheckWarning("Known fault", "see #12", "k.http", 4)],
		};

		GitHubActionsReport.Annotations(Spec, [known], null).Should().Equal("::warning file=k.http,line=4,title=Known fault::see #12");
	}

	[Test]
	[Arguments("/work/space/api/a.http", "/work/space", "api/a.http")]
	[Arguments("/work/space/api/a.http", "/work/space/", "api/a.http")]
	[Arguments("/elsewhere/a.http", "/work/space", null)]
	[Arguments("/work/spaceship/a.http", "/work/space", null)]
	[Arguments("/work/space/a.http", null, null)]
	[Arguments("/work/space/a.http", "", null)]
	[Arguments("api\\a.http", null, "api/a.http")]
	[Arguments("api/a.http", "/work/space", "api/a.http")]
	public void TheAnnotationPathIsRelativeToTheWorkspace(string path, string? workspace, string? expected) =>
		GitHubActionsReport.AnnotationFile(path, workspace).Should().Be(expected);

	[Test]
	public void AFileOutsideTheWorkspaceGetsNoFileAndNoLine()
	{
		var result = Failed("x") with { File = "/elsewhere/x.http" };

		GitHubActionsReport.Annotations(Spec, [result], "/work").Should().Equal("::error title=Request failed%3A x::GET /x%0Aboom");
	}

	[Test]
	public void WorkflowCommandDataAndPropertiesAreEscaped()
	{
		GitHubActionsReport.Escape("100%\r\nnext: a, b").Should().Be("100%25%0D%0Anext: a, b");
		GitHubActionsReport.EscapeProperty("a: b, c").Should().Be("a%3A b%2C c");
		GitHubActionsReport.Group("a\nb").Should().Be("::group::a b");
	}

	[Test]
	public void TheSummaryListsTheChecksThatRanAndEachFailureWithItsRerunCommand()
	{
		var text = GitHubActionsReport.Summary(
			Spec,
			"http://x/",
			[Passed("a", 0.04), Failed("b", "```\nbad"), new CheckResult("", "c", CheckStatus.Skipped, TimeSpan.Zero) { SkipReason = "off" }]
		);

		text
			.ReplaceLineEndings("\n")
			.Should()
			.Be(
				"""
			### Requests against http://x/

			✅ **1 passed** · ❌ **1 failed** · ⊘ 1 skipped

			⊘ Skipped `c` (off)

			| Request | Result | Time |
			|---|---|---|
			| `a` | passed | 0.0s |
			| `b` | **failed** | 2.0s |

			#### ❌ b

			`b.http:3`: `GET /x`

			```text
			'''
			bad
			```

			Rerun: `snap run b`

			""".ReplaceLineEndings(
					"\n"
				)
			);
	}

	[Test]
	public void ALongRunListsOnlyTheFailuresAndManySkipsAreCountedPerReason()
	{
		var results = Enumerable.Range(1, 12).Select(i => Passed("p" + i)).Append(Failed("bad")).ToList();
		results.AddRange(
			Enumerable.Range(1, 4).Select(i => new CheckResult("", "s" + i, CheckStatus.Skipped, TimeSpan.Zero) { SkipReason = i < 4 ? "a" : "b" })
		);

		var text = GitHubActionsReport.Summary(Spec, null, results);

		text.Should().StartWith($"### Requests{Environment.NewLine}");
		text.Should().Contain("⊘ Skipped 4: a (3), b (1)").And.Contain("| `bad` | **failed** |").And.NotContain("| `p1` |");
	}

	[Test]
	public void AFlakyCheckIsListedAndExplained()
	{
		var flaky = new CheckResult("", "f", CheckStatus.Passed, TimeSpan.FromSeconds(1))
		{
			File = "f.http",
			EarlierAttempts = [new CheckProblem("t", "d", "slow") { Line = 7, Command = "GET /f", Facts = [new CheckFact("Page", "http://x/f")] }],
		};

		var text = GitHubActionsReport.Summary(Spec, null, [flaky]).ReplaceLineEndings("\n");

		text.Should().Contain("(⚠️ 1 flaky)").And.Contain("| `f` | ⚠️ flaky, passed on attempt 2 | 1.0s |");
		text.Should().Contain(
			"#### ⚠️ f (flaky: attempt 1 failed, attempt 2 passed)\n\n`f.http:7`: `GET /f`\n\n```text\nslow\n```\n\nPage: http://x/f · Rerun: `snap run f`\n"
		);
	}

	[Test]
	public void AppendingToAnUnwritableSummaryNeverThrows()
	{
		var fs = new MockFileSystem();

		StepSummaryFile.Append(fs, null, "x");
		StepSummaryFile.Append(fs, "", "x");
		StepSummaryFile.Append(fs, "/s.md", "a");
		StepSummaryFile.Append(fs, "/s.md", "b");

		fs.File.ReadAllText("/s.md").Should().Be("ab");
	}
}
