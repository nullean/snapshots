using System.Text;
using AwesomeAssertions;

namespace Nullean.HttpFileParser.Tests;

/// <summary><see cref="HttpRunScope"/> on its own, and as the runner enforces it before anything is sent.</summary>
public class ScopeTests
{
	private static string? Check(HttpRunScope scope, string method, string url, string body = "", bool declaredRead = false) =>
		scope.Check(method, new Uri(url), Encoding.UTF8.GetBytes(body), declaredRead);

	private static HttpFile Write(string text)
	{
		var path = Path.Combine(TempDir.Create(), "api.http");
		File.WriteAllText(path, text);
		return HttpFile.Load(path);
	}

	private static HttpFileRunOptions Options(TestServer server, HttpRunScope scope) =>
		new() { Variables = new Dictionary<string, string> { ["host"] = server.BaseAddress.ToString().TrimEnd('/') }, Scope = scope };

	[Test]
	public void AnEmptyScopeAllowsEverything()
	{
		var scope = new HttpRunScope();

		scope.IsEmpty.Should().BeTrue();
		Check(scope, "DELETE", "https://anywhere.test/x").Should().BeNull();
	}

	[Test]
	[Arguments("shop.test", "https://shop.test/a", true)]
	[Arguments("shop.test", "https://SHOP.test:8443/a", true)]
	[Arguments("shop.test", "https://evil.test/a", false)]
	[Arguments("shop.test", "https://sub.shop.test/a", false)]
	[Arguments("shop.test", "https://shop.test.evil.test/a", false)]
	[Arguments("*.shop.test", "https://sub.shop.test/a", true)]
	[Arguments("*.shop.test", "https://shop.test/a", false)]
	[Arguments("*.shop.test", "https://evilshop.test/a", false)]
	[Arguments("*", "https://evil.test/a", true)]
	public void HostPatterns(string pattern, string url, bool allowed) =>
		Check(new HttpRunScope { Hosts = [pattern] }, "GET", url)
			.Should()
			.Be(allowed ? null : $"not sent: host '{new Uri(url).Host}' is not allowed (allowed: {pattern})");

	[Test]
	[Arguments("/prefix-run1-*/**", "/prefix-run1-a/_doc/1", true)]
	[Arguments("/prefix-run1-*/**", "/prefix-run1-/x", true)]
	[Arguments("/prefix-run1-*/**", "/prefix-run2-a/_doc/1", false)]
	[Arguments("/prefix-run1-*/**", "/other/prefix-run1-a/x", false)]
	[Arguments("/prefix-run1-*", "/prefix-run1-a/b", false)]
	[Arguments("/prefix-run1-*", "/prefix-run1-a", true)]
	[Arguments("/a.b", "/axb", false)]
	[Arguments("/a/**", "/a/b/c", true)]
	[Arguments("/prefix-run1-*/**", "/prefix-run1-a/../../other/x", false)]
	public void WritePathPatterns(string pattern, string path, bool allowed)
	{
		// Uri collapses dot segments, so a traversal cannot step out of the pattern.
		var result = Check(new HttpRunScope { WritePaths = [pattern] }, "PUT", "https://shop.test" + path);

		(result is null).Should().Be(allowed, result);
	}

	[Test]
	public void TheResourceScopeAppliesToWritesOnly()
	{
		var scope = new HttpRunScope { WritePaths = ["/prefix-run1-*/**"] };

		Check(scope, "GET", "https://shop.test/other/x").Should().BeNull();
		Check(scope, "HEAD", "https://shop.test/other/x").Should().BeNull();
		Check(scope, "OPTIONS", "https://shop.test/other/x").Should().BeNull();
		Check(scope, "POST", "https://shop.test/other/x")
			.Should()
			.Be("not sent: POST path '/other/x' matches none of the allowed write paths (/prefix-run1-*/**)");
		Check(scope, "POST", "https://shop.test/other/x", declaredRead: true)
			.Should()
			.BeNull("a request that says it only reads is outside the resource scope");
	}

