using System.IO.Abstractions.TestingHelpers;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;

namespace Nullean.Snapshots.Cli.Tests;

/// <summary>A pull request from a fork: its job writes the report as data, and a trusted workflow_run job publishes it.</summary>
public class PublishDataTests : IDisposable
{
	private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\repo" : "/repo";
	private static readonly string Event = OperatingSystem.IsWindows() ? @"C:\runner\event.json" : "/runner/event.json";

	private const string Head = "0123456789abcdef0123456789abcdef01234567";
	private const string Other = "fedcba9876543210fedcba9876543210fedcba98";
	private const string Token = "ghs_0123456789abcdefghijABCDEFGHIJ012345";

	private readonly MockFileSystem _fs = new();
	private readonly StringWriter _out = new();
	private readonly StringWriter _err = new();
	private readonly Recorder _http = new();
	private readonly Dictionary<string, string?> _env = [];

	public void Dispose()
	{
		_out.Dispose();
		_err.Dispose();
		_http.Dispose();
		GC.SuppressFinalize(this);
	}

	private string P(params string[] parts) => _fs.Path.Combine([Root, .. parts]);

	private string Received(params string[] parts) => P([".artifacts", ".snapshots", "received", "Acme.Tests", .. parts]);

	public PublishDataTests()
	{
		_fs.AddFile(P("tests", "Acme.Tests", "Acme.Tests.csproj"), new("<Project />"));
		_fs.AddFile(Received(ReceivedMarker.FileName), new("project=Acme.Tests\nverified=../../../../tests/Acme.Tests/.snapshots\n"));
		_fs.AddFile(P("tests", "Acme.Tests", ".snapshots", "Rendering", "Table.verified.txt"), new("a\n"));
		_fs.AddFile(Received("Rendering", "Table.received.txt"), new("b\n"));
	}

	/// <summary>The job of a pull request from a fork writes its report as data.</summary>
	private async Task<string> ForkWritesData(int number = 7, string sha = Head)
	{
		_env["GITHUB_EVENT_NAME"] = "pull_request";
		_env["GITHUB_EVENT_PATH"] = Event;
		_fs.Directory.CreateDirectory(_fs.Path.GetDirectoryName(Event)!);
		_fs.File.WriteAllText(
			Event,
			"""{"pull_request":{"number":NUMBER,"head":{"sha":"SHA","repo":{"full_name":"fork/shop"}},"base":{"repo":{"full_name":"acme/shop"}}}}""".Replace(
				"NUMBER",
				number.ToString(System.Globalization.CultureInfo.InvariantCulture),
				StringComparison.Ordinal
			).Replace("SHA", sha, StringComparison.Ordinal)
		);
		var code = await new SnapCli(_fs, Root, _out, _err, _env, _http).ReportAsync(null, true, null, data: "data.json");
		code.Should().Be(ExitCode.Ok);
		return _fs.File.ReadAllText(P("data.json"));
	}

	/// <summary>The trusted job, for the finished run of <paramref name="sha"/>; <paramref name="listed"/> is the pull request the event lists, empty for a fork.</summary>
	private Task<int> Trusted(string data, string sha = Head, string? listed = null, bool dryRun = false, string[]? redact = null)
	{
		_fs.File.WriteAllText(P("data.json"), data);
		_env["GITHUB_EVENT_NAME"] = "workflow_run";
		_env["GITHUB_REPOSITORY"] = "acme/shop";
		_env["GITHUB_EVENT_PATH"] = Event;
		_env["GITHUB_TOKEN"] = Token;
		_env.Remove("GITHUB_OUTPUT");
		_fs.Directory.CreateDirectory(_fs.Path.GetDirectoryName(Event)!);
		_fs.File.WriteAllText(
			Event,
			$$$$"""
			{"workflow_run":{"event":"pull_request","head_sha":"{{{{sha}}}}","repository":{"full_name":"acme/shop"},"html_url":"https://github.com/acme/shop/actions/runs/9","pull_requests":[{{{{listed ?? string.Empty}}}}]}}
			"""
		);
		return new SnapCli(_fs, Root, _out, _err, _env, _http).PublishDataAsync("data.json", "snapshots", redact, null, dryRun);
	}

	private string Warnings => _out + _err.ToString();

