using System.IO.Abstractions;
using System.Text;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// What happens to a <see cref="ChangeReport"/> once a command has built it: the page is written to a file, published to the pull
/// request, or both, and the step outputs are set. <c>snap report</c> and <c>snap journey compare</c> share it, so the guards on
/// publishing are one piece of code. Every outcome but a usage error is a line, never a failure: a report is an extra.
/// </summary>
internal sealed class ReportDelivery(
	IFileSystem fileSystem,
	string root,
	TextWriter output,
	TextWriter error,
	IReadOnlyDictionary<string, string?> env,
	HttpMessageHandler? httpHandler = null
)
{
	/// <summary>The variables a report reads, for a caller that has a lookup and not the whole environment.</summary>
	public static readonly string[] Variables =
	[
		"GITHUB_ACTIONS",
		"GITHUB_SERVER_URL",
		"GITHUB_REPOSITORY",
		"GITHUB_RUN_ID",
		"GITHUB_SHA",
		"GITHUB_OUTPUT",
		"GITHUB_EVENT_PATH",
		"GITHUB_EVENT_NAME",
		"GITHUB_TOKEN",
		"GITHUB_API_URL",
		"GITHUB_WORKSPACE",
	];

	/// <summary>The exit code for options that do not make sense together, or <see langword="null"/> when they do (a message is written).</summary>
	public int? CheckOptions(string? html, bool prArtifact, string prArtifactName, bool dryRun, string? data = null)
	{
		if (string.IsNullOrWhiteSpace(html) && !prArtifact && string.IsNullOrWhiteSpace(data))
		{
			error.WriteLine(
				"Pass --html <file> to write the report, --pr-artifact to publish it to the pull request, --data <file> to hand it to a workflow_run job, or any of them."
			);
			return ExitCode.Usage;
		}

		if (dryRun && !prArtifact)
		{
			error.WriteLine("--dry-run goes with --pr-artifact: it says what would be published without publishing.");
			return ExitCode.Usage;
		}

		if (prArtifact && !PullRequestArtifact.IsValidName(prArtifactName))
		{
			error.WriteLine(
				$"Error: '{prArtifactName}' is not a valid artifact name: it starts and ends with a letter or number and holds only letters, numbers, spaces, periods, hyphens and underscores."
			);
			return ExitCode.Usage;
		}

		return null;
	}

	public ReportProvenance Provenance()
	{
		env.TryGetValue("GITHUB_SERVER_URL", out var server);
		env.TryGetValue("GITHUB_REPOSITORY", out var repository);
		env.TryGetValue("GITHUB_RUN_ID", out var run);
		// GITHUB_SHA of a pull request job is the merge commit; the page names the head commit, which is what the reviewer sees on the pull request.
		var commit = PullRequestArtifact.ReadClaim(fileSystem, env).HeadSha;
		if (commit is null)
			env.TryGetValue("GITHUB_SHA", out commit);
		var runUrl = server is { Length: > 0 } && repository is { Length: > 0 } && run is { Length: > 0 } ? $"{server}/{repository}/actions/runs/{run}" : null;
		return new ReportProvenance(commit, runUrl, ToolVersion(), BlobLinks.ForJob(fileSystem, env, root));
	}

	/// <summary>
	/// Writes and publishes <paramref name="report"/>, and returns the exit code. A value the report masked is hidden from this job's
	/// log too, before anything else could print it.
	/// </summary>
	public async Task<int> DeliverAsync(
		ChangeReport report,
		SecretMask mask,
		string? html,
		bool prArtifact,
		string prArtifactName,
		bool dryRun,
		string noun,
		PullRequestTarget? target = null,
		string? data = null,
		ReportClaim? claim = null,
		CancellationToken cancel = default
	)
	{
		foreach (var warning in report.Warnings)
			error.WriteLine("Skipping " + warning);
		if (env.TryGetValue("GITHUB_ACTIONS", out var actions) && actions == "true")
		{
			foreach (var value in mask.LogMasks)
				output.WriteLine("::add-mask::" + GitHubActionsReport.Escape(value));
		}

		var page = HtmlReport.Render(report);
		var changed = report.Entries.Count + report.OmittedKeys.Count;
		var summary = $"{changed} {noun}{(mask.Count > 0 ? $", {mask.Count} value(s) masked" : "")}";
		if (string.IsNullOrWhiteSpace(html))
			output.WriteLine($"Report built: {summary}.");
		else
		{
			var path = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(root, html));
			try
			{
				AtomicFile.Write(fileSystem, path, page);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				error.WriteLine($"Error: {html}: {e.Message}");
				return ExitCode.Io;
			}

			output.WriteLine($"Wrote {html}: {summary}.");
		}

		if (!string.IsNullOrWhiteSpace(data) && WriteData(report, data, claim ?? new ReportClaim(null, null)) is { } failed)
			return failed;
		var published = prArtifact && await PublishAsync(page, prArtifactName, dryRun, target, cancel).ConfigureAwait(false);
		WriteOutputs(changed, published);
		return ExitCode.Ok;
	}

	/// <summary>
	/// Writes the report as data (<see cref="ReportData"/>) for a trusted job to publish, which is how a fork's pull request gets a report:
	/// its job cannot write to the pull request. Returns an exit code when the file cannot be written.
	/// </summary>
	private int? WriteData(ChangeReport report, string file, ReportClaim claim)
	{
		var path = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(root, file));
		try
		{
			AtomicFile.Write(fileSystem, path, ReportData.Write(report, claim));
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			error.WriteLine($"Error: {file}: {e.Message}");
			return ExitCode.Io;
		}

		output.WriteLine($"Wrote {file}: the report as data, for 'snap report-publish' in a workflow_run job.");
		return null;
	}

	/// <summary>
	/// What a workflow step can read from <c>steps.&lt;id&gt;.outputs</c>: how many things differ and whether a pull request artifact was
	/// published. Both are numbers or booleans, so nothing a snapshot holds reaches the runner's output file.
	/// </summary>
	public void WriteOutputs(int changed, bool published)
	{
		if (!env.TryGetValue("GITHUB_OUTPUT", out var path) || string.IsNullOrWhiteSpace(path))
			return;
		try
		{
			fileSystem.File.AppendAllText(path, $"changed={changed}\npublished={(published ? "true" : "false")}\n", SnapshotText.Encoding);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			Warn($"The step outputs could not be written to GITHUB_OUTPUT: {e.Message}");
		}
	}

	/// <summary>Publishes the page, or says why it did not: every outcome but a refusal to even try is a line, never a failure.</summary>
	private async Task<bool> PublishAsync(string page, string name, bool dryRun, PullRequestTarget? given, CancellationToken cancel)
	{
		var reason = string.Empty;
		var target = given ?? PullRequestArtifact.Resolve(fileSystem, env, out reason);
		if (target is null)
		{
			Warn($"No pull request artifact was published: {reason}.");
			return false;
		}

		if (dryRun)
		{
			output.WriteLine(
				$"Dry run: would publish '{name}' ({Encoding.UTF8.GetByteCount(page):N0} bytes) to {target.Repository}#{target.Number} at {target.HeadSha[..12]}."
			);
			return false;
		}

		if (!env.TryGetValue("GITHUB_TOKEN", out var token) || string.IsNullOrWhiteSpace(token))
		{
			Warn("No pull request artifact was published: GITHUB_TOKEN is not set. Pass it to the step with 'env: GITHUB_TOKEN: ${{ github.token }}'.");
			return false;
		}

		// No redirects: a redirect is the one way the token could be sent somewhere GITHUB_API_URL did not name.
		using var http = new HttpClient(httpHandler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
		var result = await PullRequestArtifact.PublishAsync(http, target, name, page, token, cancel).ConfigureAwait(false);
		if (result.Published)
			output.WriteLine(result.Message);
		else
			Warn($"No pull request artifact was published: {result.Message}.");
		return result.Published;
	}

	/// <summary>
	/// For a run that found nothing to report: removes the artifact an earlier run of this job published under <paramref name="name"/>, so
	/// the pull request does not keep a report of a difference that is gone. Silent when there is nothing to do: not a pull request job, no
	/// token, no earlier artifact.
	/// </summary>
	public async Task<bool> RetractAsync(bool prArtifact, string name, bool dryRun, PullRequestTarget? given = null, CancellationToken cancel = default)
	{
		if (!prArtifact)
			return false;
		var target = given ?? PullRequestArtifact.Resolve(fileSystem, env, out _);
		if (target is null)
			return false;
		if (dryRun)
		{
			output.WriteLine($"Dry run: would remove an earlier '{name}' from {target.Repository}#{target.Number}.");
			return false;
		}

		if (!env.TryGetValue("GITHUB_TOKEN", out var token) || string.IsNullOrWhiteSpace(token))
			return false;
		using var http = new HttpClient(httpHandler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
		var result = await PullRequestArtifact.RetractAsync(http, target, name, token, cancel).ConfigureAwait(false);
		if (result.Published)
			output.WriteLine(result.Message);
		else if (result.Message.Length > 0)
			Warn($"The earlier pull request artifact was not removed: {result.Message}.");
		return result.Published;
	}

	public void Warn(string message)
	{
		if (env.TryGetValue("GITHUB_ACTIONS", out var actions) && actions == "true")
			output.WriteLine($"::warning title=snap report::{GitHubActionsReport.Escape(message)}");
		else
			error.WriteLine("Warning: " + message);
	}

	public static string ToolVersion() =>
		typeof(ReportDelivery).Assembly.GetCustomAttributes(
			typeof(System.Reflection.AssemblyInformationalVersionAttribute),
			false
		) is [System.Reflection.AssemblyInformationalVersionAttribute v, ..] ? v.InformationalVersion.Split('+')[0] : "unknown";
}
