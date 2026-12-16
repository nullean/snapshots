using System.IO.Abstractions;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nullean.Snapshots.Cli;

/// <summary>The pull request a job runs for, read from the runner's environment and event file.</summary>
/// <param name="Repository"><c>owner/name</c>.</param>
/// <param name="Number">The pull request number.</param>
/// <param name="HeadSha">The head commit the workflow was triggered for, not the merge commit <c>GITHUB_SHA</c> names.</param>
/// <param name="ApiUrl">The API root, <c>https</c> only, without a trailing slash.</param>
internal sealed record PullRequestTarget(string Repository, int Number, string HeadSha, string ApiUrl);

/// <summary>The <c>workflow_run</c> a trusted job runs for: a finished run of a pull request's tests, whose data this job renders and publishes.</summary>
/// <param name="Repository"><c>owner/name</c> of this repository.</param>
/// <param name="HeadSha">The commit the finished run tested: the pull request's head, whichever repository it is in.</param>
/// <param name="Number">The pull request number the event lists, which is empty for a fork's run.</param>
/// <param name="RunUrl">The finished run's page, <c>https</c> only.</param>
/// <param name="ApiUrl">The API root, <c>https</c> only, without a trailing slash.</param>
/// <param name="BlobUrl">Where the files of the run's branch are on GitHub, for links.</param>
internal sealed record WorkflowRunTarget(string Repository, string HeadSha, int? Number, string? RunUrl, string ApiUrl, string? BlobUrl = null);

/// <summary>What publishing did: <see cref="Published"/>, or <see cref="Message"/> says why not. Never an exception: a report is an extra and must not fail a build.</summary>
internal sealed record PublishResult(bool Published, string Message);

/// <summary>
/// Publishes a report to a pull request as an artifact (<c>PUT /repos/{repo}/pulls/{n}/artifacts/{name}</c>, GitHub's pull request
/// artifacts). The token comes from <c>GITHUB_TOKEN</c> in the environment only, goes only to the host of <c>GITHUB_API_URL</c> and only
/// over https, never follows a redirect, and never appears in a message. Publishing is refused unless the pull request is open, still at
/// the commit the job ran for, and not from a fork or a <c>pull_request_target</c> run, where the token is either unable to write or is the
/// kind an untrusted pull request must not use.
/// </summary>
internal static partial class PullRequestArtifact
{
	/// <summary>GitHub's rule for an artifact name: starts and ends with a letter or number, with letters, numbers, spaces, periods, hyphens and underscores between.</summary>
	[GeneratedRegex(@"^[\p{L}\p{N}]([\p{L}\p{N}\p{M} ._-]*[\p{L}\p{N}])?$", RegexOptions.CultureInvariant)]
	private static partial Regex ValidName();

	public static bool IsValidName(string name) => name.Length is > 0 and <= 100 && ValidName().IsMatch(name);

