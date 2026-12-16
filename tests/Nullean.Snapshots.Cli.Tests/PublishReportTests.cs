using System.IO.Abstractions.TestingHelpers;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Nullean.Snapshots.Cli;

namespace Nullean.Snapshots.Cli.Tests;

public class PublishReportTests : IDisposable
{
	private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\repo" : "/repo";
	private static readonly string Event = OperatingSystem.IsWindows() ? @"C:\runner\event.json" : "/runner/event.json";

	private const string Head = "0123456789abcdef0123456789abcdef01234567";
	private const string Moved = "fedcba9876543210fedcba9876543210fedcba98";

	// A shape, not a credential.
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

	public PublishReportTests()
	{
		_fs.AddFile(P("tests", "Acme.Tests", "Acme.Tests.csproj"), new("<Project />"));
		_fs.AddFile(Received(ReceivedMarker.FileName), new("project=Acme.Tests\nverified=../../../../tests/Acme.Tests/.snapshots\n"));
		_fs.AddFile(P("tests", "Acme.Tests", ".snapshots", "Rendering", "Table.verified.txt"), new("a\n"));
		_fs.AddFile(Received("Rendering", "Table.received.txt"), new("b\n"));
		Pull();
		_env["GITHUB_EVENT_NAME"] = "pull_request";
		_env["GITHUB_REPOSITORY"] = "acme/shop";
		_env["GITHUB_EVENT_PATH"] = Event;
		_env["GITHUB_TOKEN"] = Token;
	}

