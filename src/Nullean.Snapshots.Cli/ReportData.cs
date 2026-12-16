using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Cli;

/// <summary>What a data file says about the pull request it was made for. The publisher checks it against the event it runs for and never believes it.</summary>
internal sealed record ReportClaim(int? Number, string? HeadSha);

/// <summary>
/// A <see cref="ChangeReport"/> as data: what a job for a fork's pull request uploads, and a trusted job reads, validates and renders again
/// (<c>snap report-publish</c>). The fork's job cannot write to the pull request, and the trusted job must not run the fork's code, so the
/// hand-over is data and never HTML: escaping, the content policy, masking and the limits are applied by the code of the trusted job.
/// </summary>
internal static partial class ReportData
{
	public const int Version = 1;

	/// <summary>A data file larger than this is refused unread: the pictures are capped at 6 MiB and base64 adds a third.</summary>
	public const long MaxBytes = 24 * 1024 * 1024;

	private const int MaxLineChars = 4_000;
	private const int MaxTextChars = 20_000;
	private const int MaxNotes = 20;
	private const int MaxWarnings = 50;
	private const int MaxCommandChars = 500;
	private const int MaxSteps = 500;

	[GeneratedRegex("^[a-z0-9]{1,16}$", RegexOptions.CultureInvariant)]
	private static partial Regex Extension();

	[GeneratedRegex("^[a-z][a-z-]{0,15}$", RegexOptions.CultureInvariant)]
	private static partial Regex Word();

	private static readonly string[] Roles = ["verified", "received", "diff", "zoom"];

	public static string Write(ChangeReport report, ReportClaim claim)
	{
		using var stream = new MemoryStream();
		using (var w = new Utf8JsonWriter(stream))
		{
			w.WriteStartObject();
			w.WriteNumber("version", Version);
			w.WriteStartObject("pullRequest");
			if (claim.Number is { } number)
				w.WriteNumber("number", number);
			if (claim.HeadSha is { } sha)
				w.WriteString("headSha", sha);
			w.WriteEndObject();
			w.WriteStartArray("entries");
			foreach (var entry in report.Entries)
				Write(w, entry);
			w.WriteEndArray();
			w.WriteStartArray("omitted");
			foreach (var key in report.OmittedKeys)
				w.WriteStringValue(key);
			w.WriteEndArray();
			w.WriteStartArray("warnings");
			foreach (var warning in report.Warnings)
				w.WriteStringValue(warning);
			w.WriteEndArray();
			w.WriteNumber("masked", report.Masked);
			w.WriteEndObject();
		}

		return Encoding.UTF8.GetString(stream.ToArray());
	}

	private static void Write(Utf8JsonWriter w, ChangeEntry e)
	{
		w.WriteStartObject();
		w.WriteString("key", e.Key);
		w.WriteString("extension", e.Extension);
		w.WriteBoolean("isNew", e.IsNew);
		if (e.VerifiedPath is not null)
			w.WriteString("verifiedPath", e.VerifiedPath);
		w.WriteString("receivedPath", e.ReceivedPath);
		w.WriteStartArray("hunks");
		foreach (var hunk in e.Hunks)
		{
			w.WriteStartArray();
			foreach (var line in hunk)
				w.WriteStringValue(line);
			w.WriteEndArray();
		}

		w.WriteEndArray();
		w.WriteNumber("hiddenLines", e.HiddenLines);
		w.WriteStartArray("images");
		foreach (var image in e.Images)
		{
			w.WriteStartObject();
			w.WriteString("role", image.Role);
			w.WriteBase64String("png", image.Png);
			w.WriteEndObject();
		}

		w.WriteEndArray();
		w.WriteStartArray("notes");
		foreach (var note in e.Notes)
			w.WriteStringValue(note);
		w.WriteEndArray();
		if (e.Details is not null)
			w.WriteString("details", e.Details);
		w.WriteString("beforeLabel", e.BeforeLabel);
		w.WriteString("afterLabel", e.AfterLabel);
		if (e.Command is not null)
			w.WriteString("command", e.Command);
		if (e.KindName is not null)
			w.WriteString("kindName", e.KindName);
		if (e.Summary is not null)
			w.WriteString("summary", e.Summary);
		if (e.Differences is { Count: > 0 })
		{
			w.WriteStartArray("differences");
			foreach (var line in e.Differences)
				w.WriteStringValue(line);
			w.WriteEndArray();
		}

		if (e.SourcePath is not null)
			w.WriteString("sourcePath", e.SourcePath);
		if (e.Steps is { Count: > 0 })
		{
			w.WriteStartArray("steps");
			foreach (var step in e.Steps)
			{
				w.WriteStartObject();
				w.WriteString("title", step.Title);
				w.WriteString("state", step.State);
				w.WriteBoolean("failed", step.Failed);
				w.WriteNumber("hiddenLines", step.HiddenLines);
				WriteHunks(w, step.Hunks);
				w.WriteStartArray("differences");
				foreach (var line in step.Differences)
					w.WriteStringValue(line);
				w.WriteEndArray();
				w.WriteEndObject();
			}

			w.WriteEndArray();
		}

		if (e.Sections is { Count: > 0 })
		{
			w.WriteStartArray("sections");
			foreach (var section in e.Sections)
			{
				w.WriteStartObject();
				w.WriteString("title", section.Title);
				w.WriteStartArray("lines");
				foreach (var line in section.Lines)
					w.WriteStringValue(line);
				w.WriteEndArray();
				w.WriteEndObject();
			}

			w.WriteEndArray();
		}

		w.WriteEndObject();
	}