	/// <summary>
	/// The pull request this job runs for. Returns <see langword="null"/> and says why in <paramref name="reason"/> when it is not a job a
	/// report can be published from.
	/// </summary>
	public static PullRequestTarget? Resolve(IFileSystem fs, IReadOnlyDictionary<string, string?> env, out string reason)
	{
		string? Get(string name) => env.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

		reason = string.Empty;
		var eventName = Get("GITHUB_EVENT_NAME");
		if (eventName is null)
		{
			reason = "this is not a GitHub Actions job (GITHUB_EVENT_NAME is not set)";
			return null;
		}

		if (eventName == "pull_request_target")
		{
			reason = "pull_request_target runs with a token that can write, and publishing from it would put output of the pull request's code under that token; " +
				"upload the report as a workflow artifact and publish it from a workflow_run workflow instead";
			return null;
		}

		if (eventName != "pull_request")
		{
			reason = $"the event is '{eventName}', not a pull request";
			return null;
		}

		var repository = Get("GITHUB_REPOSITORY");
		var eventPath = Get("GITHUB_EVENT_PATH");
		if (repository is null || eventPath is null || !fs.File.Exists(eventPath))
		{
			reason = "GITHUB_REPOSITORY or GITHUB_EVENT_PATH is missing";
			return null;
		}

		var api = (Get("GITHUB_API_URL") ?? "https://api.github.com").TrimEnd('/');
		if (!Uri.TryCreate(api, UriKind.Absolute, out var apiUri) || apiUri.Scheme != Uri.UriSchemeHttps)
		{
			reason = "GITHUB_API_URL is not an https URL, so the token would not be sent to it";
			return null;
		}

		try
		{
			using var document = JsonDocument.Parse(fs.File.ReadAllText(eventPath, Encoding.UTF8));
			var pull = document.RootElement.GetProperty("pull_request");
			var number = pull.GetProperty("number").GetInt32();
			var head = pull.GetProperty("head");
			var sha = head.GetProperty("sha").GetString();
			var baseRepo = pull.GetProperty("base").GetProperty("repo").GetProperty("full_name").GetString();
			var headRepo = head.TryGetProperty("repo", out var h) && h.ValueKind == JsonValueKind.Object ? h.GetProperty("full_name").GetString() : null;
			if (!string.Equals(baseRepo, repository, StringComparison.OrdinalIgnoreCase))
			{
				reason = $"the pull request's base is {baseRepo}, not {repository}";
				return null;
			}

			if (!string.Equals(headRepo, baseRepo, StringComparison.OrdinalIgnoreCase))
			{
				reason = "the pull request is from a fork, whose token cannot write to it; publish from a workflow_run workflow instead";
				return null;
			}

			if (sha is not { Length: >= 40 } || number < 1)
			{
				reason = "the event file has no head commit";
				return null;
			}

			return new PullRequestTarget(repository, number, sha, api);
		}
		catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IOException)
		{
			reason = $"the event file could not be read ({e.GetType().Name})";
			return null;
		}
	}

	/// <summary>
	/// The pull request a <c>pull_request</c> job runs for, as a claim to put in a data file: its number and head commit, fork or not. It is
	/// only ever compared with what the trusted job reads from its own event, so a wrong one cannot publish anything, only be refused.
	/// </summary>
	public static ReportClaim ReadClaim(IFileSystem fs, IReadOnlyDictionary<string, string?> env)
	{
		var none = new ReportClaim(null, null);
		if (
			!env.TryGetValue("GITHUB_EVENT_NAME", out var name) || name != "pull_request" ||
			!env.TryGetValue("GITHUB_EVENT_PATH", out var path) || string.IsNullOrWhiteSpace(path) || !fs.File.Exists(path)
		)
			return none;
		try
		{
			using var document = JsonDocument.Parse(fs.File.ReadAllText(path, Encoding.UTF8));
			var pull = document.RootElement.GetProperty("pull_request");
			return new ReportClaim(pull.GetProperty("number").GetInt32(), pull.GetProperty("head").GetProperty("sha").GetString());
		}
		catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IOException)
		{
			return none;
		}
	}

	/// <summary>
	/// The finished run a <c>workflow_run</c> job was triggered for. Returns <see langword="null"/> and says why in <paramref name="reason"/>
	/// when it is not a run of a pull request in this repository.
	/// </summary>
	public static WorkflowRunTarget? ResolveRun(IFileSystem fs, IReadOnlyDictionary<string, string?> env, out string reason)
	{
		string? Get(string name) => env.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

		reason = string.Empty;
		if (Get("GITHUB_EVENT_NAME") != "workflow_run")
		{
			reason =
				$"the event is '{Get("GITHUB_EVENT_NAME") ?? "none"}', not workflow_run: this command publishes what a pull request's run uploaded, from the workflow_run that follows it";
			return null;
		}

		var repository = Get("GITHUB_REPOSITORY");
		var eventPath = Get("GITHUB_EVENT_PATH");
		if (repository is null || eventPath is null || !fs.File.Exists(eventPath))
		{
			reason = "GITHUB_REPOSITORY or GITHUB_EVENT_PATH is missing";
			return null;
		}

		var api = (Get("GITHUB_API_URL") ?? "https://api.github.com").TrimEnd('/');
		if (!Uri.TryCreate(api, UriKind.Absolute, out var apiUri) || apiUri.Scheme != Uri.UriSchemeHttps)
		{
			reason = "GITHUB_API_URL is not an https URL, so the token would not be sent to it";
			return null;
		}

		try
		{
			using var document = JsonDocument.Parse(fs.File.ReadAllText(eventPath, Encoding.UTF8));
			var run = document.RootElement.GetProperty("workflow_run");
			if (run.GetProperty("event").GetString() != "pull_request")
			{
				reason = $"the run was triggered by '{run.GetProperty("event").GetString()}', not a pull request";
				return null;
			}

			var runRepository = run.GetProperty("repository").GetProperty("full_name").GetString();
			if (!string.Equals(runRepository, repository, StringComparison.OrdinalIgnoreCase))
			{
				reason = $"the run is of {runRepository}, not {repository}";
				return null;
			}

			var sha = run.GetProperty("head_sha").GetString();
			if (sha is not { Length: >= 40 })
			{
				reason = "the event has no head commit";
				return null;
			}

			int? number = null;
			if (run.TryGetProperty("pull_requests", out var pulls) && pulls.ValueKind == JsonValueKind.Array)
			{
				foreach (var pull in pulls.EnumerateArray())
				{
					// Only a pull request of this repository that is at the commit the run tested.
					if (
						pull.GetProperty("head").GetProperty("sha").GetString() == sha && string.Equals(
							pull.GetProperty("base").GetProperty("repo").GetProperty("name").GetString(),
							repository[(repository.IndexOf('/') + 1)..],
							StringComparison.OrdinalIgnoreCase
						)
					)
					{
						number = pull.GetProperty("number").GetInt32();
						break;
					}
				}
			}

			var runUrl = run.TryGetProperty("html_url", out var u) && u.GetString() is { } url && url.StartsWith("https://", StringComparison.Ordinal)
				? url
				: null;
			var headRepo = run.TryGetProperty("head_repository", out var hr) && hr.ValueKind == JsonValueKind.Object
				? hr.GetProperty("full_name").GetString()
				: null;
			var headBranch = run.TryGetProperty("head_branch", out var hb) ? hb.GetString() : null;
			var blob = BlobLinks.Build(Get("GITHUB_SERVER_URL") ?? "https://github.com", headRepo ?? repository, headBranch ?? sha);
			return new WorkflowRunTarget(repository, sha, number, runUrl, api, blob);
		}
		catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IOException)
		{
			reason = $"the event file could not be read ({e.GetType().Name})";
			return null;
		}
	}

	/// <summary>
	/// The open pull request of this repository whose head is <see cref="WorkflowRunTarget.HeadSha"/>, for a run whose event does not list
	/// one (a fork's run never does). Exactly one must match: the number is then GitHub's word, not the uploaded file's.
	/// </summary>
	public static async Task<(int? Number, string? Problem)> FindPullRequestAsync(
		HttpClient http,
		WorkflowRunTarget run,
		string token,
		CancellationToken cancel = default
	)
	{
		try
		{
			using var request = Request(HttpMethod.Get, $"{run.ApiUrl}/repos/{run.Repository}/commits/{run.HeadSha}/pulls", token, null);
			using var response = await http.SendAsync(request, cancel).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
				return (null, await Refused(response, "finding the pull request", token, cancel).ConfigureAwait(false));
			using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
			var matching = new List<int>();
			foreach (var pull in body.RootElement.EnumerateArray())
			{
				if (
					pull.GetProperty("state").GetString() == "open" && pull.GetProperty("head").GetProperty("sha").GetString() == run.HeadSha && string.Equals(
						pull.GetProperty("base").GetProperty("repo").GetProperty("full_name").GetString(),
						run.Repository,
						StringComparison.OrdinalIgnoreCase
					)
				)
					matching.Add(pull.GetProperty("number").GetInt32());
			}

			return matching.Count == 1
				? (matching[0], null)
				: (null, matching.Count == 0
					? "no open pull request of this repository is at the commit the run tested"
					: "more than one open pull request is at the commit the run tested");
		}
		catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
		{
			return (null, $"GitHub could not be reached ({e.GetType().Name}: {Cut(e.Message, token)})");
		}
	}

	/// <summary>
	/// Publishes <paramref name="html"/> as the artifact <paramref name="name"/> of the pull request, as an <c>embedded_html</c> document
	/// tied to the head commit. A second publish under the same name saves a new version.
	/// </summary>
	public static async Task<PublishResult> PublishAsync(
		HttpClient http,
		PullRequestTarget target,
		string name,
		string html,
		string token,
		CancellationToken cancel = default
	)
	{
		try
		{
			var pullUrl = $"{target.ApiUrl}/repos/{target.Repository}/pulls/{target.Number}";

			// The pull request may have closed or moved on while the tests ran: a report of an older commit is wrong for the new one.
			if (await CheckPullRequestAsync(http, target, pullUrl, token, cancel).ConfigureAwait(false) is { } refused)
				return new PublishResult(false, refused);

			var json = new MemoryStream();
			await using (var writer = new Utf8JsonWriter(json))
			{
				writer.WriteStartObject();
				writer.WriteString("type", "embedded_html");
				writer.WriteString("commit_oid", target.HeadSha);
				writer.WriteString("body", html);
				writer.WriteEndObject();
			}

			using var put = Request(HttpMethod.Put, $"{pullUrl}/artifacts/{Uri.EscapeDataString(name)}", token, json.ToArray());
			using var result = await http.SendAsync(put, cancel).ConfigureAwait(false);
			return result.IsSuccessStatusCode
				? new PublishResult(true, $"Published the pull request artifact '{name}' to {target.Repository}#{target.Number}.")
				: new PublishResult(false, await Refused(result, $"publishing '{name}'", token, cancel).ConfigureAwait(false));
		}
		catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
		{
			// The message of a transport error can name the URL and nothing secret, but is still cut: it is a line in a log.
			return new PublishResult(false, $"GitHub could not be reached ({e.GetType().Name}: {Cut(e.Message, token)})");
		}
	}

	/// <summary>Why the pull request is no longer the one the job ran for (closed, or at another commit), or <see langword="null"/> when it is.</summary>
	private static async Task<string?> CheckPullRequestAsync(HttpClient http, PullRequestTarget target, string pullUrl, string token, CancellationToken cancel)
	{
		using var read = Request(HttpMethod.Get, pullUrl, token, null);
		using var response = await http.SendAsync(read, cancel).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
			return await Refused(response, "reading the pull request", token, cancel).ConfigureAwait(false);
		using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
		var state = body.RootElement.GetProperty("state").GetString();
		var sha = body.RootElement.GetProperty("head").GetProperty("sha").GetString();
		if (state != "open")
			return $"the pull request is {state}";
		return string.Equals(sha, target.HeadSha, StringComparison.OrdinalIgnoreCase)
			? null
			: $"the pull request moved on to {sha?[..Math.Min(sha.Length, 12)]} while the tests ran on {target.HeadSha[..12]}; the run for the new commit publishes its own report";
	}

	/// <summary>
	/// Removes the artifact <paramref name="name"/> this token published earlier, for a run that found nothing to report: an older version
	/// stays on the pull request, marked outdated, and would say something that is no longer so. GitHub deletes by name only the caller's own
	/// artifact, and a <c>404</c> means there was none. Nothing is removed when the pull request is closed or has moved on to another commit,
	/// since the run for that commit decides.
	/// </summary>
	public static async Task<PublishResult> RetractAsync(
		HttpClient http,
		PullRequestTarget target,
		string name,
		string token,
		CancellationToken cancel = default
	)
	{
		try
		{
			var pullUrl = $"{target.ApiUrl}/repos/{target.Repository}/pulls/{target.Number}";
			if (await CheckPullRequestAsync(http, target, pullUrl, token, cancel).ConfigureAwait(false) is { } refused)
				return new PublishResult(false, refused);
			using var delete = Request(HttpMethod.Delete, $"{pullUrl}/artifacts/{Uri.EscapeDataString(name)}", token, null);
			using var result = await http.SendAsync(delete, cancel).ConfigureAwait(false);
			if (result.StatusCode == System.Net.HttpStatusCode.NotFound)
				return new PublishResult(false, string.Empty);
			return result.IsSuccessStatusCode
				? new PublishResult(true, $"Removed the earlier pull request artifact '{name}' from {target.Repository}#{target.Number}: nothing differs now.")
				: new PublishResult(false, await Refused(result, $"removing '{name}'", token, cancel).ConfigureAwait(false));
		}
		catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
		{
			return new PublishResult(false, $"GitHub could not be reached ({e.GetType().Name}: {Cut(e.Message, token)})");
		}
	}

	private static HttpRequestMessage Request(HttpMethod method, string url, string token, byte[]? json)
	{
		var request = new HttpRequestMessage(method, url);
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
		request.Headers.Accept.ParseAdd("application/vnd.github+json");
		request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
		request.Headers.UserAgent.ParseAdd("snap-report");
		if (json is not null)
		{
			request.Content = new ByteArrayContent(json);
			request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
		}

		return request;
	}

	/// <summary>Says what GitHub refused and the likeliest reason, without the response body beyond its <c>message</c> and never the token.</summary>
	private static async Task<string> Refused(HttpResponseMessage response, string what, string token, CancellationToken cancel)
	{
		string? message = null;
		try
		{
			using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
			message = body.RootElement.TryGetProperty("message", out var m) ? m.GetString() : null;
		}
		catch (JsonException)
		{
			// Not JSON: the status line is enough.
		}

		var hint = response.StatusCode switch
		{
			HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized =>
				"the token needs 'pull-requests: write' (add it to the job's permissions), and a pull request from a fork gets a read-only token",
			HttpStatusCode.NotFound =>
				"pull request artifacts are in public preview: the repository may not have them yet, or the token cannot see the pull request",
			_ => null,
		};
		var line = $"GitHub refused {what}: HTTP {(int)response.StatusCode}";
		if (message is { Length: > 0 })
			line += $" ({Cut(message, token)})";
		return hint is null ? line : $"{line}. {hint}";
	}

	private static string Cut(string text, string token)
	{
		text = text.Replace(token, SecretMask(), StringComparison.Ordinal).ReplaceLineEndings(" ");
		return text.Length > 200 ? text[..200] + "..." : text;
	}

	private static string SecretMask() => Nullean.Snapshots.Reporting.SecretMask.Replacement;
}
