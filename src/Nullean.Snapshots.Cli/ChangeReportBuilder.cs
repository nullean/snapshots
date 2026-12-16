using System.IO.Abstractions;
using System.Security;
using Nullean.Snapshots.Images;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// Turns pending snapshots into a <see cref="ChangeReport"/>: the diff of each text snapshot and the pictures of each image
/// snapshot. Everything read goes through <paramref name="fs"/>, which the caller scopes to the root, and everything that goes into the
/// report passes <paramref name="mask"/> (text) or the PNG codec (pictures) first. A file that cannot be used is skipped with a
/// warning and never fails the report.
/// </summary>
internal sealed class ChangeReportBuilder(IFileSystem fs, string root, SecretMask mask, bool images)
{
	public ChangeReport Build(IReadOnlyList<PendingSnapshot> pending, ReportProvenance provenance)
	{
		var entries = new List<ChangeEntry>();
		var warnings = new List<string>();
		var omitted = new List<string>();
		var imageBytes = 0L;
		foreach (var snapshot in pending)
		{
			if (entries.Count >= ReportLimits.MaxEntries)
			{
				omitted.Add(snapshot.Key);
				continue;
			}

			try
			{
				entries.Add(Entry(snapshot, ref imageBytes));
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
			{
				// A file that cannot be read, or that the scope refused (a link out of the root): said, never shown.
				warnings.Add($"{snapshot.Key}: {mask.Apply(e.Message)}");
			}
		}

		return new ChangeReport(entries, omitted, mask.Count, warnings, provenance);
	}

	private ChangeEntry Entry(PendingSnapshot snapshot, ref long imageBytes)
	{
		var received = Relative(snapshot.ReceivedPath);
		if (snapshot.Inline is { } inline)
		{
			var expected = SnapshotText.Normalize(inline.Edit.Expected ?? string.Empty);
			var (hunks, hidden) = Hunks(expected, SnapshotText.Normalize(inline.Edit.NewValue));
			var location = Relative(snapshot.VerifiedPath) + ":" + inline.Edit.Line.ToString(System.Globalization.CultureInfo.InvariantCulture);
			return new ChangeEntry(snapshot.Key, snapshot.Extension, snapshot.IsNew, snapshot.IsNew ? null : location, received, hunks, hidden, [], []);
		}

		var verified = snapshot.IsNew ? null : Relative(snapshot.VerifiedPath);
		var receivedFile = fs.FileInfo.New(snapshot.ReceivedPath);
		if (snapshot.Extension != "png" && receivedFile.Length > ReportLimits.MaxTextBytes)
			return Plain(snapshot, verified, received, $"The received file is {receivedFile.Length:N0} bytes, too large to show here. Run snap diff locally.");

		var bytes = fs.File.ReadAllBytes(snapshot.ReceivedPath);
		if (SnapshotPath.IsBinary(bytes))
			return Binary(snapshot, verified, received, bytes, ref imageBytes);

		if (!snapshot.IsNew && fs.FileInfo.New(snapshot.VerifiedPath).Length > ReportLimits.MaxTextBytes)
			return Plain(snapshot, verified, received, "The verified file is too large to show here. Run snap diff locally.");
		var before = snapshot.IsNew ? string.Empty : SnapshotText.Normalize(fs.File.ReadAllText(snapshot.VerifiedPath, SnapshotText.Encoding));
		var after = SnapshotText.Normalize(SnapshotText.Encoding.GetString(bytes));
		var (lines, hiddenLines) = Hunks(before, after);
		var notes = new List<string>();
		// Both sides are masked before they are compared: a secret that changed shows as the same mask, never as two values.
		if (lines.Count == 0 && before != after)
			notes.Add("The files differ only in values masked in this report.");
		return new ChangeEntry(snapshot.Key, snapshot.Extension, snapshot.IsNew, verified, received, lines, hiddenLines, [], notes);
	}

	private static ChangeEntry Plain(PendingSnapshot snapshot, string? verified, string received, string note) =>
		new(snapshot.Key, snapshot.Extension, snapshot.IsNew, verified, received, [], 0, [], [note]);

	/// <summary>The diff of two texts, masked and cut at <see cref="ReportLimits.MaxDiffLines"/> lines.</summary>
	private (IReadOnlyList<IReadOnlyList<string>> Hunks, int Hidden) Hunks(string expected, string actual)
	{
		var shown = new List<IReadOnlyList<string>>();
		var budget = ReportLimits.MaxDiffLines;
		var hidden = 0;
		foreach (var hunk in LineDiff.Hunks(mask.Apply(expected), mask.Apply(actual)))
		{
			if (budget <= 0)
			{
				hidden += hunk.Count;
				continue;
			}

			if (hunk.Count > budget)
			{
				shown.Add([.. hunk.Take(budget)]);
				hidden += hunk.Count - budget;
				budget = 0;
				continue;
			}

			shown.Add(hunk);
			budget -= hunk.Count;
		}

		return (shown, hidden);
	}

	/// <summary>
	/// A PNG snapshot's pictures: verified, received, and the diff and zoom the test wrote. Each is decoded and encoded again, so
	/// metadata chunks (<c>tEXt</c>, <c>iTXt</c>, <c>eXIf</c>) and anything appended after the image end do not travel.
	/// </summary>
	private ChangeEntry Binary(PendingSnapshot snapshot, string? verified, string received, byte[] receivedBytes, ref long imageBytes)
	{
		var notes = new List<string>();
		if (snapshot.Extension != "png")
		{
			notes.Add("A binary snapshot has no preview here. Run snap review locally.");
			return new ChangeEntry(snapshot.Key, snapshot.Extension, snapshot.IsNew, verified, received, [], 0, [], notes);
		}

		if (!images)
		{
			notes.Add("Pictures are left out of this report (--no-images).");
			return new ChangeEntry(snapshot.Key, snapshot.Extension, snapshot.IsNew, verified, received, [], 0, [], notes);
		}

		var pictures = new List<ChangeImage>();
		var used = imageBytes;
		if (!snapshot.IsNew)
			Add("verified", fs.File.ReadAllBytes(snapshot.VerifiedPath));
		Add("received", receivedBytes);
		var directory = fs.Path.GetDirectoryName(snapshot.ReceivedPath)!;
		var name = fs.Path.GetFileName(snapshot.ReceivedPath);
		foreach (var file in fs
			.Directory
			.EnumerateFiles(directory)
			.Where(f => SnapshotPath.IsAttachmentOf(fs.Path.GetFileName(f), name))
			.Order(StringComparer.Ordinal))
		{
			var role = file.EndsWith("-zoom.png", StringComparison.Ordinal) ? "zoom" : file.EndsWith("-diff.png", StringComparison.Ordinal) ? "diff" : null;
			if (role is not null)
				Add(role, fs.File.ReadAllBytes(file));
		}

		void Add(string role, byte[] png)
		{
			if (png.Length > 4 * ReportLimits.MaxImageBytes)
			{
				notes.Add($"The {role} picture is {png.Length / 1024:N0} KiB, too large to re-encode, so it is not shown.");
				return;
			}

			byte[] clean;
			try
			{
				clean = Png.Encode(Png.Decode(png));
			}
			catch (Exception e) when (e is FormatException or InvalidDataException or IOException)
			{
				notes.Add($"The {role} picture is not a PNG this tool can read ({e.Message}), so it is not shown.");
				return;
			}

			if (clean.Length > ReportLimits.MaxImageBytes)
			{
				notes.Add(
					$"The {role} picture is {clean.Length / 1024:N0} KiB, over the {ReportLimits.MaxImageBytes / 1024:N0} KiB limit, so it is not shown."
				);
				return;
			}

			if (used + clean.Length > ReportLimits.MaxTotalImageBytes)
			{
				notes.Add($"The {role} picture is left out: this report already holds {ReportLimits.MaxTotalImageBytes / (1024 * 1024)} MiB of pictures.");
				return;
			}

			used += clean.Length;
			pictures.Add(new ChangeImage(role, clean));
		}

		imageBytes = used;
		return new ChangeEntry(snapshot.Key, snapshot.Extension, snapshot.IsNew, verified, received, [], 0, pictures, notes);
	}

	private string Relative(string path) => SnapshotPath.Relative(fs, root, path);
}
