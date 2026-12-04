using System.Reflection;
using System.Runtime.CompilerServices;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

namespace Nullean.Snapshots.Relevance;

/// <summary>Runs a judgement set against your own search code, in process.</summary>
public static class RelevanceRun
{
	/// <summary>
	/// Runs every query of the set against <paramref name="target"/> and scores the results with the human labels. A relative
	/// <paramref name="setFile"/> is relative to the test project, as for the <c>.http</c> runner.
	/// </summary>
	/// <param name="setFile">A <c>*.judgements.yaml</c> file.</param>
	/// <param name="target">What answers a query: a <see cref="DelegateTarget"/> over your search, or any judy target.</param>
	/// <param name="options">How the run goes: concurrency, depth, and <see cref="RunOptions.Presence"/> to mark stale judgements.</param>
	/// <param name="normalizer">How ids are normalised before they are compared. Defaults to leaving them as they are.</param>
	/// <param name="labels">Which labels score the run. Human ratings only by default; see <see cref="RelevanceLabels"/> for the labels <c>judy judge</c> wrote.</param>
	/// <param name="cancellationToken">Cancels the run.</param>
	/// <param name="callerFilePath">Filled in by the compiler; finds the test project.</param>
	/// <exception cref="FormatException">The set file or its <c>*.llm.yaml</c> is not valid.</exception>
	public static async Task<RelevanceReport> RunAsync(
		string setFile,
		ISearchTarget target,
		RunOptions? options = null,
		IdNormalizer? normalizer = null,
		RelevanceLabels labels = RelevanceLabels.Human,
		CancellationToken cancellationToken = default,
		[CallerFilePath] string callerFilePath = ""
	)
	{
		ArgumentException.ThrowIfNullOrEmpty(setFile);
		ArgumentNullException.ThrowIfNull(target);
		var path = Path.IsPathRooted(setFile) ? setFile : Path.Combine(ProjectDirectory(callerFilePath), setFile);
		var set = JudgementSet.Load(path);
		normalizer ??= IdNormalizer.None;
		var run = await SetRunner.RunAsync(set, target, normalizer, options ?? new RunOptions(), cancellationToken).ConfigureAwait(false);
		// `judy judge` writes its grades next to the set. Human ratings always win; a missing file is an empty cache.
		var cache = labels == RelevanceLabels.Human ? null : JudgeCache.Load(JudgeCache.PathFor(path));
		var book = LabelBook.Create(set, normalizer, cache, includeLlm: labels == RelevanceLabels.All);
		var card = Scorecard.Compute(set, run, book);
		// Keep the human-only numbers beside the combined ones, as `judy run` does, so a reviewer sees what the LLM labels moved.
		var human = book.HasLlmLabels ? Scorecard.Compute(set, run, LabelBook.Create(set, normalizer, null, includeLlm: false)) : null;
		var results = ResultsData.From(run, card, book.HasLlmLabels ? "human+llm" : "human", human);
		return new RelevanceReport
		{
			SetPath = path,
			Target = target.Name,
			Results = results,
			Gates = card.Evaluate(set, target.Name),
			Misses = [.. results.Items.Where(i => i.Error is null && i.FirstRelevantRank is null && i.Metrics.Count > 0)],
		};
	}

	/// <summary>The test project's folder: from the metadata the Nullean.Snapshots build targets write, else the nearest folder above the caller holding a <c>*.csproj</c>.</summary>
	private static string ProjectDirectory(string callerFilePath)
	{
		var fromMetadata = Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>().LastOrDefault(
			a => a.Key == "Nullean.Snapshots.ProjectDirectory"
		)?.Value;
		if (!string.IsNullOrWhiteSpace(fromMetadata))
			return fromMetadata;
		for (var dir = Path.GetDirectoryName(callerFilePath); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
		{
			if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.csproj").Any())
				return dir;
		}

		throw new InvalidOperationException(
			$"Cannot find the test project for '{callerFilePath}'. Reference Nullean.Snapshots from the test project so its build targets record it, or pass a full path."
		);
	}
}
