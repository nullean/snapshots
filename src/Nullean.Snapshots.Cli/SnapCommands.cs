using System.IO.Abstractions;
using Nullean.Argh;
using Nullean.Snapshots.Browser.Console;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// Review snapshots from Nullean.Snapshots. Exit codes: 0 ok, 1 pending snapshots, 2 usage, 3 IO error.
/// </summary>
internal sealed class SnapCommands
{
	/// <summary>List pending snapshots. Exits 1 when there are any.</summary>
	/// <param name="json">Print a JSON array of {key, ext, state, verified, received} instead.</param>
	/// <param name="root">The folder to search from. Defaults to the current folder.</param>
	public static int Status(bool json = false, string? root = null) => Cli(root).Status(json);

	/// <summary>
	/// Write a self-contained HTML page of the pending snapshots' changes: text diffs and, for image snapshots, the pictures with
	/// their diff. Credentials are masked and pictures re-encoded first. Writes nothing when nothing differs.
	/// </summary>
	/// <param name="html">The file to write. Optional with --pr-artifact.</param>
	/// <param name="noImages">Leave pictures out: for a suite whose screenshots may show secrets, which cannot be masked.</param>
	/// <param name="redact">A regular expression whose matches are masked too. Repeat it for more.</param>
	/// <param name="prArtifact">Publish the report to the pull request this GitHub Actions job runs for, as a pull request artifact. Needs GITHUB_TOKEN with pull-requests: write. Publishes nothing when nothing differs, and a refusal is a warning, not a failure.</param>
	/// <param name="prArtifactName">The artifact's name: a re-run under the same name saves a new version of it. Use one per matrix leg.</param>
	/// <param name="dryRun">With --pr-artifact: say what would be published and publish nothing.</param>
	/// <param name="data">Write the report as data to this file instead of, or as well as, publishing it: for a pull request from a fork, whose job cannot write to the pull request. A workflow_run job publishes it with 'snap report-publish'. Nothing is written when nothing differs.</param>
	/// <param name="root">The folder to search from. Defaults to the current folder.</param>
	/// <param name="cancellationToken">Cancels a publish in progress.</param>
	public static Task<int> Report(
		string? html = null,
		bool noImages = false,
		string[]? redact = null,
		bool prArtifact = false,
		string prArtifactName = "snapshots",
		bool dryRun = false,
		string? data = null,
		string? root = null,
		CancellationToken cancellationToken = default
	) => Cli(root).ReportAsync(html, !noImages, redact, prArtifact, prArtifactName, dryRun, data, cancellationToken);

	/// <summary>
	/// Publish the report a pull request's run wrote with 'snap report --data', from the workflow_run job that follows it. This is how a
	/// pull request from a fork gets a report: the fork's job uploads data and never has a token that writes, and this job, which is
	/// trusted and never runs the fork's code, validates and renders it again. Run it only from a workflow_run workflow.
	/// </summary>
	/// <param name="file">The data file, from the artifact the pull request's run uploaded.</param>
	/// <param name="prArtifactName">The artifact's name: a re-run under the same name saves a new version of it.</param>
	/// <param name="redact">A regular expression whose matches are masked too. Repeat it for more.</param>
	/// <param name="html">Also write the rendered page to this file.</param>
	/// <param name="dryRun">Say what would be published and publish nothing.</param>
	/// <param name="root">The folder the data file and --html are relative to. Defaults to the current folder.</param>
	/// <param name="cancellationToken">Cancels a publish in progress.</param>
	public static Task<int> ReportPublish(
		[Argument] string file,
		string prArtifactName = "snapshots",
		string[]? redact = null,
		string? html = null,
		bool dryRun = false,
		string? root = null,
		CancellationToken cancellationToken = default
	) => Cli(root).PublishDataAsync(file, prArtifactName, redact, html, dryRun, cancellationToken);

	/// <summary>
	/// What the GitHub Action runs: 'snap report' or 'snap report-publish', as its inputs (the INPUT_MODE, INPUT_NAME, INPUT_HTML, INPUT_DATA,
	/// INPUT_IMAGES, INPUT_REDACT, INPUT_PUBLISH, INPUT_DRY-RUN, INPUT_ROOT and INPUT_TOKEN variables) say. Not for running by hand: use those commands.
	/// </summary>
	/// <param name="root">The folder INPUT_ROOT is relative to. Defaults to the current folder.</param>
	/// <param name="cancellationToken">Cancels a publish in progress.</param>
	public static Task<int> Action(string? root = null, CancellationToken cancellationToken = default) => Cli(root).ActionAsync(cancellationToken);

	/// <summary>Show how a received snapshot differs from its verified file.</summary>
	/// <param name="key">A key from 'snap status', any unique suffix of one, or a glob.</param>
	/// <param name="root">The folder to search from. Defaults to the current folder.</param>
	public static int Diff([Argument] string key, string? root = null) => Cli(root).Diff(key);

	/// <summary>
	/// Accept received snapshots: write them as verified and delete the received files. An inline snapshot is written into the
	/// string literal of its test instead, which edits the test's .cs file.
	/// </summary>
	/// <param name="keys">Keys from 'snap status', unique suffixes of them, or globs.</param>
	/// <param name="all">Accept every pending snapshot except stale ones.</param>
	/// <param name="includeStale">With --all, accept stale received files too: ones older than the latest test run of their project, left over from an earlier run.</param>
	/// <param name="root">The folder to search from. Defaults to the current folder.</param>
	public static int Accept([Argument] string[] keys, bool all = false, bool includeStale = false, string? root = null) =>
		Cli(root).Accept(keys, all, includeStale);

	/// <summary>Reject received snapshots: delete the received files and keep the verified ones.</summary>
	/// <param name="keys">Keys from 'snap status', unique suffixes of them, or globs.</param>
	/// <param name="all">Reject every pending snapshot.</param>
	/// <param name="root">The folder to search from. Defaults to the current folder.</param>
	public static int Reject([Argument] string[] keys, bool all = false, string? root = null) => Cli(root).Reject(keys, all);

	/// <summary>Review pending snapshots one by one: see each diff, then accept, reject or skip it.</summary>
	/// <param name="root">The folder to search from. Defaults to the current folder.</param>
	public static int Review(string? root = null) =>
		Cli(root).Review(
			new ConsolePrompt(),
			ConsolePrompt.UseColor,
			ConsolePrompt.UseColor
				? static (png, zoom) => zoom ? TerminalPicture.TryDrawZoom(Console.Out, png) : TerminalPicture.TryDraw(Console.Out, png)
				: null
		);

	/// <summary>List verified snapshots the latest test run did not use. Exits 1 when there are any.</summary>
	/// <param name="json">Print a JSON array of {project, verified} instead.</param>
	/// <param name="delete">Delete them. Run the whole test suite first: a filtered run skips snapshots.</param>
	/// <param name="root">The folder to search from. Defaults to the current folder.</param>
	public static int Orphans(bool json = false, bool delete = false, string? root = null) => Cli(root).Orphans(json, delete);

	private static SnapCli Cli(string? root) => new(new FileSystem(), root ?? Directory.GetCurrentDirectory(), Console.Out, Console.Error, Environment());

	internal static Dictionary<string, string?> Environment() =>
		System
			.Environment
			.GetEnvironmentVariables()
			.Cast<System.Collections.DictionaryEntry>()
			.ToDictionary(e => (string)e.Key, e => e.Value as string, StringComparer.Ordinal);
}
