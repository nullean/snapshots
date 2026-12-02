using AwesomeAssertions;

namespace Nullean.HttpFileParser.Tests;

/// <summary>Negative <c>@expect</c> lines, <c>@known-fault</c> and <c>@expect transport refused</c>.</summary>
public class ExpectNegativeTests
{
	private static HttpFile Write(string text)
	{
		var path = Path.Combine(TempDir.Create(), "api.http");
		File.WriteAllText(path, text);
		return HttpFile.Load(path);
	}

	private static HttpFileRunOptions Host(TestServer server) =>
		new() { Variables = new Dictionary<string, string> { ["host"] = server.BaseAddress.ToString().TrimEnd('/') }, };

	private static async Task<HttpFileRunResult> Run(string expectations, string? request = "GET {{host}}/secure")
	{
		await using var server = new TestServer();
		return await HttpFileRunner.RunAsync(Write(request is null ? expectations : expectations + "\n" + request), options: Host(server));
	}

	[Test]
	public void NegativeFormsAreParsedWithTheirText()
	{
		var file = HttpFile.Parse(
			"""
			# @expect status not 5xx
			# @expect header server not ~ nginx
			# @expect json $.error.stack not contains "at System."
			# @expect json $.items[*].host not matches "internal\\.corp"
			# @expect body not contains Exception
			# @expect body matches "^\\{"
			GET https://example.com
			"""
		);

		file.Requests.Single().Directives.Expectations.Select(e => e.Text).Should().HaveCount(6);
	}

	[Test]
	[Arguments("# @expect body is x\nGET https://example.com", "api.http:1: '@expect body is x' needs 'contains' or 'matches', optionally after 'not', and a value: '@expect body not contains \"at System.\"'")]
	[Arguments("# @expect body matches \"(\"\nGET https://example.com", "api.http:1: '@expect body matches \"(\"': the value after 'matches' is not a regular expression")]
	[Arguments("# @expect json $.a matches [\nGET https://example.com", "api.http:1: '@expect json $.a matches [': the value after 'matches' is not a regular expression")]
	[Arguments("# @expect json $.a not is 1\nGET https://example.com", "api.http:1: '@expect json $.a not is 1' needs a JSONPath, 'equals' or 'contains', and a value: '@expect json $.items[*].name contains \"lamp\"'")]
	[Arguments("# @expect transport open\nGET https://example.com", "api.http:1: '@expect transport open' is '@expect transport refused'")]
	[Arguments("# @expect transport refused\n# @expect status 200\nGET https://example.com", "api.http:1: '@expect transport refused' stands alone: a refused request has no response for the other '@expect' lines to check")]
	[Arguments("# @known-fault\n# @expect status 200\nGET https://example.com", "api.http:1: '@known-fault' needs the issue it documents, e.g. '# @known-fault https://github.com/org/repo/issues/12'")]
	[Arguments("# @known-fault #1\nGET https://example.com", "api.http:1: '@known-fault' needs an '@expect' on the request: it marks an expectation that does not hold yet")]
	[Arguments("# @known-fault #1\n# @known-fault #2\n# @expect status 200\nGET https://example.com", "api.http:2: a request has one '@known-fault'")]
	public void ReportsABadNegativeOrMarkerWithItsLine(string text, string expected) => ParserTests.Errors(text).Should().Equal(expected);

	[Test]
	public async Task NegativeExpectationsThatHoldLetTheRunFinish()
	{
		var result = await Run(
			"""
			# @expect status not 200
			# @expect status not 5xx
			# @expect header content-type not ~ xml
			# @expect header x-leak not ~ internal
			# @expect json $.ok not equals true
			# @expect json $.stack not contains "at System."
			# @expect json $.ok not matches "^t"
			# @expect body not contains "Exception"
			# @expect body not matches "at \\w+\\.\\w+\\("
			# @expect body contains ok
			# @expect body matches "^\\{.*\\}$"
			# @expect json $.ok matches "^fal"
			"""
		);

		result.Failure.Should().BeNull(result.Failure?.ToString());
	}