	private static void WriteHunks(Utf8JsonWriter w, IReadOnlyList<IReadOnlyList<string>> hunks)
	{
		w.WriteStartArray("hunks");
		foreach (var hunk in hunks)
		{
			w.WriteStartArray();
			foreach (var line in hunk)
				w.WriteStringValue(line);
			w.WriteEndArray();
		}

		w.WriteEndArray();
	}

	/// <summary>
	/// Reads a data file and builds the report from it, as if the trusted job had made it: text is masked again by <paramref name="mask"/>,
	/// every picture is decoded and encoded again within the limits of <see cref="ReportLimits"/>, and shapes, lengths and counts are
	/// checked. Returns <see langword="null"/> and says why in <paramref name="problem"/> when the file is not one it will render. The
	/// provenance is the publisher's own: nothing the file says about where it came from is used.
	/// </summary>
	public static ChangeReport? Read(string json, SecretMask mask, ReportProvenance provenance, out ReportClaim claim, out string problem)
	{
		claim = new ReportClaim(null, null);
		problem = string.Empty;
		try
		{
			using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version) || version.GetInt32() != Version)
			{
				problem = $"it is not report data of version {Version}";
				return null;
			}

			if (root.TryGetProperty("pullRequest", out var pull) && pull.ValueKind == JsonValueKind.Object)
			{
				claim = new ReportClaim(
					pull.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : null,
					pull.TryGetProperty("headSha", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null
				);
			}

			var pictures = new ReportPictures();
			var entries = new List<ChangeEntry>();
			var warnings = new List<string>();
			var entriesJson = root.GetProperty("entries");
			if (entriesJson.GetArrayLength() > ReportLimits.MaxEntries)
			{
				problem = $"it has more than {ReportLimits.MaxEntries} entries";
				return null;
			}

			foreach (var element in entriesJson.EnumerateArray())
			{
				if (!Entry(element, mask, pictures, out var entry, out problem))
					return null;
				entries.Add(entry!);
			}

			var omitted = Strings(root, "omitted", ReportLimits.MaxEntries, 500, mask);
			foreach (var warning in Strings(root, "warnings", MaxWarnings, 1000, mask))
				warnings.Add(warning);
			if (entries.Count == 0 && omitted.Count == 0)
			{
				problem = "it holds no differences";
				return null;
			}

			// The count says how many values the fork's job masked, plus any this job masked again.
			var masked = Math.Clamp(root.TryGetProperty("masked", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt32() : 0, 0, 1_000_000);
			return new ChangeReport(entries, omitted, masked + mask.Count, warnings, provenance);
		}
		catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
		{
			problem = $"it could not be read ({e.GetType().Name})";
			return null;
		}
	}

