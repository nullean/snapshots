using System.Security.Cryptography;
using System.Text;

namespace Nullean.Snapshots.Reporting;

/// <summary>The limits that keep a report small enough to publish and quick to open. Anything cut is said so in the page.</summary>
internal static class ReportLimits
{
	/// <summary>A received or verified text file larger than this is not diffed.</summary>
	public const long MaxTextBytes = 2 * 1024 * 1024;

	/// <summary>Diff lines shown for one snapshot; the rest are counted.</summary>
	public const int MaxDiffLines = 400;

	/// <summary>Snapshots with a page section; the rest are listed by key.</summary>
	public const int MaxEntries = 200;

	/// <summary>One embedded picture, after it was re-encoded. GitHub's own sample recommends 1.5 MB and stops at 4 MB.</summary>
	public const int MaxImageBytes = 1536 * 1024;

	/// <summary>All pictures of one page together.</summary>
	public const int MaxTotalImageBytes = 6 * 1024 * 1024;
}

/// <summary>One picture of a changed image snapshot. <paramref name="Role"/> is <c>verified</c>, <c>received</c>, <c>diff</c> or <c>zoom</c>.</summary>
internal sealed record ChangeImage(string Role, byte[] Png);

/// <summary>One pending snapshot as a report shows it: what it is, and the change itself as diff hunks or pictures.</summary>
/// <param name="Key">The snapshot key, <c>{Project}/{dir}/{Class}/{Method}[.{name}][.{hash}]</c>.</param>
/// <param name="Extension">The file extension without a dot.</param>
/// <param name="IsNew">No verified file yet.</param>
/// <param name="VerifiedPath">Repo-relative, or <see langword="null"/> for a new snapshot.</param>
/// <param name="ReceivedPath">Repo-relative.</param>
/// <param name="Hunks">Unified hunks as <see cref="LineDiff.Hunks"/> returns them, already masked and capped.</param>
/// <param name="HiddenLines">Diff lines left out by <see cref="ReportLimits.MaxDiffLines"/>.</param>
/// <param name="Images">The pictures of an image snapshot, already re-encoded and within the limits.</param>
/// <param name="Notes">What the page says about this snapshot besides its diff: a picture left out, a file too large.</param>
/// <param name="Details">Text shown as is under the paths, already masked: a site comparison's differences and the rules that would explain them.</param>
/// <param name="BeforeLabel">What the first side is called: <c>verified</c> for a snapshot, <c>baseline</c> for a site comparison.</param>
/// <param name="AfterLabel">What the second side is called: <c>received</c> for a snapshot, <c>target</c> for a site comparison.</param>
/// <param name="Command">What to run next. <see langword="null"/> is <c>snap accept {Key}</c>; an empty string says nothing.</param>
/// <param name="KindName">The kind badge, when the extension does not say it.</param>
/// <param name="Summary">One line above the differences, already masked: the version change a public API change asks for.</param>
/// <param name="Differences">What a format that understands the file says differs, one line each, already masked: <c>$.items[2].name   expected "a"   actual "b"</c>.</param>
internal sealed record ChangeEntry(
	string Key,
	string Extension,
	bool IsNew,
	string? VerifiedPath,
	string ReceivedPath,
	IReadOnlyList<IReadOnlyList<string>> Hunks,
	int HiddenLines,
	IReadOnlyList<ChangeImage> Images,
	IReadOnlyList<string> Notes,
	string? Details = null,
	string BeforeLabel = "verified",
	string AfterLabel = "received",
	string? Command = null,
	string? KindName = null,
	string? Summary = null,
	IReadOnlyList<string>? Differences = null
)
{
	/// <summary>The kind of snapshot, from its extension, for the page's filter and badge.</summary>
	public string Kind =>
		KindName ?? Extension switch
		{
			"png" => "image",
			"journey" or "aria" => "journey",
			"responses" => "http",
			"api" => "api",
			"inline" => "inline",
			_ => "text",
		};
}

/// <summary>Where a report came from, so a reviewer can tie the page to a run.</summary>
/// <param name="Commit">The commit the tests ran on, when known.</param>
/// <param name="RunUrl">The workflow run, when known and <c>https</c>.</param>
/// <param name="Version">The version of <c>snap</c> that wrote it.</param>
internal sealed record ReportProvenance(string? Commit, string? RunUrl, string Version);

/// <summary>Everything a report shows. It holds no secrets: text is masked and pictures re-encoded before they get here.</summary>
/// <param name="Entries">The snapshots that changed, at most <see cref="ReportLimits.MaxEntries"/>.</param>
/// <param name="OmittedKeys">The keys of those past the limit.</param>
/// <param name="Masked">How many values <see cref="SecretMask"/> masked.</param>
/// <param name="Warnings">Files that were skipped, with why.</param>
/// <param name="Provenance">Where the report came from.</param>
internal sealed record ChangeReport(
	IReadOnlyList<ChangeEntry> Entries,
	IReadOnlyList<string> OmittedKeys,
	int Masked,
	IReadOnlyList<string> Warnings,
	ReportProvenance Provenance
)
{
	/// <summary>True when nothing changed: there is nothing to publish then.</summary>
	public bool IsEmpty => Entries.Count == 0 && OmittedKeys.Count == 0;

	/// <summary>A SHA-256 over what the report shows, hex, so a page can be tied to the data it was rendered from.</summary>
	public string Digest()
	{
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

		void Add(string text)
		{
			var bytes = Encoding.UTF8.GetBytes(text);
			hash.AppendData(BitConverter.GetBytes(bytes.Length));
			hash.AppendData(bytes);
		}

		foreach (var entry in Entries)
		{
			Add(entry.Key);
			Add(entry.Extension);
			Add(entry.IsNew ? "new" : "changed");
			foreach (var line in entry.Hunks.SelectMany(h => h))
				Add(line);
			foreach (var image in entry.Images)
			{
				Add(image.Role);
				hash.AppendData(image.Png);
			}

			foreach (var note in entry.Notes)
				Add(note);
			Add(entry.Details ?? string.Empty);
			Add(entry.BeforeLabel);
			Add(entry.AfterLabel);
			Add(entry.Command ?? string.Empty);
			Add(entry.Kind);
			Add(entry.Summary ?? string.Empty);
			foreach (var difference in entry.Differences ?? [])
				Add(difference);
		}

		foreach (var key in OmittedKeys)
			Add(key);
		return Convert.ToHexStringLower(hash.GetHashAndReset());
	}
}
