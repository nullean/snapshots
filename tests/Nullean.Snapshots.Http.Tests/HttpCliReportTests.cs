using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Xml.Linq;
using AwesomeAssertions;
using Nullean.HttpFileParser;
using Nullean.Snapshots.Cli;
using Nullean.Snapshots.Tests;

namespace Nullean.Snapshots.Http.Tests;

/// <summary>What 'snap http run' reports to CI: the JUnit file, annotations and the step summary.</summary>
public class HttpCliReportTests
{
	private const string Text = "## GET {{host}}/a\nstatus: 200 OK\n";
	private const string Failing = "@expect status 200 failed: the response was 500 Internal Server Error";

	private sealed class Run
	{
		public TestProject P { get; } = new();
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();
		public Dictionary<string, string?> Env { get; } = [];
		public Func<string, HttpTranscript> Transcript { get; set; }

		public Run(string content = "GET {{host}}/a\n")
		{
			P.Fs.AddFile(File("shop.http"), new MockFileData(content));
			P.Fs.AddDirectory(P.Project.ReceivedDirectory);
			Transcript =
				file => new HttpTranscript(file, Text, null)
				{
					Detail = new HttpRunDetail([new HttpCaseRun("GET {{host}}/a", 1) { Elapsed = TimeSpan.FromMilliseconds(120) }])
				};
		}

		public string Workspace => TestProject.Root;

		public string File(string name) => P.Fs.Path.Combine(P.Project.Directory, "http", name);

		public string Junit => P.Fs.Path.Combine(P.Project.Directory, "out", "junit.xml");

		public Task<int> Invoke(string[] patterns, string? junit = null, bool? githubActions = null, string? transcript = "off") =>
			new HttpCli(P.Fs, P.Project.Directory, Out, Err, (file, _, _) => Task.FromResult(Transcript(file)), k => Env.GetValueOrDefault(k)).RunAsync(
				patterns,
				null,
				null,
				CancellationToken.None,
				transcript: transcript,
				junit: junit,
				githubActions: githubActions
			);

		public string Output => Out.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);

