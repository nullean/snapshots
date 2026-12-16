using System.IO.Abstractions;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// Publishes a report from the data a pull request's run uploaded (<see cref="ReportData"/>), in a trusted <c>workflow_run</c> job. The
/// run may have been a fork's, so nothing in the file is believed: the pull request is the one the event and GitHub name for the run, the
/// file's own claim must agree with it, the text is masked and the pictures encoded again here, and the page is rendered by this code.
/// A refusal is a warning and exit 0; only options that make no sense are a usage error.
/// </summary>
internal sealed class DataPublisher(
	IFileSystem fileSystem,
	string root,
	TextWriter output,
	TextWriter error,
	IReadOnlyDictionary<string, string?> env,
	HttpMessageHandler? httpHandler
)
{
	public async Task<int> PublishAsync(string file, string name, IReadOnlyList<string>? redact, string? html, bool dryRun, CancellationToken cancel)
	{
		var delivery = new ReportDelivery(fileSystem, root, output, error, env, httpHandler);
		if (delivery.CheckOptions(html, true, name, dryRun) is { } usage)
			return usage;
		SecretMask mask;
		try
		{
			mask = new SecretMask(redact, env);
		}
		catch (ArgumentException e)
		{
			error.WriteLine("Error: " + e.Message);
			return ExitCode.Usage;
		}

		var run = PullRequestArtifact.ResolveRun(fileSystem, env, out var reason);
		if (run is null)
			return Refuse(delivery, reason);

		var path = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(root, file));
		if (!fileSystem.File.Exists(path))
			return await NothingToPublishAsync(delivery, run, file, name, dryRun, cancel).ConfigureAwait(false);
		if (fileSystem.FileInfo.New(path).Length > ReportData.MaxBytes)
			return Refuse(delivery, $"'{file}' is larger than {ReportData.MaxBytes / (1024 * 1024)} MiB");

		var provenance = new ReportProvenance(run.HeadSha, run.RunUrl, ReportDelivery.ToolVersion(), run.BlobUrl);
		var report = ReportData.Read(fileSystem.File.ReadAllText(path, SnapshotText.Encoding), mask, provenance, out var claim, out var problem);
		if (report is null)
			return Refuse(delivery, $"'{file}' was refused: {problem}");

		env.TryGetValue("GITHUB_TOKEN", out var token);
		var number = run.Number;
		HttpClient? http = null;
		try
		{
			if (number is null)
			{
				// A fork's run lists no pull request: GitHub says which one is at the commit the run tested.
				if (string.IsNullOrWhiteSpace(token))
					return Refuse(
						delivery,
						"GITHUB_TOKEN is not set, and it is needed to find the pull request of this run. Pass it to the step with 'env: GITHUB_TOKEN: ${{ github.token }}'"
					);
				http = new HttpClient(httpHandler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
				var (found, why) = await PullRequestArtifact.FindPullRequestAsync(http, run, token, cancel).ConfigureAwait(false);
				if (found is null)
					return Refuse(delivery, why!);
				number = found;
			}

			if (claim.HeadSha is null || !string.Equals(claim.HeadSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
				return Refuse(
					delivery,
					$"'{file}' was made for {claim.HeadSha?[..Math.Min(claim.HeadSha.Length, 12)] ?? "no commit"}, and this run tested {run.HeadSha[..12]}"
				);
			if (claim.Number is { } claimed && claimed != number)
				return Refuse(delivery, $"'{file}' was made for pull request #{claimed}, and this run is for #{number}");
		}
		finally
		{
			http?.Dispose();
		}

		var target = new PullRequestTarget(run.Repository, number.Value, run.HeadSha, run.ApiUrl);
		return await delivery.DeliverAsync(report, mask, html, true, name, dryRun, "changed snapshot(s)", target, cancel: cancel).ConfigureAwait(false);
	}

	/// <summary>
	/// No data file means the run found nothing that differs (or did not upload it). Either way an earlier report of the pull request is out
	/// of date, so it is removed, on the same pull request the data would have been published to.
	/// </summary>
	private async Task<int> NothingToPublishAsync(
		ReportDelivery delivery,
		WorkflowRunTarget run,
		string file,
		string name,
		bool dryRun,
		CancellationToken cancel
	)
	{
		output.WriteLine($"There is no data file '{file}': the run found nothing that differs, so nothing is published.");
		var number = run.Number;
		if (number is null && env.TryGetValue("GITHUB_TOKEN", out var token) && !string.IsNullOrWhiteSpace(token))
		{
			using var http = new HttpClient(httpHandler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
			number = (await PullRequestArtifact.FindPullRequestAsync(http, run, token, cancel).ConfigureAwait(false)).Number;
		}

		if (number is not null)
			await delivery.RetractAsync(
				true,
				name,
				dryRun,
				new PullRequestTarget(run.Repository, number.Value, run.HeadSha, run.ApiUrl),
				cancel
			).ConfigureAwait(false);
		delivery.WriteOutputs(0, false);
		return ExitCode.Ok;
	}

	private static int Refuse(ReportDelivery delivery, string reason)
	{
		delivery.Warn($"No pull request artifact was published: {reason}.");
		delivery.WriteOutputs(0, false);
		return ExitCode.Ok;
	}
}
