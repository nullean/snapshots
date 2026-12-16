namespace Nullean.Snapshots.Cli;

/// <summary>
/// <c>snap action</c>: what the GitHub Action runs. A Docker action gives its inputs to the container as <c>INPUT_*</c> variables, so the
/// action is only an image and this command, and the choices between <c>snap report</c> and <c>snap report-publish</c> and their flags are
/// code with tests and not shell in a YAML file.
/// </summary>
internal sealed partial class SnapCli
{
	/// <summary>
	/// Runs the report the action's inputs ask for: <c>mode: report</c> is <c>snap report</c>, <c>mode: publish-data</c> is
	/// <c>snap report-publish</c>. The token input is the one that publishes. Like the commands it runs, a refusal is a warning and exit 0.
	/// </summary>
	public async Task<int> ActionAsync(CancellationToken cancel = default)
	{
		var env = new Dictionary<string, string?>(environment ?? new Dictionary<string, string?>());

		string Input(string name, string fallback = "") =>
			env.TryGetValue("INPUT_" + name.ToUpperInvariant(), out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

		if (!env.TryGetValue("GITHUB_TOKEN", out var existing) || string.IsNullOrWhiteSpace(existing))
			env["GITHUB_TOKEN"] = Input("token");

		var inputRoot = Input("root", ".");
		var folder = fileSystem.Path.GetFullPath(inputRoot, _root);
		var cli = new SnapCli(fileSystem, folder, output, error, env, httpHandler);
		var redact = Input("redact").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		var name = Input("name", "snapshots");
		var html = Input("html");
		var dryRun = Input("dry-run", "false") == "true";

		switch (Input("mode", "report"))
		{
			case "report":
				return await cli.ReportAsync(
					html.Length > 0 ? html : null,
					Input("images", "true") != "false",
					redact,
					Input("publish", "true") != "false",
					name,
					dryRun,
					Input("data") is { Length: > 0 } data ? data : null,
					cancel
				).ConfigureAwait(false);
			case "publish-data":
				if (Input("data") is not { Length: > 0 } file)
				{
					error.WriteLine("Error: mode publish-data needs the data input: the file the pull request's run uploaded.");
					return ExitCode.Usage;
				}

				return await cli.PublishDataAsync(file, name, redact, html.Length > 0 ? html : null, dryRun, cancel).ConfigureAwait(false);
			default:
				error.WriteLine($"Error: mode must be report or publish-data, not '{Input("mode")}'.");
				return ExitCode.Usage;
		}
	}
}