	[Test]
	[Arguments("# @expect status not 401", "@expect status not 401 failed: the response was 401 Unauthorized")]
	[Arguments("# @expect status not 4xx", "@expect status not 4xx failed: the response was 401 Unauthorized")]
	[Arguments("# @expect header content-type not ~ JSON", "@expect header content-type not ~ JSON failed: content-type was \"application/json; charset=utf-8\"")]
	[Arguments("# @expect json $.ok not equals false", "@expect json $.ok not equals false failed: $.ok selected \"false\"")]
	[Arguments("# @expect json $.ok not contains als", "@expect json $.ok not contains als failed: $.ok selected \"false\"")]
	[Arguments("# @expect json $.ok not matches \"^f.l\"", "@expect json $.ok not matches \"^f.l\" failed: $.ok selected \"false\"")]
	[Arguments("# @expect body not contains false", "@expect body not contains false failed: the body has it, at offset 6: \"{\\\"ok\\\":false}\"")]
	[Arguments("# @expect body not matches \"f\\\\w+e\"", "@expect body not matches \"f\\\\w+e\" failed: the body has it, at offset 6: \"{\\\"ok\\\":false}\"")]
	[Arguments("# @expect body contains leak", "@expect body contains leak failed: the body does not have it")]
	[Arguments("# @expect body matches \"^x\"", "@expect body matches \"^x\" failed: the body does not have it")]
	[Arguments("# @expect json $.ok matches \"^t\"", "@expect json $.ok matches \"^t\" failed: $.ok selected \"false\"")]
	public async Task ANegativeThatDoesNotHoldNamesWhatTheResponseHad(string expectation, string message)
	{
		var result = await Run(expectation);

		result.Failure.Should().NotBeNull();
		result.Failure.Message.Should().Be(message);
		result.Failure.Line.Should().Be(1);
	}

	[Test]
	public async Task ANegativeOnAPathThatSelectsNothingHolds()
	{
		var result = await Run("# @expect json $.nothing.here not contains x\n# @expect json $.nothing equals x");

		result.Failure.Should().NotBeNull("the positive one still needs a value");
		result.Failure.Message.Should().Be("@expect json $.nothing equals x failed: $.nothing selects nothing");
		result.Failure.Line.Should().Be(2, "the negative one before it held");
	}

	[Test]
	public async Task AKnownFaultKeepsTheRunGoingAndIsReported()
	{
		var result = await Run(
			"""
			# @known-fault https://github.com/org/repo/issues/12
			# @expect status 200
			# @expect body contains ok
			GET {{host}}/secure

			###
			GET {{host}}/target
			""",
			request: null
		);

		result.Failure.Should().BeNull(result.Failure?.ToString());
		result.Exchanges.Should().HaveCount(2, "the faulty request is sent, kept, and the next one still runs");
		var fault = result.KnownFaults.Should().ContainSingle().Which;
		fault.Reference.Should().Be("https://github.com/org/repo/issues/12");
		fault.Line.Should().Be(1);
		fault.Problems.Should().Equal("@expect status 200 failed: the response was 401 Unauthorized");
		fault.ToString().Should().Be("@known-fault https://github.com/org/repo/issues/12: @expect status 200 failed: the response was 401 Unauthorized");
	}

	[Test]
	public async Task AKnownFaultThatNowHoldsFailsTheRunAndAsksForTheMarkerToGo()
	{
		var result = await Run(
			"""
			# @known-fault #12
			# @expect status 401
			# @expect body contains ok
			GET {{host}}/secure

			###
			GET {{host}}/target
			""",
			request: null
		);

		result.Failure.Should().NotBeNull();
		result.Failure.Line.Should().Be(1);
		result.Failure.Message.Should().Be("@known-fault #12 is now wrong: every @expect of this request holds. Remove the marker");
		result.Exchanges.Should().ContainSingle("the run stops there");
		result.KnownFaults.Should().BeEmpty();
	}

