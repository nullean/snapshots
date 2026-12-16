using System.IO.Abstractions;
using System.Security;
using Nullean.Snapshots.Browser;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Cli;

/// <summary>What <c>snap journey compare</c> found for one journey.</summary>
/// <param name="Id">The journey's id.</param>
/// <param name="Failure">The comparison's message: the differences no rule explains, and the rules that would. <see langword="null"/> when it passed.</param>
/// <param name="BaselinePath">The baseline transcript.</param>
/// <param name="TargetPath">The target transcript, or empty.</param>
/// <param name="Pictures">Screenshots that differ between the sites.</param>
/// <param name="BaselineDirectory">The baseline's screenshots.</param>
/// <param name="TargetDirectory">The target's screenshots.</param>
/// <param name="Extension">The extension of the transcript: <c>journey</c>, or <c>responses</c> for an <c>.http</c> file.</param>
/// <param name="KindName">The badge on the page.</param>
internal sealed record SiteJourneyResult(
	string Id,
	string? Failure,
	string BaselinePath,
	string TargetPath,
	IReadOnlyList<ImageDifference> Pictures,
	string BaselineDirectory,
	string TargetDirectory,
	string Extension = "journey",
	string KindName = "site"
);

/// <summary>
/// Turns a site comparison into a <see cref="ChangeReport"/>: one entry for each journey whose transcripts differ in a way no rule
/// explains, with the message the console prints, and one for each screenshot that differs, with the baseline, the target, the diff
/// and the zoom. Like <see cref="ChangeReportBuilder"/> it masks text and re-encodes pictures. The screenshot folders can sit anywhere
/// (the received tree is often above the project), so each picture is read through a view of <paramref name="fs"/> confined to the
/// folder of its site: a link that leaves the folder is refused.
/// </summary>
internal sealed class SiteReportBuilder(IFileSystem fs, string root, SecretMask mask, bool images)
{
	private const int MaxDetailChars = 20_000;
	private const int MaxSteps = 500;

	public ChangeReport Build(IReadOnlyList<SiteJourneyResult> results, ReportProvenance provenance)
	{
		var entries = new List<ChangeEntry>();
		var warnings = new List<string>();
		var omitted = new List<string>();
		var budget = new ReportPictures();
		foreach (var result in results.OrderBy(r => r.Id, StringComparer.Ordinal))
		{
			if (result.Failure is { } failure)
				Add(result.Id, () => Journey(result, failure), entries, omitted, warnings);
			foreach (var picture in result.Pictures)
				Add($"{result.Id} {picture.Name}", () => Picture(result, picture, budget), entries, omitted, warnings);
		}

		return new ChangeReport(entries, omitted, mask.Count, warnings, provenance);
	}