	[Test]
	public async Task AForkJobWritesTheReportAsDataWithItsClaimAndSendsNothing()
	{
		var data = await ForkWritesData();

		using var json = JsonDocument.Parse(data);
		json.RootElement.GetProperty("version").GetInt32().Should().Be(1);
		json.RootElement.GetProperty("pullRequest").GetProperty("number").GetInt32().Should().Be(7);
		json.RootElement.GetProperty("pullRequest").GetProperty("headSha").GetString().Should().Be(Head);
		json.RootElement.GetProperty("entries")[0].GetProperty("key").GetString().Should().Be("Acme.Tests/Rendering/Table");
		_http.Requests.Should().BeEmpty();
	}

	[Test]
	public async Task NoDataIsWrittenWhenNothingDiffers()
	{
		_fs.File.Delete(Received("Rendering", "Table.received.txt"));

		(await new SnapCli(_fs, Root, _out, _err, _env, _http).ReportAsync(null, true, null, data: "data.json")).Should().Be(ExitCode.Ok);

		_fs.File.Exists(P("data.json")).Should().BeFalse();
	}

	[Test]
	public async Task TheTrustedJobFindsThePullRequestForAForkAndPublishesTheRenderedPage()
	{
		var data = await ForkWritesData();

		(await Trusted(data)).Should().Be(ExitCode.Ok);

		_http
			.Requests
			.Select(r => $"{r.Method} {r.Url}")
			.Should()
			.Equal(
				$"GET https://api.github.com/repos/acme/shop/commits/{Head}/pulls",
				"GET https://api.github.com/repos/acme/shop/pulls/7",
				"PUT https://api.github.com/repos/acme/shop/pulls/7/artifacts/snapshots"
			);
		using var body = JsonDocument.Parse(_http.Requests[2].Body!);
		body.RootElement.GetProperty("commit_oid").GetString().Should().Be(Head);
		var page = body.RootElement.GetProperty("body").GetString()!;
		page.Should().StartWith("<!doctype html>").And.Contain("Acme.Tests/Rendering/Table").And.Contain("https://github.com/acme/shop/actions/runs/9");
	}

	[Test]
	public async Task APullRequestTheEventListsNeedsNoLookup()
	{
		var data = await ForkWritesData();

		await Trusted(data, listed: $$$$"""{"number":7,"head":{"sha":"{{{{Head}}}}"},"base":{"repo":{"name":"shop"}}}""");

		_http.Requests.Select(r => r.Method).Should().Equal("GET", "PUT");
	}

	[Test]
	public async Task DataMadeForAnotherPullRequestNumberIsRefused()
	{
		var data = await ForkWritesData(number: 8);

		(await Trusted(data)).Should().Be(ExitCode.Ok);

		_http.Requests.Should().NotContain(r => r.Method == "PUT");
		Warnings.Should().Contain("was made for pull request #8, and this run is for #7");
	}

	[Test]
	public async Task DataMadeForAnotherCommitIsRefused()
	{
		var data = await ForkWritesData(sha: Other);

		await Trusted(data);

		_http.Requests.Should().NotContain(r => r.Method == "PUT");
		Warnings.Should().Contain("was made for fedcba987654, and this run tested 0123456789ab");
	}

	[Test]
	public async Task DataWithNoCommitClaimIsRefused()
	{
		var data = await ForkWritesData();
		data = data.Replace(Head, string.Empty, StringComparison.Ordinal).Replace(",\"headSha\":\"\"", string.Empty, StringComparison.Ordinal);

		await Trusted(data);

		_http.Requests.Should().NotContain(r => r.Method == "PUT");
	}

	[Test]
	public async Task AJobThatIsNotAWorkflowRunRefusesToPublishData()
	{
		var data = await ForkWritesData();
		_fs.File.WriteAllText(P("data.json"), data);
		_env["GITHUB_REPOSITORY"] = "acme/shop";
		_env["GITHUB_TOKEN"] = Token;

		(await new SnapCli(_fs, Root, _out, _err, _env, _http).PublishDataAsync("data.json", "snapshots", null, null, false)).Should().Be(ExitCode.Ok);

		_http.Requests.Should().BeEmpty();
		Warnings.Should().Contain("the event is 'pull_request', not workflow_run");
	}