	[Test]
	public async Task AKnownFaultOnAnEachRequestIsJudgedPerCase()
	{
		var result = await Run(
			"""
			# @known-fault #12
			# @expect json $.q equals ok
			# @each q in bad, worse, ok, never
			GET {{host}}/echo?q={{q}}
			""",
			request: null
		);

		result.KnownFaults.Select(f => f.Case).Should().Equal("q=bad", "q=worse");
		result.KnownFaults[0].ToString().Should().StartWith("@known-fault #12: @expect json $.q equals ok failed");
		result.Failure!.Case.Should().Be("q=ok", "the case that meets its @expect makes the marker wrong for that case");
		result.Failure.Message.Should().Be("@known-fault #12 is now wrong: every @expect of this request holds. Remove the marker");
		result.Exchanges.Should().HaveCount(3, "the run stops at the wrong marker");
	}

	[Test]
	public async Task ContinueOnFailureAlsoContinuesPastAWrongKnownFaultMarkerPerCase()
	{
		var result = await Run(
			"""
			# @continue-on-failure
			# @known-fault #12
			# @expect json $.q equals ok
			# @each q in bad, ok, ok2, worse
			GET {{host}}/echo?q={{q}}
			""",
			request: null
		);

		result.KnownFaults.Select(f => f.Case).Should().Equal("q=bad", "q=ok2", "q=worse");
		result.Failures.Select(f => f.Case).Should().Equal("q=ok");
		result.Exchanges.Should().HaveCount(4);
	}

	[Test]
	public async Task WithoutAMarkerAnUnmetExpectationStillStopsTheRun()
	{
		var result = await Run("# @expect status 200");

		result.Failure.Should().NotBeNull();
		result.KnownFaults.Should().BeEmpty();
	}

	[Test]
	public async Task ARefusedConnectionSatisfiesTransportRefused()
	{
		var withNext = Write("# @expect transport refused\nGET http://localhost:" + TestServer.RefusedPort + "/nothing\n\n###\nGET {{host}}/target");
		await using var server = new TestServer();

		var result = await HttpFileRunner.RunAsync(withNext, options: Host(server));

		result.Failure.Should().BeNull(result.Failure?.ToString());
		result.Exchanges.Should().ContainSingle("the refused request has no response, and the next one ran");
	}

	[Test]
	public async Task AFailedTlsHandshakeSatisfiesTransportRefused()
	{
		await using var server = new TestServer();
		// The listener speaks plain HTTP, so a TLS handshake against it cannot complete.
		var file = Write($"# @expect transport refused\nGET https://localhost:{server.Port}/target");

		var result = await HttpFileRunner.RunAsync(file);

		result.Failure.Should().BeNull(result.Failure?.ToString());
		result.Exchanges.Should().BeEmpty();
	}

	[Test]
	public async Task AnAnswerFailsTransportRefusedWhateverItsStatus()
	{
		var result = await Run("# @expect transport refused", "GET {{host}}/secure");

		result.Failure.Should().NotBeNull();
		result.Failure.Message.Should().Be("@expect transport refused failed: the server answered 401 Unauthorized");
		result.Exchanges.Should().ContainSingle();
	}

	[Test]
	public async Task AnUnresolvableNameIsNotARefusal()
	{
		var file = Write("# @expect transport refused\nGET http://no-such-host.invalid/");

		var result = await HttpFileRunner.RunAsync(file);

		result.Failure.Should().NotBeNull("a typo in the host must not pass as a refusal");
	}

	[Test]
	public async Task ARefusedRequestWithoutTheExpectationStillFailsTheRun()
	{
		var file = Write($"GET http://localhost:{TestServer.RefusedPort}/nothing");

		var result = await HttpFileRunner.RunAsync(file);

		result.Failure.Should().NotBeNull();
	}

	[Test]
	public async Task AKnownFaultOnARefusalThatNowHoldsIsWrong()
	{
		var file = Write($"# @known-fault #7\n# @expect transport refused\nGET http://localhost:{TestServer.RefusedPort}/nothing");

		var result = await HttpFileRunner.RunAsync(file);

		result.Failure.Should().NotBeNull();
		result.Failure.Message.Should().Be("@known-fault #7 is now wrong: every @expect of this request holds. Remove the marker");
	}
}
