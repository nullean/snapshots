using AwesomeAssertions;

namespace Nullean.HttpFileParser.Tests;

/// <summary><c># @each</c> data sources and the run-wide oracle.</summary>
public class EachTests
{
	private static HttpFile Write(string text, params (string Name, string Content)[] more)
	{
		var dir = TempDir.Create();
		File.WriteAllText(Path.Combine(dir, "api.http"), text);
		foreach (var (name, content) in more)
			File.WriteAllText(Path.Combine(dir, name), content);
		return HttpFile.Load(Path.Combine(dir, "api.http"));
	}

	private static HttpFileRunOptions Host(TestServer server, Func<HttpFileExchange, string?>? oracle = null, Random? random = null) =>
		new()
		{
			Variables = new Dictionary<string, string> { ["host"] = server.BaseAddress.ToString().TrimEnd('/'), ["q"] = "from-options" },
			Oracle = oracle,
			Random = random,
		};

	private static string Q(HttpFileExchange e) => System.Text.Json.JsonDocument.Parse(e.Response.Body).RootElement.GetProperty("q").GetString()!;

	private const string Usage = "'@each' reads '@each name in \"a\", \"b\"' or '@each name, other in file ./cases.json'";

	[Test]
	public void EachIsParsedWithItsLineNamesAndValues()
	{
		var file = HttpFile.Parse("# @each q in \"a, b\", c , \"\\\"d\\\"\"\n# @each who, n in file ./cases.json\nGET https://example.com/{{q}}/{{who}}");

		var each = file.Requests.Single().Directives.Each;

		each.Select(e => (e.Line, string.Join("+", e.Names))).Should().Equal((1, "q"), (2, "who+n"));
		each[0].Values.Should().Equal("a, b", "c", "\"d\"");
		each[1].FilePath.Should().Be("./cases.json");
		each[1].Values.Should().BeNull();
	}

	[Test]
	[Arguments("# @each\nGET https://example.com", "api.http:1: " + Usage)]
	[Arguments("# @each q in \nGET https://example.com", "api.http:1: " + Usage)]
	[Arguments("# @each q in a,,b\nGET https://example.com", "api.http:1: '@each' has an empty value; write \"\" for an empty string")]
	[Arguments("# @each q in \"open\nGET https://example.com", "api.http:1: '@each' has a quoted value with no closing quote")]
	[Arguments("# @each a, b in 1, 2\nGET https://example.com", "api.http:1: inline '@each' binds one variable; use a data file for several: " + Usage)]
	[Arguments("# @each a, a in file x.json\nGET https://example.com", "api.http:1: '@each' needs distinct variable names (letters, digits, '_', '-', '.'): " +
		Usage)]
	[Arguments("# @each q in 1\n", "api.http:1: per-request directives are not followed by a request")]
	public void ReportsABadEachWithItsLine(string text, string expected) => ParserTests.Errors(text).Should().Equal(expected);

	[Test]
	public async Task InlineValuesRunTheRequestOncePerValueAndNameEachCase()
	{
		await using var server = new TestServer();
		var file = Write("# @each q in a, \"b c\", a\nGET {{host}}/echo?q={{q}}\n\n###\nGET {{host}}/echo?q=after");

		var result = await HttpFileRunner.RunAsync(file, options: Host(server));

		result.Failure.Should().BeNull(result.Failure?.ToString());
		result.Exchanges.Select(Q).Should().Equal("a", "b c", "a", "after");
		result.Exchanges.Select(e => e.Case).Should().Equal("q=a", "q=b c", "q=a #2", null);
	}

	[Test]
	public async Task ACaseVariableBeatsAVariableGivenToTheRun()
	{
		await using var server = new TestServer();
		var file = Write("# @each q in one, two\nGET {{host}}/echo?q={{q}}");

		var result = await HttpFileRunner.RunAsync(file, options: Host(server));

		result.Exchanges.Select(Q).Should().Equal("one", "two");
	}

	[Test]
	public async Task SeveralEachLinesMakeAMatrixWithTheLastVaryingFastest()
	{
		await using var server = new TestServer();
		var file = Write("# @each x in 1, 2\n# @each q in a, b\nGET {{host}}/echo?q={{x}}{{q}}");

		var result = await HttpFileRunner.RunAsync(file, options: Host(server));

		result.Exchanges.Select(Q).Should().Equal("1a", "1b", "2a", "2b");
		result.Exchanges.Select(e => e.Case).Should().Equal("x=1, q=a", "x=1, q=b", "x=2, q=a", "x=2, q=b");
	}

	[Test]
	public async Task ADataFileGivesOneCasePerRowByNameOrPositionWithAnOptionalCaseLabel()
	{
		await using var server = new TestServer();
		var file = Write(
			"# @each q, n in file ./cases.json\nGET {{host}}/echo?q={{q}}-{{n}}",
			("cases.json", """[{"q":"x","n":1,"$case":"first"},{"q":"y","n":true},["z",3]]""")
		);

		var result = await HttpFileRunner.RunAsync(file, options: Host(server));

		result.Failure.Should().BeNull(result.Failure?.ToString());
		result.Exchanges.Select(Q).Should().Equal("x-1", "y-true", "z-3");
		result.Exchanges.Select(e => e.Case).Should().Equal("first", "q=y, n=true", "q=z, n=3");
	}

	[Test]
	public async Task TheSameDataAndSeedGiveTheSameCasesInTheSameOrder()
	{
		await using var server = new TestServer();
		var file = Write("# @each q in c, a, b\nGET {{host}}/echo?q={{q}}-{{$randomInt 0 1000000}}");

		var first = await HttpFileRunner.RunAsync(file, options: Host(server, random: new Random(7)));
		var second = await HttpFileRunner.RunAsync(file, options: Host(server, random: new Random(7)));

		first.Exchanges.Select(Q).Should().Equal(second.Exchanges.Select(Q)).And.HaveCount(3);
		first.Exchanges.Select(e => e.Case).Should().Equal("q=c", "q=a", "q=b");
	}

