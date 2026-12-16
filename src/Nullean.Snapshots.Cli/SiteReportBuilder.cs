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
			text,
			"baseline",
			"target",
			"",
			result.KindName
		);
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