	[Test]
	public async Task AWorkflowRunOfAPushIsRefused()
	{
		var data = await ForkWritesData();
		await Trusted(data);
		_http.Requests.Clear();
		_fs.File.WriteAllText(
			Event,
			"""{"workflow_run":{"event":"push","head_sha":"0123456789abcdef0123456789abcdef01234567","repository":{"full_name":"acme/shop"}}}"""
		);

		await new SnapCli(_fs, Root, _out, _err, _env, _http).PublishDataAsync("data.json", "snapshots", null, null, false);

		_http.Requests.Should().BeEmpty();
		Warnings.Should().Contain("not a pull request");
	}

	[Test]
	public async Task NoOpenPullRequestAtTheCommitIsRefused()
	{
		var data = await ForkWritesData();
		_http.Found = "[]";

		await Trusted(data);

		_http.Requests.Should().NotContain(r => r.Method == "PUT");
		Warnings.Should().Contain("no open pull request of this repository is at the commit the run tested");
	}

	[Test]
	public async Task TwoPullRequestsAtTheCommitAreRefusedNotGuessed()
	{
		var data = await ForkWritesData();
		var pull = $$$$"""{"state":"open","number":N,"head":{"sha":"{{{{Head}}}}"},"base":{"repo":{"full_name":"acme/shop"}}}""";
		_http.Found = $"[{pull.Replace("N", "7", StringComparison.Ordinal)},{pull.Replace("N", "9", StringComparison.Ordinal)}]";

		await Trusted(data);

		_http.Requests.Should().NotContain(r => r.Method == "PUT");
		Warnings.Should().Contain("more than one open pull request");
	}

	[Test]
	public async Task ADataFileThatIsNotTheRightVersionIsRefusedBeforeAnyRequest()
	{
		var data = (await ForkWritesData()).Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal);

		(await Trusted(data)).Should().Be(ExitCode.Ok);

