using AwesomeAssertions;

namespace Nullean.HttpFileParser.Tests;

/// <summary><c># @expect-if &lt;condition&gt; then &lt;expectation&gt;</c>: an expectation that depends on what the response was.</summary>
public class ExpectIfTests
{
	private static HttpFile Write(string text)
	{
		var path = Path.Combine(TempDir.Create(), "api.http");
		File.WriteAllText(path, text);
		return HttpFile.Load(path);
	}

	/// <summary><c>/secure</c> answers 401 with <c>{"ok":false}</c> and no <c>WWW-Authenticate</c> header.</summary>
	private static async Task<HttpFileRunResult> Run(string directives, string request = "GET {{host}}/secure")
	{
		await using var server = new TestServer();
		var options = new HttpFileRunOptions { Variables = new Dictionary<string, string> { ["host"] = server.BaseAddress.ToString().TrimEnd('/') }, };
		return await HttpFileRunner.RunAsync(Write(directives + "\n" + request), options: options);
	}

	[Test]
	public void IsParsedWithItsText()
	{
		var file = HttpFile.Parse("# @expect-if status 401 then header www-authenticate ~ bearer\nGET https://example.com");

		file
			.Requests
			.Single()
			.Directives
			.Expectations
			.Should()
			.ContainSingle()
			.Which
			.Text
			.Should()
			.Be("@expect-if status 401 then header www-authenticate ~ bearer");
	}

	[Test]
	public void AThenInsideAQuotedValueDoesNotSplitTheDirective()
	{
		var file = HttpFile.Parse("# @expect-if body contains \"first then second\" then status 200\nGET https://example.com");

		file.Requests.Single().Directives.Expectations.Should().ContainSingle();
	}

	[Test]
	[Arguments("# @expect-if status 401\nGET https://example.com", "api.http:1: '@expect-if status 401' needs a condition, 'then' and an expectation: '@expect-if status 401 then header www-authenticate ~ bearer'")]
	[Arguments("# @expect-if then status 200\nGET https://example.com", "api.http:1: '@expect-if then status 200' needs a condition, 'then' and an expectation: '@expect-if status 401 then header www-authenticate ~ bearer'")]
	[Arguments("# @expect-if status 401 then\nGET https://example.com", "api.http:1: '@expect-if status 401 then' needs a condition, 'then' and an expectation: '@expect-if status 401 then header www-authenticate ~ bearer'")]
	[Arguments("# @expect-if status 401 then header www-authenticate\nGET https://example.com", "api.http:1: '@expect-if status 401 then header www-authenticate': '@expect header www-authenticate' needs a header name, '~' and the text it contains: '@expect header content-type ~ json'")]
	[Arguments("# @expect-if transport refused then status 200\nGET https://example.com", "api.http:1: '@expect-if transport refused then status 200': '@expect transport refused' stands alone, since a refused request has no response to test a condition on")]
	[Arguments("# @expect-if status 200 then transport refused\nGET https://example.com", "api.http:1: '@expect-if status 200 then transport refused': '@expect transport refused' stands alone, since a refused request has no response to test a condition on")]
	public void ReportsABadConditionalWithItsLine(string text, string expected) => ParserTests.Errors(text).Should().Equal(expected);

	[Test]
	public async Task HoldsWhenTheConditionHoldsAndSoDoesTheExpectation()
	{
		var result = await Run("# @expect-if status 401 then json $.ok equals false");

		result.Failure.Should().BeNull(result.Failure?.ToString());
	}

	[Test]
	public async Task PassesWithoutLookingAtTheExpectationWhenTheConditionDoesNot()
	{
		// The response is a 401, so the 200 branch is not the one that applies, though its expectation would fail.
		var result = await Run("# @expect-if status 200 then header www-authenticate ~ bearer");

		result.Failure.Should().BeNull(result.Failure?.ToString());
	}

	[Test]
	public async Task FailsNamingTheConditionAndWhatTheExpectationFoundWhenTheConditionHolds()
	{
		var result = await Run("# @expect-if status 401 then header www-authenticate ~ bearer");

		result.Failure.Should().NotBeNull();
		result.Failure!.Line.Should().Be(1);
		result.Failure.Message.Should().StartWith("@expect-if status 401 then header www-authenticate ~ bearer failed: the condition 'status 401' holds, but ");
	}

	[Test]
	public async Task AnUnmetConditionalIsAKnownFaultUnderTheMarker()
	{
		var result = await Run("# @known-fault https://github.com/org/repo/issues/12\n# @expect-if status 401 then header www-authenticate ~ bearer");

		result.Failure.Should().BeNull(result.Failure?.ToString());
		result
			.KnownFaults
			.Should()
			.ContainSingle()
			.Which
			.Problems
			.Should()
			.ContainSingle()
			.Which
			.Should()
			.StartWith("@expect-if status 401 then header www-authenticate ~ bearer failed:");
	}

	[Test]
	public async Task ChecksEveryOtherExpectationToo()
	{
		var result = await Run("# @expect-if status 401 then json $.ok equals false\n# @expect status 200");

		result.Failure!.Message.Should().StartWith("@expect status 200 failed:");
	}
}