	private static void Add(string key, Func<ChangeEntry> entry, List<ChangeEntry> entries, List<string> omitted, List<string> warnings)
	{
		if (entries.Count >= ReportLimits.MaxEntries)
		{
			omitted.Add(key);
			return;
		}

		try
		{
			entries.Add(entry());
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
		{
			warnings.Add($"{key}: {e.Message}");
		}
	}

	private ChangeEntry Journey(SiteJourneyResult result, string failure)
	{
		var text = mask.Apply(failure.ReplaceLineEndings("\n"));
		var notes = new List<string>();
		if (text.Length > MaxDetailChars)
		{
			text = text[..MaxDetailChars];
			notes.Add("The comparison's message is cut here. Run snap journey compare locally for all of it.");
		}

		var message = FailureMessage.Parse(text);
		var steps = Steps(result, message.Differences, notes);
		// A difference that is in a step is shown there; the rest stay in a table of their own.
		var loose = steps is null ? message.Differences : [.. message.Differences.Where(d => FailureMessage.StepOf(d) is null)];
		return new ChangeEntry(
			result.Id,
			result.Extension,
			false,
			result.BaselinePath.Length > 0 ? Relative(result.BaselinePath) : null,
			result.TargetPath.Length > 0 ? Relative(result.TargetPath) : "(not written)",
			[],
			0,
			[],
			notes,
			message.IsStructured ? null : text,
			"baseline",
			"target",
			"",
			result.KindName,
			message.Summary,
			loose.Count == 0 ? null : loose,
			message.Source,
			steps,
			message.Sections.Count == 0 ? null : message.Sections
		);
	}

	/// <summary>
	/// The steps of the two transcripts side by side, in order: <c>same</c> when a step reads the same on both sites, <c>changed</c> when
	/// it does not, <c>added</c> or <c>removed</c> past the end of the shorter one. The step a difference is in comes from its path:
	/// <c>$[2].tree[0]</c> is the third step, which is where the comparison failed.
	/// </summary>
	private List<ChangeStep>? Steps(SiteJourneyResult result, IReadOnlyList<string> differences, List<string> notes)
	{
		if (result.BaselinePath.Length == 0 || result.TargetPath.Length == 0)
			return null;
		string baseline;
		string target;
		try
		{
			baseline = ReadTranscript(result.BaselinePath);
			target = ReadTranscript(result.TargetPath);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
		{
			notes.Add("The transcripts could not be read for a step view: " + mask.Apply(e.Message));
			return null;
		}

		var before = FailureMessage.Split(baseline);
		var after = FailureMessage.Split(target);
		if (before.Count == 0 && after.Count == 0)
			return null;
		var failing = differences.Select(FailureMessage.StepOf).Where(i => i is not null).Select(i => i!.Value).ToHashSet();
		var steps = new List<ChangeStep>();
		var budget = ReportLimits.MaxDiffLines;
		for (var i = 0; i < Math.Max(before.Count, after.Count) && i < MaxSteps; i++)
		{
			(string Title, string Body)? one = i < before.Count ? before[i] : null;
			(string Title, string Body)? two = i < after.Count ? after[i] : null;
			var state = one is null
				? "added"
				: two is null ? "removed" : one.Value.Body == two.Value.Body && one.Value.Title == two.Value.Title ? "same" : "changed";
			var title = two?.Title ?? one!.Value.Title;
			if (one is not null && two is not null && one.Value.Title != two.Value.Title)
				title = $"{one.Value.Title} → {two.Value.Title}";
			var hunks = new List<IReadOnlyList<string>>();
			var hidden = 0;
			if (state != "same")
			{
				foreach (var hunk in LineDiff.Hunks(one?.Body ?? string.Empty, two?.Body ?? string.Empty))
				{
					if (budget <= 0)
					{
						hidden += hunk.Count;
						continue;
					}

					var shown = hunk.Count > budget ? [.. hunk.Take(budget)] : hunk;
					hidden += hunk.Count - shown.Count;
					budget -= shown.Count;
					hunks.Add(shown);
				}
			}

			steps.Add(new ChangeStep(
				title,
				state,
				state != "same" && failing.Contains(i),
				hunks,
				hidden,
				[.. differences.Where(d => FailureMessage.StepOf(d) == i).Select(FailureMessage.WithoutStep)]
			));
		}

		// No path named a step (the format of a message not known): the first one that differs is where it failed.
		if (!steps.Any(x => x.Failed) && steps.FindIndex(x => x.State != "same") is var first and >= 0)
			steps[first] = steps[first] with { Failed = true };
		return steps;
	}

	private string ReadTranscript(string path)
	{
		var scoped = SnapCli.ScopedTo(fs, fs.Path.GetDirectoryName(path)!);
		if (scoped.FileInfo.New(path).Length > ReportLimits.MaxTextBytes)
			return string.Empty;
		return mask.Apply(SnapshotText.Normalize(scoped.File.ReadAllText(path, SnapshotText.Encoding)));
	}

	private ChangeEntry Picture(SiteJourneyResult result, ImageDifference picture, ReportPictures budget)
	{
		var baseline = fs.Path.Combine(result.BaselineDirectory, picture.Name);
		var target = fs.Path.Combine(result.TargetDirectory, picture.Name);
		var baselineFs = SnapCli.ScopedTo(fs, result.BaselineDirectory);
		var targetFs = SnapCli.ScopedTo(fs, result.TargetDirectory);
		var notes = new List<string>();
		var shown = new List<ChangeImage>();
		var detail = string.Join('\n', new[] { picture.Summary }.Concat(picture.Regions));
		if (!images)
			notes.Add("Pictures are left out of this report (--no-images).");
		else
		{
			if (baselineFs.File.Exists(baseline))
				budget.Add("verified", baselineFs.File.ReadAllBytes(baseline), shown, notes);
			if (targetFs.File.Exists(target))
				budget.Add("received", targetFs.File.ReadAllBytes(target), shown, notes);
			if (picture.DiffPath is { } diff && targetFs.File.Exists(diff))
				budget.Add("diff", targetFs.File.ReadAllBytes(diff), shown, notes);
			if (picture.ZoomPath is { } zoom && targetFs.File.Exists(zoom))
				budget.Add("zoom", targetFs.File.ReadAllBytes(zoom), shown, notes);
		}

		return new ChangeEntry(
			$"{result.Id} {picture.Name}",
			"png",
			false,
			baselineFs.File.Exists(baseline) ? Relative(baseline) : null,
			targetFs.File.Exists(target) ? Relative(target) : "(the target did not take it)",
			[],
			0,
			shown,
			notes,
			mask.Apply(detail),
			"baseline",
			"target",
			"",
			"image"
		);
	}

	private string Relative(string path) => SnapshotPath.Relative(fs, root, path);
}