	[Test]
	public async Task AMissingOrBadDataFileFailsTheRunAtTheDirective()
	{
		await using var server = new TestServer();
		var missing = Write("# @each q in file ./nope.json\nGET {{host}}/echo?q={{q}}");
		var notArray = Write("# @each q in file ./c.json\nGET {{host}}/echo?q={{q}}", ("c.json", "{}"));
		var noKey = Write("# @each q, n in file ./c.json\nGET {{host}}/echo?q={{q}}", ("c.json", """[{"q":"a"}]"""));

		var one = await HttpFileRunner.RunAsync(missing, options: Host(server));
		var two = await HttpFileRunner.RunAsync(notArray, options: Host(server));
		var three = await HttpFileRunner.RunAsync(noKey, options: Host(server));

		one.Failure!.Message.Should().StartWith("@each data file './nope.json' does not exist");
		one.Failure.Line.Should().Be(1);
		two.Failure!.Message.Should().Be("@each data file './c.json' must be a JSON array of cases");
		three.Failure!.Message.Should().Be("@each case 1 of './c.json' has no 'n'");
		one.Exchanges.Should().BeEmpty();
	}

	[Test]
	public async Task AnUnmetExpectationInOneCaseStopsTheRunAndNamesTheCase()
	{
		await using var server = new TestServer();
		var file = Write("# @each path in /secure, /target, /secure\n# @expect status 2xx\nGET {{host}}{{path}}");

		var result = await HttpFileRunner.RunAsync(file, options: Host(server));

		result.Failure!.Case.Should().Be("path=/secure");
		result.Exchanges.Should().ContainSingle();
	}

	[Test]
	public void ValidateKnowsTheNamesAnEachBindsAndChecksTheDataFile()
	{
		var file = Write("# @each q in a\n# @each who in file ./missing.json\nGET https://example.com/{{q}}/{{who}}/{{other}}");

		var errors = file.Validate().Select(e => e.ToString()).ToList();

		errors.Should().HaveCount(2);
		errors[0].Should().Contain("@each data file './missing.json' does not exist");
		errors[1].Should().Contain("unknown variable 'other'");
	}

	[Test]
	public async Task TheOracleRunsOverEveryResponseAndFailsTheRunAtTheCaseThatBreaksIt()
	{
		await using var server = new TestServer();
		var file = Write("# @each q in ok, bad, never\nGET {{host}}/echo?q={{q}}\n\n###\nGET {{host}}/target");
		var seen = new List<string?>();

		var result = await HttpFileRunner.RunAsync(file, options: Host(server, e =>
		{
			seen.Add(e.Case);
			return e.Case == "q=bad" ? "the body echoed bad input" : null;
		}));

		seen.Should().Equal("q=ok", "q=bad");
		result.Failure!.Message.Should().Be("oracle: the body echoed bad input");
		result.Failure.Case.Should().Be("q=bad");
		result.Failure.Request.Line.Should().Be(2);
		result.Exchanges.Should().HaveCount(2, "the response that broke the property stays in the run");
	}

	[Test]
	public async Task TheOracleRunsOverRequestsWithoutEachToo()
	{
		await using var server = new TestServer();
		var file = Write("GET {{host}}/target");

		var result = await HttpFileRunner.RunAsync(file, options: Host(server, _ => "always"));

		result.Failure!.Message.Should().Be("oracle: always");
		result.Failure.Case.Should().BeNull();
	}

	[Test]
	public async Task TheRequestsOwnExpectationsAreCheckedBeforeTheOracle()
	{
		await using var server = new TestServer();
		var file = Write("# @expect status 200\nGET {{host}}/secure");
		var calls = 0;

		var result = await HttpFileRunner.RunAsync(file, options: Host(server, _ =>
		{
			calls++;
			return "always";
		}));

		result.Failure!.Message.Should().StartWith("@expect status 200 failed");
		calls.Should().Be(0);
	}

	[Test]
	public async Task ContinueOnFailureReportsEachFailedCaseOfAnEachRequestAndRunsTheRest()
	{
		await using var server = new TestServer();
		var file = Write("# @continue-on-failure\n# @each q in ok, bad, bad2, fine\nGET {{host}}/echo?q={{q}}\n\n###\nGET {{host}}/target");
		var seen = new List<string?>();

		var result = await HttpFileRunner.RunAsync(file, options: Host(server, e =>
		{
			seen.Add(e.Case);
			return e.Case is "q=bad" or "q=bad2" ? "the body echoed bad input" : null;
		}));

		seen.Should().Equal("q=ok", "q=bad", "q=bad2", "q=fine", null);
		result.Failures.Select(f => f.Case).Should().Equal("q=bad", "q=bad2");
		result.Failures.Should().OnlyContain(f => f.Message == "oracle: the body echoed bad input");
		result.Exchanges.Should().HaveCount(5);
		result.Succeeded.Should().BeFalse();
	}

	[Test]
	public async Task WithoutContinueOnFailureTheFirstFailedCaseStopsTheRunEvenWhenALaterRequestContinues()
	{
		await using var server = new TestServer();
		var file = Write("# @each q in ok, bad, never\nGET {{host}}/echo?q={{q}}\n\n###\n# @continue-on-failure\nGET {{host}}/target");

		var result = await HttpFileRunner.RunAsync(file, options: Host(server, e => e.Case == "q=bad" ? "bad" : null));

		result.Failures.Should().ContainSingle().Which.Case.Should().Be("q=bad");
		result.Exchanges.Should().HaveCount(2);
	}
}