	/// <summary>The event file of a pull request; <paramref name="headRepo"/> is a fork when it differs from the base.</summary>
	private void Pull(string baseRepo = "acme/shop", string headRepo = "acme/shop", string sha = Head, int number = 7)
	{
		_fs.Directory.CreateDirectory(_fs.Path.GetDirectoryName(Event)!);
		_fs.File.WriteAllText(
			Event,
			"""{"pull_request":{"number":NUMBER,"head":{"sha":"SHA","repo":{"full_name":"HEAD"}},"base":{"repo":{"full_name":"BASE"}}}}"""
				.Replace("NUMBER", number.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
				.Replace("SHA", sha, StringComparison.Ordinal)
				.Replace("HEAD", headRepo, StringComparison.Ordinal)
				.Replace("BASE", baseRepo, StringComparison.Ordinal)
		);
	}

	private SnapCli Cli() => new(_fs, Root, _out, _err, _env, _http);

	private Task<int> Publish(string name = "snapshots", bool dryRun = false, string? html = null) =>
		Cli().ReportAsync(html, images: true, redact: null, prArtifact: true, prArtifactName: name, dryRun: dryRun);

	[Test]
	public async Task PublishesTheReportAsAnEmbeddedHtmlArtifactTiedToTheHeadCommit()
	{
		(await Publish()).Should().Be(ExitCode.Ok);

		_http
			.Requests
			.Select(r => $"{r.Method} {r.Url}")
			.Should()
			.Equal("GET https://api.github.com/repos/acme/shop/pulls/7", "PUT https://api.github.com/repos/acme/shop/pulls/7/artifacts/snapshots");
		var put = _http.Requests[1];
		put.Authorization.Should().Be($"Bearer {Token}");
		using var body = JsonDocument.Parse(put.Body!);
		body.RootElement.GetProperty("type").GetString().Should().Be("embedded_html");
		body.RootElement.GetProperty("commit_oid").GetString().Should().Be(Head, "the head commit the job was triggered for, not the merge commit");
		body.RootElement.GetProperty("body").GetString().Should().StartWith("<!doctype html>").And.Contain("Acme.Tests/Rendering/Table");
		_out.ToString().Should().Contain("Published the pull request artifact 'snapshots' to acme/shop#7.");
	}

	[Test]
	public async Task AnArtifactNameWithASpaceIsEscapedInTheUrl()
	{
		await Publish("snapshots linux");

		_http.Requests[1].Url.Should().EndWith("/artifacts/snapshots%20linux");
	}

	[Test]
	public async Task AnInvalidNameIsAUsageErrorAndNothingIsSent()
	{
		(await Publish("-bad name-")).Should().Be(ExitCode.Usage);

		_http.Requests.Should().BeEmpty();
		_err.ToString().Should().Contain("is not a valid artifact name");
	}

	[Test]
	public async Task WithNothingPendingNothingIsPublished()
	{
		_fs.File.Delete(Received("Rendering", "Table.received.txt"));

		(await Publish()).Should().Be(ExitCode.Ok);

		_http.Requests.Should().NotContain(r => r.Method == "PUT", "a clean run is not news");
		_out.ToString().Should().Contain("No pending snapshots: no report written.");
	}

	[Test]
	public async Task WithNothingPendingAnEarlierArtifactOfTheSameNameIsRemoved()
	{
		_fs.File.Delete(Received("Rendering", "Table.received.txt"));

		(await Publish("snapshots linux")).Should().Be(ExitCode.Ok);

		_http
			.Requests
			.Select(r => $"{r.Method} {r.Url}")
			.Should()
			.Equal("GET https://api.github.com/repos/acme/shop/pulls/7", "DELETE https://api.github.com/repos/acme/shop/pulls/7/artifacts/snapshots%20linux");
		_out.ToString().Should().Contain("Removed the earlier pull request artifact 'snapshots linux'");
	}

	[Test]
	public async Task NothingIsSaidWhenThereWasNoEarlierArtifact()
	{
		_fs.File.Delete(Received("Rendering", "Table.received.txt"));
		_http.DeleteStatus = HttpStatusCode.NotFound;

		(await Publish()).Should().Be(ExitCode.Ok);

		_http.Requests.Should().Contain(r => r.Method == "DELETE");
		(_out.ToString() + _err).Should().NotContain("Removed").And.NotContain("not removed");
	}

	[Test]
	public async Task AnEarlierArtifactIsLeftWhenThePullRequestMovedOn()
	{
		_fs.File.Delete(Received("Rendering", "Table.received.txt"));
		_http.Pull = ("open", new string('f', 40));

		await Publish();

		_http.Requests.Should().NotContain(r => r.Method == "DELETE", "the run for the new commit decides");
	}

	[Test]
	public async Task AnEarlierArtifactIsLeftWithoutATokenAndOnADryRun()
	{
		_fs.File.Delete(Received("Rendering", "Table.received.txt"));
		await Publish(dryRun: true);
		_env.Remove("GITHUB_TOKEN");
		await Publish();

		_http.Requests.Should().BeEmpty();
		_out.ToString().Should().Contain("Dry run: would remove an earlier 'snapshots'");
	}

	[Test]
	public async Task AReportWithoutThePublishFlagNeverRemovesAnything()
	{
		_fs.File.Delete(Received("Rendering", "Table.received.txt"));

		(await Cli().ReportAsync("report.html", images: true, redact: null)).Should().Be(ExitCode.Ok);

		_out.ToString().Should().Contain("No pending snapshots");
		_http.Requests.Should().BeEmpty();
	}

	[Test]
	public async Task AllowsPublishingWithoutAFileAndWithOne()
	{
		await Publish(html: "report.html");

		_fs.File.Exists(P("report.html")).Should().BeTrue();
		_http.Requests.Should().HaveCount(2);
	}

	[Test]
	public async Task PullRequestTargetIsRefusedBecauseItsTokenCanWrite()
	{
		_env["GITHUB_EVENT_NAME"] = "pull_request_target";

		(await Publish()).Should().Be(ExitCode.Ok);

		_http.Requests.Should().BeEmpty();
		_err.ToString().Should().Contain("pull_request_target").And.Contain("workflow_run");
	}

	[Test]
	public async Task APullRequestFromAForkIsRefusedBecauseItsTokenCannotWrite()
	{
		Pull(headRepo: "stranger/shop");

		(await Publish()).Should().Be(ExitCode.Ok);

		_http.Requests.Should().BeEmpty();
		_err.ToString().Should().Contain("from a fork");
	}

	[Test]
	public async Task APullRequestOfAnotherRepositoryIsRefused()
	{
		Pull(baseRepo: "other/repo", headRepo: "other/repo");

		await Publish();

		_http.Requests.Should().BeEmpty();
		_err.ToString().Should().Contain("base is other/repo, not acme/shop");
	}

	[Test]
	public async Task AnEventThatIsNotAPullRequestIsNotPublishedFrom()
	{
		_env["GITHUB_EVENT_NAME"] = "push";

		await Publish();

		_http.Requests.Should().BeEmpty();
		_err.ToString().Should().Contain("the event is 'push', not a pull request");
	}

	[Test]
	public async Task OutsideGitHubActionsItSaysSoAndSendsNothing()
	{
		_env.Remove("GITHUB_EVENT_NAME");

		(await Publish()).Should().Be(ExitCode.Ok);

		_http.Requests.Should().BeEmpty();
		_err.ToString().Should().Contain("not a GitHub Actions job");
	}

	[Test]
	public async Task AnApiUrlThatIsNotHttpsNeverGetsTheToken()
	{
		_env["GITHUB_API_URL"] = "http://api.example.com";

		await Publish();

		_http.Requests.Should().BeEmpty();
		_err.ToString().Should().Contain("not an https URL");
	}

	[Test]
	public async Task AnEnterpriseApiUrlIsUsed()
	{
		_env["GITHUB_API_URL"] = "https://ghe.acme.test/api/v3/";

		await Publish();

		_http.Requests[0].Url.Should().Be("https://ghe.acme.test/api/v3/repos/acme/shop/pulls/7");
	}

	[Test]
	public async Task WithoutATokenItSaysHowToPassOneAndSendsNothing()
	{
		_env.Remove("GITHUB_TOKEN");

		await Publish();

		_http.Requests.Should().BeEmpty();
		_err.ToString().Should().Contain("GITHUB_TOKEN is not set");
	}

	[Test]
	public async Task APullRequestThatMovedOnIsNotPublishedToBecauseTheReportIsOfAnOlderCommit()
	{
		_http.Pull = (state: "open", sha: Moved);

		(await Publish()).Should().Be(ExitCode.Ok);

		_http.Requests.Should().ContainSingle("only the read: no PUT").Which.Method.Should().Be("GET");
		_err.ToString().Should().Contain("moved on to fedcba987654");
	}

	[Test]
	public async Task AClosedPullRequestIsNotPublishedTo()
	{
		_http.Pull = (state: "closed", sha: Head);

		await Publish();

		_http.Requests.Should().ContainSingle();
		_err.ToString().Should().Contain("the pull request is closed");
	}

	[Test]
	public async Task ARefusalIsAWarningWithTheLikelyCauseAndNeverFailsTheRun()
	{
		_http.PutStatus = HttpStatusCode.Forbidden;
		_http.PutBody = """{"message":"Resource not accessible by integration"}""";

		(await Publish()).Should().Be(ExitCode.Ok);

		_err.ToString().Should().Contain("HTTP 403").And.Contain("Resource not accessible by integration").And.Contain("pull-requests: write");
	}

	[Test]
	public async Task ARefusalThatEchoesTheTokenNeverShowsIt()
	{
		_http.PutStatus = HttpStatusCode.BadRequest;
		_http.PutBody = $$"""{"message":"bad credentials {{Token}} sent"}""";

		await Publish();

		(_err + _out.ToString()).Should().NotContain(Token).And.Contain("bad credentials ***");
	}

	[Test]
	public async Task PreviewNotEnabledIsExplained()
	{
		_http.PutStatus = HttpStatusCode.NotFound;

		await Publish();

		_err.ToString().Should().Contain("HTTP 404").And.Contain("public preview");
	}

	[Test]
	public async Task AnUnreachableGitHubIsAWarning()
	{
		_http.Throw = new HttpRequestException("name resolution failed");

		(await Publish()).Should().Be(ExitCode.Ok);

		_err.ToString().Should().Contain("could not be reached").And.Contain("name resolution failed");
	}

	[Test]
	public async Task OnGitHubActionsAWarningIsAnAnnotation()
	{
		_env["GITHUB_ACTIONS"] = "true";
		_env["GITHUB_EVENT_NAME"] = "pull_request_target";

		await Publish();

		_out.ToString().Should().Contain("::warning title=snap report::No pull request artifact was published: pull_request_target");
	}

	[Test]
	public async Task ADryRunSaysWhatWouldBePublishedAndSendsNothingEvenWithAToken()
	{
		(await Publish(dryRun: true)).Should().Be(ExitCode.Ok);

		_http.Requests.Should().BeEmpty();
		_out.ToString().Should().Contain("Dry run: would publish 'snapshots'").And.Contain("to acme/shop#7 at 0123456789ab");
	}

	[Test]
	public async Task ADryRunNeedsNoToken()
	{
		_env.Remove("GITHUB_TOKEN");

		await Publish(dryRun: true);

		_out.ToString().Should().Contain("Dry run: would publish");
	}

	[Test]
	public async Task ADryRunWithoutPrArtifactIsAUsageError()
	{
		(await Cli().ReportAsync("r.html", images: true, redact: null, dryRun: true)).Should().Be(ExitCode.Usage);
	}

	[Test]
	public async Task NeitherAFileNorPublishingIsAUsageError()
	{
		(await Cli().ReportAsync(null, images: true, redact: null)).Should().Be(ExitCode.Usage);

		_err.ToString().Should().Contain("--html <file>").And.Contain("--pr-artifact");
	}

	[Test]
	public async Task WritesWhatAStepCanReadAsOutputs()
	{
		_env["GITHUB_OUTPUT"] = P("out.txt");

		await Publish();

		_fs.File.ReadAllText(P("out.txt")).ReplaceLineEndings("\n").Should().Be("changed=1\npublished=true\n");
	}

	[Test]
	public async Task OutputsSayNothingChangedAndNothingWasPublishedOnACleanRun()
	{
		_env["GITHUB_OUTPUT"] = P("out.txt");
		_fs.File.Delete(Received("Rendering", "Table.received.txt"));

		await Publish();

		_fs.File.ReadAllText(P("out.txt")).ReplaceLineEndings("\n").Should().Be("changed=0\npublished=false\n");
	}

	[Test]
	public async Task OutputsAfterARefusalSayHowManyChangedButNotPublished()
	{
		_env["GITHUB_OUTPUT"] = P("out.txt");
		_http.PutStatus = HttpStatusCode.Forbidden;

		await Publish();

		_fs.File.ReadAllText(P("out.txt")).ReplaceLineEndings("\n").Should().Be("changed=1\npublished=false\n");
	}

	[Test]
	public async Task TheOutputsFileHasNoByteOrderMarkThatWouldRenameTheFirstOutput()
	{
		_env["GITHUB_OUTPUT"] = P("out.txt");

		await Publish();

		_fs.File.ReadAllBytes(P("out.txt")).Take(3).Should().NotEqual([0xEF, 0xBB, 0xBF]);
	}

	[Test]
	public async Task NoOutputFileMeansNoOutputs()
	{
		await Publish();

		_fs.File.Exists(P("out.txt")).Should().BeFalse();
	}

	[Test]
	public async Task TheTokenIsNeverInTheReportItself()
	{
		_fs.AddFile(Received("Rendering", "Env.received.txt"), new($"token={Token}\n"));

		await Publish();

		Encoding.UTF8.GetString(_http.Requests[1].Body!).Should().NotContain(Token);
	}

	/// <summary>A GitHub that answers the pull request read and the artifact write, and records what was sent.</summary>
	private Task<int> Action(params (string Input, string Value)[] inputs)
	{
		foreach (var (input, value) in inputs)
			_env["INPUT_" + input.ToUpperInvariant()] = value;
		return Cli().ActionAsync();
	}

	[Test]
	public async Task TheActionPublishesWithTheTokenInputWhenTheEnvironmentHasNone()
	{
		_env.Remove("GITHUB_TOKEN");

		(await Action(("token", "from-the-input"), ("name", "snapshots linux"))).Should().Be(ExitCode.Ok);

		_http.Requests.Should().Contain(r => r.Method == "PUT" && r.Url.EndsWith("/artifacts/snapshots%20linux", StringComparison.Ordinal));
		_http.Requests.Should().OnlyContain(r => r.Authorization == "Bearer from-the-input");
	}

	[Test]
	public async Task TheActionWritesTheFileAndPublishesNothingWithPublishFalse()
	{
		(await Action(("publish", "false"), ("html", "report.html"))).Should().Be(ExitCode.Ok);

		_http.Requests.Should().BeEmpty();
		_fs.File.Exists(P("report.html")).Should().BeTrue();
	}

	[Test]
	public async Task TheActionDryRunSendsNothing()
	{
		await Action(("dry-run", "true"));

		_http.Requests.Should().BeEmpty();
		_out.ToString().Should().Contain("Dry run: would publish 'snapshots'");
	}

	[Test]
	public async Task TheActionLeavesPicturesOutAndMasksTheRedactLinesWhenAsked()
	{
		_fs.AddFile(Received("Rendering", "Table.received.txt"), new("b acme-1234 x\n"));

		await Action(("images", "false"), ("redact", "acme-[0-9]+\n\n"), ("html", "report.html"), ("publish", "false"));

		_fs.File.ReadAllText(P("report.html")).Should().NotContain("acme-1234").And.Contain("***");
	}

	[Test]
	public async Task TheActionWritesDataForAFork()
	{
		await Action(("publish", "false"), ("data", "report.json"));

		_fs.File.Exists(P("report.json")).Should().BeTrue();
		_http.Requests.Should().BeEmpty();
	}

	[Test]
	public async Task TheActionPublishDataModeNeedsTheDataInput()
	{
		(await Action(("mode", "publish-data"))).Should().Be(ExitCode.Usage);

		_err.ToString().Should().Contain("needs the data input");
	}

	[Test]
	public async Task TheActionRefusesAModeItDoesNotKnow()
	{
		(await Action(("mode", "<script>"))).Should().Be(ExitCode.Usage);

		_err.ToString().Should().Contain("mode must be report or publish-data");
		_http.Requests.Should().BeEmpty();
	}

	private sealed class Recorder : HttpMessageHandler
	{
		public List<Sent> Requests { get; } = [];

		public (string state, string sha) Pull { get; set; } = ("open", Head);

		public HttpStatusCode PutStatus { get; set; } = HttpStatusCode.Created;

		public HttpStatusCode DeleteStatus { get; set; } = HttpStatusCode.NoContent;

		public string PutBody { get; set; } = "{}";

		public Exception? Throw { get; set; }

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			if (Throw is not null)
				throw Throw;
			Requests.Add(
				new Sent(
					request.Method.Method,
					request.RequestUri!.AbsoluteUri,
					request.Headers.Authorization?.ToString(),
					request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken)
				)
			);
			return request.Method == HttpMethod.Get
				? Json(HttpStatusCode.OK, $$$"""{"state":"{{{Pull.state}}}","head":{"sha":"{{{Pull.sha}}}"}}""")
				: request.Method == HttpMethod.Delete ? Json(DeleteStatus, "{}") : Json(PutStatus, PutBody);
		}

		private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
			new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
	}

	private sealed record Sent(string Method, string Url, string? Authorization, byte[]? Body);
}