		public string Error => Err.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);

		public XElement Report() => XDocument.Parse(P.Fs.File.ReadAllText(Junit)).Root!;

		public IEnumerable<string> Annotations => Output.Split('\n').Where(l => l.StartsWith("::", StringComparison.Ordinal));

		public void InActions() => (Env["GITHUB_ACTIONS"], Env["GITHUB_WORKSPACE"]) = ("true", Workspace);
	}

	private static string Case(XElement testcase) => $"{testcase.Attribute("classname")!.Value}|{testcase.Attribute("name")!.Value}";

	[Test]
	public async Task ARunWritesOneCasePerRequestWithItsTime()
	{
		var run = new Run("GET {{host}}/a\n\n###\nGET {{host}}/b\n")
		{
			Transcript =
				file => new HttpTranscript(file, Text, null)
				{
					Detail = new HttpRunDetail([
						new HttpCaseRun("GET {{host}}/a", 1) { Elapsed = TimeSpan.FromMilliseconds(120) },
						new HttpCaseRun("login: GET {{host}}/b", 4) { Elapsed = TimeSpan.FromMilliseconds(1500) },
					]),
				},
		};

		(await run.Invoke(["http/shop.http"], junit: "out/junit.xml")).Should().Be(0);

		var report = run.Report();
		report.Attribute("name")!.Value.Should().Be("snap http run");
		report.Attribute("tests")!.Value.Should().Be("2");
		report.Attribute("failures")!.Value.Should().Be("0");
		report
			.Elements("testcase")
			.Select(c => (Case(c), c.Attribute("time")!.Value))
			.Should()
			.Equal(("http/shop|GET {{host}}/a", "0.12"), ("http/shop|login: GET {{host}}/b", "1.5"));
		run.Output.Should().NotContain("::");
	}

	[Test]
	public async Task AFailedRequestIsAFailedCaseAtItsLineAndTheRequestsAfterItWereNotRun()
	{
		var run = new Run
		{
			Transcript =
				file => new HttpTranscript(file, Text, new HttpFileFailure(5, "GET {{host}}/b", Failing))
				{
					Detail = new HttpRunDetail([
						new HttpCaseRun("GET {{host}}/a", 1) { Elapsed = TimeSpan.FromMilliseconds(100) },
						new HttpCaseRun("GET {{host}}/b", 4) { Elapsed = TimeSpan.FromMilliseconds(250), Failure = new HttpCaseFailure(5, Failing) },
						new HttpCaseRun("GET {{host}}/c", 8),
					]),
				},
		};

		(await run.Invoke(["http/shop.http"], junit: "out/junit.xml")).Should().Be(1);

		var cases = run.Report().Elements("testcase").ToList();
		cases.Select(Case).Should().Equal("http/shop|GET {{host}}/a", "http/shop|GET {{host}}/b", "http/shop|GET {{host}}/c");
		var failed = cases[1].Element("failure")!;
		failed.Attribute("message")!.Value.Should().Be("GET {{host}}/b");
		failed.Value.Should().Be($"http/shop.http:5: GET {{{{host}}}}/b\n{Failing}".ReplaceLineEndings("\n"));
		cases[2].Element("skipped")!.Attribute("message")!.Value.Should().Be("not run: stopped at line 5");
		run.Report().Attribute("failures")!.Value.Should().Be("1");
		run.Report().Attribute("skipped")!.Value.Should().Be("1");
	}

	[Test]
	public async Task AKnownFaultIsSkippedWithAReasonAndAWarningAtItsDirective()
	{
		var run = new Run
		{
			Transcript =
				file => new HttpTranscript(file, Text, null)
				{
					Detail = new HttpRunDetail([
						new HttpCaseRun("GET {{host}}/a", 3)
						{
							Elapsed = TimeSpan.FromMilliseconds(30),
							KnownFault = new HttpCaseKnownFault(2, "#12", [Failing]),
						},
					]),
				},
		};
		run.InActions();

		(await run.Invoke(["http/shop.http"], junit: "out/junit.xml")).Should().Be(0);

		run.Report().Element("testcase")!.Element("skipped")!.Attribute("message")!.Value.Should().Be("known fault: #12");
		run
			.Annotations
			.Should()
			.Equal($"::warning file=tests/Acme.Tests/http/shop.http,line=2,title=Known fault::GET {{{{host}}}}/a @known-fault #12: {Failing}");
	}

	[Test]
	public async Task AnErrorAnnotationNamesTheHttpFileAndTheLineOfTheFailure()
	{
		var run = new Run
		{
			Transcript =
				file => new HttpTranscript(file, Text, new HttpFileFailure(5, "GET {{host}}/b", Failing))
				{
					Detail = new HttpRunDetail([
						new HttpCaseRun("GET {{host}}/b", 4) { Elapsed = TimeSpan.FromMilliseconds(250), Failure = new HttpCaseFailure(5, Failing) }
					]),
				},
		};
		run.InActions();

		await run.Invoke(["http/shop.http"]);

		run
			.Annotations
			.Should()
			.Equal($"::error file=tests/Acme.Tests/http/shop.http,line=5,title=Request failed%3A http/shop/GET {{{{host}}}}/b::GET {{{{host}}}}/b%0A{Failing}");
	}

	[Test]
	public async Task OnlyTenFailuresAreAnnotatedAndTheRestAreCounted()
	{
		var run = new Run
		{
			Transcript =
				file => new HttpTranscript(file, Text, new HttpFileFailure(1, "GET /0", Failing))
				{
					Detail = new HttpRunDetail([
						.. Enumerable.Range(0, 12).Select(
							i => new HttpCaseRun($"GET /{i}", i + 1) { Elapsed = TimeSpan.FromMilliseconds(1), Failure = new HttpCaseFailure(i + 1, Failing) }
						)
					]),
				},
		};
		run.InActions();

		await run.Invoke(["http/shop.http"]);

		run.Annotations.Count(a => a.StartsWith("::error ", StringComparison.Ordinal)).Should().Be(10);
		run.Annotations.Last().Should().Be("::warning title=Requests::2 more failed requests have no annotation: see the step summary.");
	}

	[Test]
	public async Task ASwitchOffPrintsNoAnnotationsAndWritesNoSummaryEvenInsideAnActionsJob()
	{
		var run = new Run
		{
			Transcript =
				file => new HttpTranscript(file, Text, new HttpFileFailure(5, "GET /b", Failing))
				{
					Detail = new HttpRunDetail([new HttpCaseRun("GET /b", 4) { Elapsed = TimeSpan.Zero, Failure = new HttpCaseFailure(5, Failing) }]),
				},
		};
		run.InActions();
		run.Env["GITHUB_STEP_SUMMARY"] = "/summary.md";

		await run.Invoke(["http/shop.http"], githubActions: false);

		run.Annotations.Should().BeEmpty();
		run.P.Fs.File.Exists("/summary.md").Should().BeFalse();
	}

	[Test]
	public async Task WithoutActionsAndWithoutTheSwitchNothingIsPrintedAndTheRealEnvironmentIsNotRead()
	{
		var run = new Run
		{
			Transcript =
				file => new HttpTranscript(file, Text, new HttpFileFailure(5, "GET /b", Failing))
				{
					Detail = new HttpRunDetail([new HttpCaseRun("GET /b", 4) { Elapsed = TimeSpan.Zero, Failure = new HttpCaseFailure(5, Failing) }]),
				},
		};
		Environment.SetEnvironmentVariable("GITHUB_ACTIONS", "true");
		try
		{
			await run.Invoke(["http/shop.http"]);
		}
		finally
		{
			Environment.SetEnvironmentVariable("GITHUB_ACTIONS", null);
		}

		run.Annotations.Should().BeEmpty();
	}

	[Test]
	public async Task TheSwitchTurnsAnnotationsOnOutsideAnActionsJobAndAFileOutsideTheWorkspaceGetsNoFile()
	{
		var run = new Run
		{
			Transcript =
				file => new HttpTranscript(file, Text, new HttpFileFailure(5, "GET /b", Failing))
				{
					Detail = new HttpRunDetail([new HttpCaseRun("GET /b", 4) { Elapsed = TimeSpan.Zero, Failure = new HttpCaseFailure(5, Failing) }]),
				},
		};
		run.Env["GITHUB_WORKSPACE"] = "/elsewhere";

		await run.Invoke(["http/shop.http"], githubActions: true);

		run.Annotations.Should().Equal($"::error title=Request failed%3A http/shop/GET /b::GET /b%0A{Failing}");
	}

	[Test]
	public async Task TheStepSummaryIsAppendedWhenTheVariableNamesAFile()
	{
		var run = new Run();
		run.InActions();
		run.Env["GITHUB_STEP_SUMMARY"] = "/summary.md";

		await run.Invoke(["http/shop.http"]);

		run
			.P
			.Fs
			.File
			.ReadAllText("/summary.md")
			.Should()
			.StartWith("### Requests")
			.And
			.Contain("✅ **1 passed**")
			.And
			.Contain("| `http/shop/GET {{host}}/a` | passed | 0.1s |");
	}

	[Test]
	public async Task ADifferingTranscriptIsAFailedTranscriptCaseUnlessARequestFailed()
	{
		var run = new Run();

		(await run.Invoke(["http/shop.http"], junit: "out/junit.xml", transcript: "compare")).Should().Be(1);

		var cases = run.Report().Elements("testcase").ToList();
		cases.Select(Case).Should().Equal("http/shop|GET {{host}}/a", "http/shop|transcript");
		cases[1].Element("failure")!.Attribute("message")!.Value.Should().Be("transcript differs");
		cases[1].Element("failure")!.Value.Should().Contain("Snapshot");
	}

	[Test]
	public async Task EveryParseErrorIsAFailedCaseAtItsOwnLine()
	{
		var run = new Run();
		var thrown = Assert.Throws<HttpFileParseException>(() => HttpFile.Parse("GET https://example.com\nA: {{$nope}}\nB: {{}}", run.File("shop.http")));
		run.Transcript = _ => throw thrown;
		run.InActions();

		(await run.Invoke(["http/shop.http"], junit: "out/junit.xml")).Should().Be(2);

		var cases = run.Report().Elements("testcase").ToList();
		cases.Select(Case).Should().Equal(thrown.Errors.Select(e => $"http/shop|parse error at line {e.Line}"));
		thrown.Errors.Should().HaveCountGreaterThan(1);
		cases.Should().OnlyContain(c => c.Element("failure")!.Attribute("message")!.Value == "parse error");
		run
			.Annotations
			.Should()
			.Equal(
				thrown.Errors.Select(
					e =>
						$"::error file=tests/Acme.Tests/http/shop.http,line={e.Line},title=Request failed%3A http/shop/parse error at line {e.Line}::{e.Message.Replace("%", "%25", StringComparison.Ordinal)}"
				)
			);
	}

	[Test]
	public async Task AFileThatCannotBeReadIsAFailedRunCaseAndExitsWith3()
	{
		var run = new Run { Transcript = _ => throw new IOException("denied") };

		(await run.Invoke(["http/shop.http"], junit: "out/junit.xml")).Should().Be(3);

		var failure = run.Report().Element("testcase")!;
		failure.Attribute("name")!.Value.Should().Be("run");
		failure.Element("failure")!.Attribute("message")!.Value.Should().Be("did not run");
		failure.Element("failure")!.Value.Should().Be("denied");
	}

	[Test]
	public async Task AJUnitFileThatCannotBeWrittenEndsTheRunWith3AndSaysSo()
	{
		var run = new Run();
		// A file where the report's folder should be.
		run.P.Fs.AddFile(run.P.Fs.Path.GetDirectoryName(run.Junit)!, new MockFileData("not a folder"));

		(await run.Invoke(["http/shop.http"], junit: "out/junit.xml")).Should().Be(3);

		run.Error.Should().StartWith("Error: out/junit.xml: ");
	}

	[Test]
	public async Task NoReportIsWrittenWithoutTheOption()
	{
		var run = new Run();

		(await run.Invoke(["http/shop.http"])).Should().Be(0);

		run.P.Fs.AllFiles.Should().NotContain(f => f.EndsWith("junit.xml", StringComparison.Ordinal));
	}

	[Test]
	public async Task ARealRunTimesEveryRequestAndCaseAndOnlyTheFailingCaseFails()
	{
		var dir = Path.Combine(Path.GetTempPath(), "snapshots-http-report-tests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		var file = Path.Combine(dir, "cases.http");
		await File.WriteAllTextAsync(
			file,
			"# @each path in text, missing, whoami\n# @continue-on-failure\n# @expect status 200\nGET {{host}}/api/{{path}}\n\n###\n# @known-fault #7\n# @expect status 201\nGET {{host}}/api/text\n"
		);
		var junit = Path.Combine(dir, "out", "junit.xml");
		var output = new StringWriter();

		var exit = await new HttpCli(
			new FileSystem(),
			dir,
			output,
			new StringWriter(),
			(f, o, ct) => HttpFileSnapshot.RunFileAsync(f, o, ct),
			_ => null
		).RunAsync(["cases.http"], null, ["host=" + TestServer.Shared.Host], CancellationToken.None, transcript: "off", junit: junit);

		exit.Should().Be(1);
		var cases = XDocument.Parse(await File.ReadAllTextAsync(junit)).Root!.Elements("testcase").ToList();
		cases
			.Select(c => c.Attribute("name")!.Value)
			.Should()
			.Equal(
				"GET {{host}}/api/{{path}} [path=text]",
				"GET {{host}}/api/{{path}} [path=missing]",
				"GET {{host}}/api/{{path}} [path=whoami]",
				"GET {{host}}/api/text"
			);
		cases.Where(c => c.Element("failure") is not null).Select(c => c.Attribute("name")!.Value).Should().Equal("GET {{host}}/api/{{path}} [path=missing]");
		cases[3].Element("skipped")!.Attribute("message")!.Value.Should().Be("known fault: #7");
		cases.Select(c => double.Parse(c.Attribute("time")!.Value, System.Globalization.CultureInfo.InvariantCulture)).Take(3).Sum().Should().BeGreaterThan(0);
		var transcript = await HttpFileSnapshot.RunFileAsync(
			file,
			new HttpFileSnapshotOptions { Variables = new Dictionary<string, string> { ["host"] = TestServer.Shared.Host } },
			CancellationToken.None
		);
		transcript.Detail!.Cases.Take(3).Should().OnlyContain(c => c.Elapsed != null, "a case that got a response has a time, a failing one included");
	}

	[Test]
	public async Task AKnownFaultOnAnEachRequestIsJudgedPerCaseAndEveryCaseIsSkippedWithItsOwnWarning()
	{
		var dir = Path.Combine(Path.GetTempPath(), "snapshots-http-report-tests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		await File.WriteAllTextAsync(
			Path.Combine(dir, "faults.http"),
			"# @each path in text, whoami\n# @known-fault #7\n# @expect status 201\nGET {{host}}/api/{{path}}\n"
		);
		var output = new StringWriter();

		var exit = await new HttpCli(
			new FileSystem(),
			dir,
			output,
			new StringWriter(),
			(f, o, ct) => HttpFileSnapshot.RunFileAsync(f, o, ct),
			k =>
				k switch
				{
					"GITHUB_ACTIONS" => "true",
					"GITHUB_WORKSPACE" => dir,
					_ => null
				}
		).RunAsync(["faults.http"], null, ["host=" + TestServer.Shared.Host], CancellationToken.None, transcript: "off", junit: Path.Combine(dir, "junit.xml"));

		exit.Should().Be(0, "a known fault does not fail the run");
		var cases = XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "junit.xml"))).Root!.Elements("testcase").ToList();
		cases.Select(c => c.Attribute("name")!.Value).Should().Equal("GET {{host}}/api/{{path}} [path=text]", "GET {{host}}/api/{{path}} [path=whoami]");
		cases.Should().OnlyContain(c => c.Element("skipped")!.Attribute("message")!.Value == "known fault: #7");
		var warnings = output.ToString().Split('\n').Where(l => l.StartsWith("::warning", StringComparison.Ordinal)).ToList();
		warnings.Should().HaveCount(2);
		warnings
			.Should()
			.Contain(w => w.Contains("[path=text]", StringComparison.Ordinal))
			.And
			.Contain(w => w.Contains("[path=whoami]", StringComparison.Ordinal));
		warnings.Should().OnlyContain(w => w.Contains("file=faults.http,line=2", StringComparison.Ordinal));
	}
}