	[Test]
	public void TheHostListStillAppliesToADeclaredRead() =>
		Check(new HttpRunScope { Hosts = ["shop.test"], WritePaths = ["/a"] }, "POST", "https://evil.test/a", declaredRead: true)
			.Should()
			.Be("not sent: host 'evil.test' is not allowed (allowed: shop.test)");

	/// <summary>The table: every required field is checked, and an absent or mistyped one is a refusal, not a pass.</summary>
	[Test]
	[Arguments("""{"index":"prefix-run1-a"}""", null)]
	[Arguments("""{"index":"prefix-run1-a","extra":1}""", null)]
	[Arguments("""{"index":"prefix-run2-a"}""", "not sent: POST /docs: $.index is 'prefix-run2-a', which does not match 'prefix-run1-*'")]
	[Arguments("""{"other":"prefix-run1-a"}""", "not sent: POST /docs: the body has no $.index")]
	[Arguments("""{"index":null}""", "not sent: POST /docs: $.index is 'null', which does not match 'prefix-run1-*'")]
	[Arguments("""["prefix-run1-a"]""", "not sent: POST /docs: the body has no $.index")]
	[Arguments("not json", "not sent: POST /docs has no single JSON body to check the write fields against")]
	[Arguments("", "not sent: POST /docs has no single JSON body to check the write fields against")]
	[Arguments("""{"index":"prefix-run1-a"}{"index":"x"}""", "not sent: POST /docs has no single JSON body to check the write fields against")]
	public void WriteFieldsAreRequiredAndMatched(string body, string? refusal) =>
		Check(new HttpRunScope { WriteFields = [new HttpFieldScope("$.index", "prefix-run1-*")] }, "POST", "https://shop.test/docs", body).Should().Be(refusal);

	[Test]
	public void EveryWriteFieldMustMatch()
	{
		var scope = new HttpRunScope { WriteFields = [new HttpFieldScope("$.project", "demo"), new HttpFieldScope("$.index", "run1-*")] };

		Check(scope, "POST", "https://shop.test/d", """{"project":"demo","index":"run1-a"}""").Should().BeNull();
		Check(scope, "POST", "https://shop.test/d", """{"project":"prod","index":"run1-a"}""").Should().Contain("$.project is 'prod'");
		Check(scope, "POST", "https://shop.test/d", """{"project":"demo"}""").Should().Contain("the body has no $.index");
	}

	[Test]
	public void AnInvalidBodyByteRefusesInsteadOfThrowing() =>
		new HttpRunScope { WriteFields = [new HttpFieldScope("$.a", "*")] }
			.Check("POST", new Uri("https://shop.test/d"), [0x7b, 0xff, 0x7d])
			.Should()
			.NotBeNull();

	[Test]
	public void FieldScopesParseFromTheCommandLineForm()
	{
		HttpFieldScope.TryParse("$.index=prefix-*", out var field, out _).Should().BeTrue();
		field!.JsonPathText.Should().Be("$.index");
		field.Pattern.Should().Be("prefix-*");
		HttpFieldScope.TryParse("index=x", out _, out var problem).Should().BeFalse();
		problem.Should().Contain("not a JSONPath");
		HttpFieldScope.TryParse("$.index", out _, out problem).Should().BeFalse();
		problem.Should().Be("'$.index' is not path=pattern, such as '$.index=prefix-run1-*'");
	}

	[Test]
	public async Task TheRunnerRefusesAHostOutsideTheListBeforeSendingAnything()
	{
		await using var server = new TestServer();
		var file = Write("GET {{host}}/target\n\n###\nPOST http://example.invalid/login\n\n###\nGET {{host}}/target");

		var result = await HttpFileRunner.RunAsync(file, options: Options(server, new HttpRunScope { Hosts = ["localhost"] }));

		result.Failure.Should().NotBeNull();
		result.Failure.Message.Should().Be("not sent: host 'example.invalid' is not allowed (allowed: localhost)");
		result.Exchanges.Should().ContainSingle("the request in scope ran, the refused one and the rest did not");
	}