		_http.Requests.Should().BeEmpty();
		Warnings.Should().Contain("not report data of version 1");
	}

	[Test]
	public async Task AFileThatIsNotJsonIsRefused()
	{
		(await Trusted("<html>not data")).Should().Be(ExitCode.Ok);

		_http.Requests.Should().BeEmpty();
		Warnings.Should().Contain("could not be read");
	}

	[Test]
	public async Task AMissingDataFileMeansNothingDifferedAndRemovesTheEarlierReport()
	{
		await Trusted("{}");
		_fs.File.Delete(P("data.json"));
		_out.GetStringBuilder().Clear();
		_http.Requests.Clear();

		(await new SnapCli(_fs, Root, _out, _err, _env, _http).PublishDataAsync("data.json", "snapshots", null, null, false)).Should().Be(ExitCode.Ok);

		_out.ToString().Should().Contain("no data file 'data.json'");
		_http.Requests.Select(r => $"{r.Method} {r.Url}").Should().Contain("DELETE https://api.github.com/repos/acme/shop/pulls/7/artifacts/snapshots");
	}

	[Test]
	public async Task ACredentialInTheDataIsMaskedAgainByTheTrustedJob()
	{
		var token = "ghp_" + new string('b', 36);
		var data = (await ForkWritesData()).Replace("\"\\u002Bb\"", $"\"\\u002B{token}\"", StringComparison.Ordinal);
		data.Should().Contain(token, "the fork's job did not mask it, as a modified snap would not");

		await Trusted(data);

		using var body = JsonDocument.Parse(_http.Requests.Last(r => r.Method == "PUT").Body!);
		body.RootElement.GetProperty("body").GetString().Should().NotContain(token).And.Contain("***");
	}

	[Test]
	public async Task APictureThatIsNotAPngIsNotShown()
	{
		var data = await ForkWritesData();
		var png = Convert.ToBase64String("<script>alert(1)</script>"u8.ToArray());
		data = data.Replace("\"images\":[]", $"\"images\":[{{\"role\":\"received\",\"png\":\"{png}\"}}]", StringComparison.Ordinal);

		await Trusted(data);

		using var body = JsonDocument.Parse(_http.Requests.Last(r => r.Method == "PUT").Body!);
		var page = body.RootElement.GetProperty("body").GetString()!;
		page.Should().NotContain("data:image/png").And.NotContain("<script>alert(1)");
		page.Should().Contain("is not a PNG this tool can read");
	}

	private static string WithSteps(string data, string state, string title) =>
		data.Replace(
			"\"images\":[]",
			$"\"images\":[],\"steps\":[{{\"title\":\"{title}\",\"state\":\"{state}\",\"failed\":true,\"hiddenLines\":0,\"hunks\":[[\"-a\",\"+b\"]],\"differences\":[\"$.x\"]}}]",
			StringComparison.Ordinal
		);

	[Test]
	public async Task TheStepsOfAnEntryAreRenderedByTheTrustedJobAndMaskedAgain()
	{
		var token = "ghp_" + new string('c', 36);
		var data = WithSteps(await ForkWritesData(), "changed", $"nav {token}");

		await Trusted(data);

		using var body = JsonDocument.Parse(_http.Requests.Last(r => r.Method == "PUT").Body!);
		var page = body.RootElement.GetProperty("body").GetString()!;
		page.Should().Contain("fails here").And.Contain("class=\"steps\"").And.NotContain(token);
	}

	[Test]
	public async Task AStepWithAStateThatIsNotKnownRefusesTheFile()
	{
		var data = WithSteps(await ForkWritesData(), "<script>", "nav");

		await Trusted(data);

		_http.Requests.Should().NotContain(r => r.Method == "PUT");
		Warnings.Should().Contain("a step has a state that is not");
	}

	[Test]
	public async Task APictureWithAnUnknownRoleRefusesTheFile()
	{
		var data = await ForkWritesData();
		data = data.Replace("\"images\":[]", "\"images\":[{\"role\":\"<script>\",\"png\":\"AAAA\"}]", StringComparison.Ordinal);

		await Trusted(data);

		_http.Requests.Should().NotContain(r => r.Method == "PUT");
		Warnings.Should().Contain("a picture has a role that is not");
	}

	[Test]
	public async Task AnExtensionThatIsNotAPlainWordRefusesTheFile()
	{
		var data = (await ForkWritesData()).Replace("\"extension\":\"txt\"", "\"extension\":\"x\\\" onload=\\\"y\"", StringComparison.Ordinal);

		await Trusted(data);

		_http.Requests.Should().NotContain(r => r.Method == "PUT");
		Warnings.Should().Contain("not a plain word");
	}

	[Test]
	public async Task TheDryRunFindsThePullRequestButPublishesNothing()
	{
		var data = await ForkWritesData();

		await Trusted(data, dryRun: true);

		_http.Requests.Should().NotContain(r => r.Method == "PUT");
		_out.ToString().Should().Contain("Dry run: would publish 'snapshots'").And.Contain("to acme/shop#7 at 0123456789ab");
	}

	[Test]
	public async Task WithoutATokenAForkRunCannotBeMatchedToAPullRequest()
	{
		var data = await ForkWritesData();
		_env["GITHUB_TOKEN"] = null;
		await Trusted(data);
		_env.Remove("GITHUB_TOKEN");
		_http.Requests.Clear();

		await new SnapCli(_fs, Root, _out, _err, _env, _http).PublishDataAsync("data.json", "snapshots", null, null, false);

		_http.Requests.Should().BeEmpty();
		Warnings.Should().Contain("GITHUB_TOKEN is not set");
	}

	/// <summary>A GitHub that answers the commit's pull requests, the pull request and the artifact write.</summary>
	private sealed class Recorder : HttpMessageHandler
	{
		public List<Sent> Requests { get; } = [];

		public string? Found { get; set; }

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Requests.Add(
				new Sent(
					request.Method.Method,
					request.RequestUri!.AbsoluteUri,
					request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken)
				)
			);
			var url = request.RequestUri!.AbsoluteUri;
			if (request.Method == HttpMethod.Put)
				return Json(HttpStatusCode.Created, "{}");
			if (url.EndsWith("/pulls", StringComparison.Ordinal))
				return Json(
					HttpStatusCode.OK,
					Found ?? $$$$"""[{"state":"open","number":7,"head":{"sha":"{{{{Head}}}}"},"base":{"repo":{"full_name":"acme/shop"}}}]"""
				);
			return Json(HttpStatusCode.OK, $$$$"""{"state":"open","head":{"sha":"{{{{Head}}}}"}}""");
		}

		private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
			new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
	}

	private sealed record Sent(string Method, string Url, byte[]? Body);
}