	private static bool Entry(JsonElement e, SecretMask mask, ReportPictures budget, out ChangeEntry? entry, out string problem)
	{
		entry = null;
		problem = string.Empty;
		var extension = Required(e, "extension", 16);
		var before = Optional(e, "beforeLabel", 32) ?? "verified";
		var after = Optional(e, "afterLabel", 32) ?? "received";
		var kind = Optional(e, "kindName", 16);
		if (!Extension().IsMatch(extension) || !Word().IsMatch(before) || !Word().IsMatch(after) || (kind is not null && !Word().IsMatch(kind)))
		{
			problem = "an entry has an extension, label or kind that is not a plain word";
			return false;
		}

		var hunks = new List<IReadOnlyList<string>>();
		var budgetLines = ReportLimits.MaxDiffLines;
		var hidden = Math.Clamp(e.TryGetProperty("hiddenLines", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetInt32() : 0, 0, int.MaxValue / 2);
		foreach (var hunk in e.GetProperty("hunks").EnumerateArray())
		{
			var lines = new List<string>();
			foreach (var line in hunk.EnumerateArray())
			{
				if (budgetLines-- <= 0)
				{
					hidden++;
					continue;
				}

				lines.Add(mask.Apply(Cut(line.GetString() ?? string.Empty, MaxLineChars)));
			}

			if (lines.Count > 0)
				hunks.Add(lines);
		}

		var notes = new List<string>(Strings(e, "notes", MaxNotes, 1000, mask));
		var pictures = new List<ChangeImage>();
		foreach (var image in e.GetProperty("images").EnumerateArray())
		{
			var role = image.GetProperty("role").GetString() ?? string.Empty;
			if (!Roles.Contains(role, StringComparer.Ordinal))
			{
				problem = "a picture has a role that is not verified, received, diff or zoom";
				return false;
			}

			var bytes = image.GetProperty("png").GetBytesFromBase64();
			budget.Add(role, bytes, pictures, notes);
		}

		var command = Optional(e, "command", MaxCommandChars);
		var source = Optional(e, "sourcePath", 1000);
		var differences = Strings(e, "differences", ReportLimits.MaxDiffLines, MaxLineChars, mask);
		var sections = new List<ChangeSection>();
		if (e.TryGetProperty("sections", out var sectionsJson) && sectionsJson.ValueKind == JsonValueKind.Array)
		{
			foreach (var section in sectionsJson.EnumerateArray().Take(MaxNotes))
				sections.Add(
					new ChangeSection(mask.Apply(Required(section, "title", 200)), Strings(section, "lines", ReportLimits.MaxDiffLines, MaxLineChars, mask))
				);
		}

		var steps = new List<ChangeStep>();
		if (e.TryGetProperty("steps", out var stepsJson) && stepsJson.ValueKind == JsonValueKind.Array)
		{
			if (stepsJson.GetArrayLength() > MaxSteps)
			{
				problem = $"an entry has more than {MaxSteps} steps";
				return false;
			}

			var stepLines = ReportLimits.MaxDiffLines;
			foreach (var step in stepsJson.EnumerateArray())
			{
				var state = Required(step, "state", 16);
				if (state is not ("same" or "changed" or "added" or "removed"))
				{
					problem = "a step has a state that is not same, changed, added or removed";
					return false;
				}

				var stepHunks = new List<IReadOnlyList<string>>();
				var stepHidden = Math.Clamp(
					step.TryGetProperty("hiddenLines", out var sh) && sh.ValueKind == JsonValueKind.Number ? sh.GetInt32() : 0,
					0,
					int.MaxValue / 2
				);
				foreach (var hunk in step.GetProperty("hunks").EnumerateArray())
				{
					var lines = new List<string>();
					foreach (var line in hunk.EnumerateArray())
					{
						if (stepLines-- <= 0)
						{
							stepHidden++;
							continue;
						}

						lines.Add(mask.Apply(Cut(line.GetString() ?? string.Empty, MaxLineChars)));
					}

					if (lines.Count > 0)
						stepHunks.Add(lines);
				}

				steps.Add(
					new ChangeStep(
						mask.Apply(Required(step, "title", 500)),
						state,
						step.TryGetProperty("failed", out var f) && f.ValueKind == JsonValueKind.True,
						stepHunks,
						stepHidden,
						Strings(step, "differences", ReportLimits.MaxDiffLines, MaxLineChars, mask)
					)
				);
			}
		}

		entry = new ChangeEntry(
			mask.Apply(Required(e, "key", 500)),
			extension,
			e.TryGetProperty("isNew", out var isNew) && isNew.ValueKind == JsonValueKind.True,
			Optional(e, "verifiedPath", 1000) is { } v ? mask.Apply(v) : null,
			mask.Apply(Required(e, "receivedPath", 1000)),
			hunks,
			hidden,
			pictures,
			notes,
			Optional(e, "details", MaxTextChars) is { } d ? mask.Apply(d) : null,
			before,
			after,
			command is null ? null : mask.Apply(command),
			kind,
			Optional(e, "summary", 1000) is { } sm ? mask.Apply(sm) : null,
			differences.Count == 0 ? null : differences,
			source is null ? null : mask.Apply(source),
			steps.Count == 0 ? null : steps,
			sections.Count == 0 ? null : sections
		);
		return true;
	}

	private static string Required(JsonElement e, string name, int max) => Cut(e.GetProperty(name).GetString() ?? string.Empty, max);

	private static string? Optional(JsonElement e, string name, int max) =>
		e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? Cut(value.GetString() ?? string.Empty, max) : null;

	private static List<string> Strings(JsonElement e, string name, int maxCount, int maxChars, SecretMask mask)
	{
		var list = new List<string>();
		if (!e.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
			return list;
		foreach (var item in array.EnumerateArray().Take(maxCount))
			list.Add(mask.Apply(Cut(item.GetString() ?? string.Empty, maxChars)));
		return list;
	}

	private static string Cut(string text, int max) => text.Length > max ? text[..max] : text;
}