	[Test]
	public async Task TheRunnerChecksTheResolvedPathAndBodyOfAWrite()
	{
		await using var server = new TestServer();
		var scope = new HttpRunScope { WritePaths = ["/login"], WriteFields = [new HttpFieldScope("$.user", "ada")] };
		var inScope = Write("POST {{host}}/login\nContent-Type: application/json\n\n{\"user\": \"ada\"}");
		var wrongField = Write("POST {{host}}/login\nContent-Type: application/json\n\n{\"user\": \"eve\"}");
		var wrongPath = Write("POST {{host}}/echo\nContent-Type: application/json\n\n{\"user\": \"ada\"}");
		var viaVariable = Write("@who = real\nPOST {{host}}/login\nContent-Type: application/json\n\n{\"user\": \"{{who}}\"}");

		(await HttpFileRunner.RunAsync(inScope, options: Options(server, scope))).Failure.Should().BeNull();
		(await HttpFileRunner.RunAsync(wrongField, options: Options(server, scope))).Failure!
			.Message
			.Should()
			.Be("not sent: POST /login: $.user is 'eve', which does not match 'ada'");
		(await HttpFileRunner.RunAsync(wrongPath, options: Options(server, scope))).Failure!.Message.Should().StartWith("not sent: POST path '/echo'");
		(await HttpFileRunner.RunAsync(viaVariable, options: Options(server, scope))).Failure!.Message.Should().Contain("$.user is 'real'");
	}

	[Test]
	public async Task ARedirectToAnotherHostIsRefusedBeforeItIsFollowed()
	{
		await using var server = new TestServer();
		var file = Write("GET {{host}}/redirect-to?to=http://example.invalid/x");

		var result = await HttpFileRunner.RunAsync(file, options: Options(server, new HttpRunScope { Hosts = ["localhost"] }));

		result.Failure!.Message.Should().Be("not sent: host 'example.invalid' is not allowed (allowed: localhost)");
		result.Exchanges.Should().BeEmpty();
	}

	[Test]
	public async Task EveryEachCaseIsCheckedAndTheFirstRefusedCaseNamesItsLabel()
	{
		await using var server = new TestServer();
		var file = Write("# @each name in localhost, example.invalid, localhost\nGET http://{{name}}:{{port}}/target\n\n###\nGET {{host}}/target");
		var options = Options(server, new HttpRunScope { Hosts = ["localhost"] });

		var result = await HttpFileRunner.RunAsync(
			file,
			options: new HttpFileRunOptions
			{
				Scope = options.Scope,
				Variables = new Dictionary<string, string>(options.Variables!) { ["port"] = server.BaseAddress.Port.ToString() },
			}
		);

		result.Failures.Should().ContainSingle().Which.Case.Should().Contain("example.invalid");
		result.Failure!.Message.Should().Be("not sent: host 'example.invalid' is not allowed (allowed: localhost)");
		result.Exchanges.Should().ContainSingle("the case in scope ran; the refused one, the case after it and the next request did not");
	}

	[Test]
	public async Task AScopeRefusalIsNeverContinuedPastWhateverTheRequestSays()
	{
		await using var server = new TestServer();
		var file = Write(
			"# @continue-on-failure\n# @each name in example.invalid, other.invalid\nGET http://{{name}}/a\n\n###\n# @continue-on-failure\nGET {{host}}/target"
		);

		var result = await HttpFileRunner.RunAsync(file, options: Options(server, new HttpRunScope { Hosts = ["localhost"] }));

		result.Failures.Should().ContainSingle("a request outside the scope stops the run, as a refused write does in a read-only run");
		result.Exchanges.Should().BeEmpty();
	}

	[Test]
	public async Task NoScopeSendsEveryRequestAsBefore()
	{
		await using var server = new TestServer();
		var file = Write("POST {{host}}/login\nContent-Type: application/json\n\n{}");

		(await HttpFileRunner.RunAsync(file, options: Options(server, new HttpRunScope()))).Failure.Should().BeNull();
	}
}
