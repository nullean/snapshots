using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Nullean.Snapshots.Reporting;

/// <summary>
/// Renders a <see cref="ChangeReport"/> as one self-contained HTML page: no network, no external file. Everything that came from
/// a snapshot is HTML-encoded and shown as text (a received <c>.html</c> snapshot is source here, never rendered), and a
/// Content-Security-Policy allows only this page's own style and script, which it names by hash, and <c>data:</c> pictures. The
/// page reads fine without its script; the filters and the views are CSS on radio buttons, and the script only adds the slider of swipe and onion skin.
/// </summary>
internal static class HtmlReport
{
	public static string Render(ChangeReport report)
	{
		var body = new StringBuilder();
		Header(body, report);
		var open = report.Entries.Count <= 10 ? report.Entries.Count : 3;
		for (var i = 0; i < report.Entries.Count; i++)
			Entry(body, report.Entries[i], i < open, report.Provenance.BlobUrl);
		Omitted(body, report);
		Footer(body, report);

		// The filters are CSS on radio buttons, so they work where the page's script does not run: the rules per option are made here.
		var style = Style + FilterStyle(report);
		var csp =
			$"default-src 'none'; img-src data:; style-src 'sha256-{Hash(style)}'; script-src 'sha256-{Hash(Script)}'; base-uri 'none'; form-action 'none'";
		var page = new StringBuilder();
		page.Append("<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n");
		page.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
		page.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"").Append(Encode(csp)).Append("\">\n");
		page.Append("<title>Snapshot changes</title>\n<style>").Append(style).Append("</style>\n</head>\n<body>\n");
		page.Append(body);
		page.Append("<script>").Append(Script).Append("</script>\n</body>\n</html>\n");
		return page.ToString();
	}

	/// <summary>The animated mark of the docs site, as an image: an inline <c>&lt;svg&gt;</c> with its own style would need the page's policy to allow it.</summary>
	private static string Logo()
	{
		using var stream = typeof(HtmlReport).Assembly.GetManifestResourceStream("Reporting.lockup.svg");
		if (stream is null)
			return string.Empty;
		using var memory = new MemoryStream();
		stream.CopyTo(memory);
		return "<img class=\"logo\" alt=\"snapshots\" width=\"184\" height=\"64\" src=\"data:image/svg+xml;base64," + Convert.ToBase64String(memory.ToArray()) +
			"\">\n";
	}

	private static void Header(StringBuilder html, ChangeReport report)
	{
		var added = report.Entries.Count(e => e.IsNew);
		var changed = report.Entries.Count - added;
		var total = report.Entries.Count + report.OmittedKeys.Count;
		if (report.Entries.Count > 1)
		{
			// The radio buttons come first so the rules can reach the header's labels and the entries as their later siblings.
			Radio(html, "state", "s-all", true);
			if (changed > 0)
				Radio(html, "state", "s-changed", false);
			if (added > 0)
				Radio(html, "state", "s-new", false);
			var filterKinds = FilterKinds(report);
			if (filterKinds.Count > 1)
			{
				Radio(html, "kind", "k-all", true);
				for (var i = 0; i < filterKinds.Count; i++)
					Radio(html, "kind", $"k-{i}", false);
			}
		}

		html.Append("<header>\n").Append(Logo()).Append("<h1>Snapshot changes</h1>\n<p class=\"summary\">");
		html.Append(total.ToString(CultureInfo.InvariantCulture)).Append(total == 1 ? " snapshot differs" : " snapshots differ");
		html.Append(": ").Append(changed.ToString(CultureInfo.InvariantCulture)).Append(" changed, ");
		html.Append(added.ToString(CultureInfo.InvariantCulture)).Append(" new");
		if (report.OmittedKeys.Count > 0)
			html.Append(", ").Append(report.OmittedKeys.Count.ToString(CultureInfo.InvariantCulture)).Append(" only listed");
		html.Append(".</p>\n<p class=\"hint\">Review and accept locally with <code>snap review</code>. Nothing here is accepted for you.</p>\n");

		if (report.Entries.Count > 1)
		{
			html.Append("<nav class=\"filters\" aria-label=\"Filter\">\n");
			Filter(html, "s-all", "All");
			if (changed > 0)
				Filter(html, "s-changed", "Changed");
			if (added > 0)
				Filter(html, "s-new", "New");
			var kinds = FilterKinds(report);
			if (kinds.Count > 1)
			{
				Filter(html, "k-all", "Any kind");
				for (var i = 0; i < kinds.Count; i++)
					Filter(html, $"k-{i}", kinds[i]);
			}

			html.Append("</nav>\n");
		}

		html.Append("</header>\n<main>\n");
	}

	private static void Radio(StringBuilder html, string group, string id, bool on, string css = "flt") =>
		html
			.Append("<input type=\"radio\" class=\"")
			.Append(css)
			.Append("\" name=\"")
			.Append(group)
			.Append("\" id=\"")
			.Append(id)
			.Append('"')
			.Append(on ? " checked" : string.Empty)
			.Append(">\n");

	private static void Filter(StringBuilder html, string id, string label) =>
		html.Append("<label for=\"").Append(id).Append("\">").Append(Encode(label)).Append("</label>\n");

	/// <summary>The kinds a filter is made for: plain words only, since the rule for each names it in a selector.</summary>
	private static List<string> FilterKinds(ChangeReport report) =>
		[
			.. report
				.Entries
				.Select(e => e.Kind)
				.Where(k => k.Length > 0 && k.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
				.Distinct(StringComparer.Ordinal)
				.Order(StringComparer.Ordinal)
		];

	/// <summary>
	/// The rules of the filters: a checked option marks its label and hides the entries that are not of its state or kind. Two groups hide
	/// independently, so the two together show what matches both.
	/// </summary>
	private static string FilterStyle(ChangeReport report)
	{
		if (report.Entries.Count < 2)
			return string.Empty;
		var css = new StringBuilder("\n");

		void Option(string id, string? hide)
		{
			css.Append('#').Append(id).Append(":checked~header label[for=").Append(id).Append("]{background:var(--fg);color:var(--bg)}");
			css.Append('#').Append(id).Append(":focus-visible~header label[for=").Append(id).Append("]{outline:2px solid var(--accent);outline-offset:2px}");
			if (hide is not null)
				css.Append('#').Append(id).Append(":checked~main .entry:not(").Append(hide).Append("){display:none}");
			css.Append('\n');
		}

		Option("s-all", null);
		Option("s-changed", "[data-state=changed]");
		Option("s-new", "[data-state=new]");
		Option("k-all", null);
		var kinds = FilterKinds(report);
		for (var i = 0; i < kinds.Count; i++)
			Option($"k-{i}", $"[data-kind=\"{kinds[i]}\"]");
		return css.ToString();
	}

	private static void Entry(StringBuilder html, ChangeEntry entry, bool open, string? blobUrl)
	{
		var state = entry.IsNew ? "new" : "changed";
		html.Append("<details class=\"entry\" data-state=\"").Append(state).Append("\" data-kind=\"").Append(Encode(entry.Kind)).Append('"');
		if (open)
			html.Append(" open");
		html.Append(">\n<summary><span class=\"badge ").Append(state).Append("\">").Append(state).Append("</span> ");
		html.Append("<span class=\"badge kind\">").Append(Encode(entry.Kind)).Append("</span> ");
		html.Append("<span class=\"key\">").Append(Encode(entry.Key)).Append("</span></summary>\n<div class=\"body\">\n");

		html.Append("<p class=\"paths\">");
		if (entry.SourcePath is { } source)
			html.Append("<span>file ").Append(PathLink(source, blobUrl)).Append("</span> ");
		html.Append(
			entry.VerifiedPath is { } verified
				? $"<span>{Encode(entry.BeforeLabel)} {PathLink(verified, blobUrl)}</span>"
				: $"<span>no {Encode(entry.BeforeLabel)} file yet</span>"
		);
		html.Append(" <span>").Append(Encode(entry.AfterLabel)).Append(" <code>").Append(Encode(entry.ReceivedPath)).Append("</code></span></p>\n");

		foreach (var note in entry.Notes)
			html.Append("<p class=\"note\">").Append(Encode(note)).Append("</p>\n");
		if (!string.IsNullOrEmpty(entry.Details))
			html.Append("<pre class=\"details\"><code>").Append(Encode(entry.Details)).Append("</code></pre>\n");
		if (!string.IsNullOrEmpty(entry.Summary))
		{
			// A change that breaks someone is the line a reviewer must not miss.
			var breaking = entry.Summary.Contains("breaking", StringComparison.OrdinalIgnoreCase);
			html.Append("<p class=\"verdict").Append(breaking ? " breaking" : string.Empty).Append("\">").Append(Encode(entry.Summary)).Append("</p>\n");
		}

		if (entry.Steps is { Count: > 0 })
			Steps(html, entry.Steps);
		if (entry.Differences is { Count: > 0 })
			Differences(html, entry.Differences);
		if (entry.Images.Count > 0)
			Images(html, entry);
		if (entry.Hunks.Count > 0)
			Diff(html, entry.Hunks, entry.HiddenLines);
		foreach (var section in entry.Sections ?? [])
		{
			html.Append("<h3 class=\"section\">").Append(Encode(section.Title)).Append("</h3>\n<pre class=\"details\"><code>");
			html.Append(Encode(string.Join('\n', section.Lines))).Append("</code></pre>\n");
		}

		if (entry.Command is not { Length: 0 })
			html
				.Append("<p class=\"accept\">")
				.Append(entry.Command is null ? "Accept" : "Next")
				.Append(": <code>")
				.Append(Encode(entry.Command ?? ("snap accept " + entry.Key)))
				.Append("</code></p>\n");
		html.Append("</div>\n</details>\n");
	}

	private static void Diff(StringBuilder html, IReadOnlyList<IReadOnlyList<string>> hunks, int hiddenLines)
	{
		// Both views are in the page once each; side by side is the default, and a pair of radio buttons switches without script.
		var id = "v" + html.Length.ToString(CultureInfo.InvariantCulture);
		html.Append("<div class=\"difview\">\n");
		Radio(html, id, id + "-s", true, "vw vs");
		Radio(html, id, id + "-u", false, "vw vu");
		html
			.Append("<div class=\"modes\"><label class=\"ls\" for=\"")
			.Append(id)
			.Append("-s\">Side by side</label><label class=\"lu\" for=\"")
			.Append(id)
			.Append("-u\">Unified</label></div>\n<pre class=\"diff unified\"><code>");
		foreach (var hunk in hunks)
		{
			Unified(html, hunk);
		}

		if (hiddenLines > 0)
			html
				.Append("<span class=\"l hunk\">")
				.Append(hiddenLines.ToString(CultureInfo.InvariantCulture))
				.Append(" more diff lines are not shown. Run snap diff locally.</span>");
		html.Append("</code></pre>\n");
		SideBySide(html, hunks);
		html.Append("</div>\n");
	}

	/// <summary>
	/// A repo-relative path as code, linked to the file on GitHub when the page knows where the repository is. Only a plain relative path is
	/// linked: no <c>..</c>, no drive or scheme, no backslash.
	/// </summary>
	private static string PathLink(string path, string? blobUrl, bool link = true)
	{
		var code = $"<code>{Encode(path)}</code>";
		// An inline snapshot is named file:line; the line is an anchor.
		var colon = path.LastIndexOf(':');
		var anchor = colon > 0 && int.TryParse(path.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var line)
			? "#L" + line.ToString(CultureInfo.InvariantCulture)
			: string.Empty;
		var file = anchor.Length > 0 ? path[..colon] : path;
		if (!link || blobUrl is null || !blobUrl.StartsWith("https://", StringComparison.Ordinal) || !IsPlainRelative(file))
			return code;
		var url = blobUrl.TrimEnd('/') + "/" + string.Join('/', file.Split('/').Select(Uri.EscapeDataString)) + anchor;
		return $"<a href=\"{Encode(url)}\" rel=\"noopener noreferrer\" target=\"_blank\">{code}</a>";
	}

	private static bool IsPlainRelative(string path) =>
		path.Length > 0 && path[0] != '/' && !path.Contains("..", StringComparison.Ordinal) && !path.Contains('\\') && !path.Contains(':') &&
			!path.Any(char.IsControl);

	/// <summary>
	/// The steps of a journey or <c>.http</c> file as a vertical line: unchanged ones are one line each, a changed one opens to what differs,
	/// and the step where the comparison failed says so.
	/// </summary>
	private static void Steps(StringBuilder html, IReadOnlyList<ChangeStep> steps)
	{
		var failed = steps.Count(x => x.Failed);
		var changed = steps.Count(x => x.State != "same");
		html
			.Append("<h3 class=\"section\">Steps <span class=\"count\">")
			.Append(steps.Count.ToString(CultureInfo.InvariantCulture))
			.Append(" steps, ")
			.Append(changed.ToString(CultureInfo.InvariantCulture))
			.Append(" differ")
			.Append(
				failed > 0
					? ", fails at " + string.Join(
						", ",
						steps.Select((x, i) => (x, i)).Where(t => t.x.Failed).Select(t => "#" + (t.i + 1).ToString(CultureInfo.InvariantCulture))
					)
					: string.Empty
			)
			.Append("</span></h3>\n<ol class=\"steps\">\n");
		for (var i = 0; i < steps.Count; i++)
		{
			var step = steps[i];
			html
				.Append("<li class=\"step ")
				.Append(step.State)
				.Append(step.Failed ? " failed" : string.Empty)
				.Append("\"><span class=\"dot\">")
				.Append(step.Failed ? "!" : (i + 1).ToString(CultureInfo.InvariantCulture))
				.Append("</span><div class=\"st\"><div class=\"head\"><span class=\"t\">")
				.Append(Encode(step.Title))
				.Append("</span> <span class=\"tag\">")
				.Append(
					(step.Failed ? "fails here" : string.Empty) + (step.Failed && step.State is "added" or "removed" ? ", " : string.Empty) +
						(step.State switch
						{
							"same" => "unchanged",
							"added" => "only in the target",
							"removed" => "only in the baseline",
							_ => step.Failed ? string.Empty : "differs",
						})
				)
				.Append("</span></div>\n");
			if (step.Differences.Count > 0)
				Differences(html, step.Differences);
			if (step.Hunks.Count > 0)
				Diff(html, step.Hunks, step.HiddenLines);
			html.Append("</div></li>\n");
		}

		html.Append("</ol>\n");
	}

	private static string LineKind(string line) => line switch
	{
		['@', '@', ..] => "hunk",
		['+', ..] => "add",
		['-', ..] => "del",
		_ => "ctx",
	};

	/// <summary>
	/// The same hunks as two columns: a run of removed lines sits beside the run of added lines that follows it, and an unchanged line is on
	/// both sides, so a changed line is read against what it replaced.
	/// </summary>
	private static void SideBySide(StringBuilder html, IReadOnlyList<IReadOnlyList<string>> hunks)
	{
		html.Append("<table class=\"diff sbs\"><tbody>\n");
		foreach (var hunk in hunks)
		{
			var removed = new List<string>();
			var added = new List<string>();

			void Flush()
			{
				for (var i = 0; i < Math.Max(removed.Count, added.Count); i++)
				{
					if (i < removed.Count && i < added.Count)
					{
						var (left, right) = WordDiff.Mark(removed[i], added[i]);
						Row(html, left, "del", right, "add", encoded: true);
					}
					else
						Row(html, i < removed.Count ? removed[i] : null, "del", i < added.Count ? added[i] : null, "add");
				}

				removed.Clear();
				added.Clear();
			}

			foreach (var line in hunk)
			{
				switch (LineKind(line))
				{
					case "hunk":
						Flush();
						html.Append("<tr><td class=\"hunk\" colspan=\"2\">").Append(Encode(line)).Append("</td></tr>\n");
						break;
					case "del":
						removed.Add(line[1..]);
						break;
					case "add":
						added.Add(line[1..]);
						break;
					default:
						Flush();
						var text = line.Length > 0 && line[0] == ' ' ? line[1..] : line;
						Row(html, text, "ctx", text, "ctx");
						break;
				}
			}

			Flush();
		}

		html.Append("</tbody></table>\n");
	}

	/// <summary>A hunk as lines; the removed run before an added run is paired line by line so each pair shows what changed inside it.</summary>
	private static void Unified(StringBuilder html, IReadOnlyList<string> hunk)
	{
		var removed = new List<string>();
		var added = new List<string>();

		void Line(string kind, string prefix, string markup) =>
			html.Append("<span class=\"l ").Append(kind).Append("\">").Append(prefix).Append(markup).Append("</span>");

		void Flush()
		{
			var paired = Math.Min(removed.Count, added.Count);
			var marked = new (string Removed, string Added)[paired];
			for (var i = 0; i < paired; i++)
				marked[i] = WordDiff.Mark(removed[i], added[i]);
			for (var i = 0; i < removed.Count; i++)
				Line("del", "-", i < paired ? marked[i].Removed : Encode(removed[i]));
			for (var i = 0; i < added.Count; i++)
				Line("add", "+", i < paired ? marked[i].Added : Encode(added[i]));
			removed.Clear();
			added.Clear();
		}

		foreach (var line in hunk)
		{
			switch (LineKind(line))
			{
				case "del":
					if (added.Count > 0)
						Flush();
					removed.Add(line[1..]);
					break;
				case "add":
					added.Add(line[1..]);
					break;
				default:
					Flush();
					Line(LineKind(line), string.Empty, Encode(line));
					break;
			}
		}

		Flush();
	}

	private static void Row(StringBuilder html, string? left, string leftKind, string? right, string rightKind, bool encoded = false)
	{
		html.Append("<tr>");
		foreach (var (text, kind) in new[] { (left, leftKind), (right, rightKind) })
			html
				.Append("<td class=\"")
				.Append(text is null ? "empty" : kind)
				.Append("\">")
				.Append(text is null ? string.Empty : encoded ? text : Encode(text))
				.Append("</td>");
		html.Append("</tr>\n");
	}

	/// <summary>The differences a format reported, as a table: where, then what. A line has the two parts apart by two spaces or more.</summary>
	private static void Differences(StringBuilder html, IReadOnlyList<string> lines)
	{
		html.Append("<table class=\"tree\"><thead><tr><th>Where</th><th>What changed</th></tr></thead><tbody>\n");
		foreach (var line in lines)
		{
			var at = line.IndexOf("  ", StringComparison.Ordinal);
			var (where, what) = at > 0 ? (line[..at], line[at..].TrimStart()) : (line, string.Empty);
			html.Append("<tr><td><code>").Append(Encode(where)).Append("</code></td><td>").Append(Encode(what)).Append("</td></tr>\n");
		}

		html.Append("</tbody></table>\n");
	}

	/// <summary>
	/// Each picture is in the page once: the modes are CSS on the checked radio button before them, so side by side, swipe and onion skin
	/// do not triple the size.
	/// </summary>
	private static void Images(StringBuilder html, ChangeEntry entry)
	{
		var roles = entry.Images.Select(i => i.Role).ToHashSet(StringComparer.Ordinal);
		var mode = roles.Contains("zoom") ? "zoom" : roles.Contains("diff") ? "diff" : "side";
		var both = roles.Contains("verified") && roles.Contains("received");
		var modes = new List<(string Mode, string Label)> { ("side", "Side by side") };
		if (roles.Contains("diff"))
			modes.Add(("diff", "Diff"));
		if (roles.Contains("zoom"))
			modes.Add(("zoom", "Zoom"));
		if (both)
		{
			modes.Add(("swipe", "Swipe"));
			modes.Add(("onion", "Onion skin"));
		}

		// The mode is a radio button, so it can be switched where the page's script does not run; the script only adds the slider.
		var id = "m" + html.Length.ToString(CultureInfo.InvariantCulture);
		html.Append("<div class=\"imgbox\">\n");
		if (modes.Count > 1)
		{
			foreach (var (m, _) in modes)
				Radio(html, id, $"{id}-{m}", m == mode, $"vw m-{m}");
			html.Append("<div class=\"modes\">");
			foreach (var (m, label) in modes)
				html.Append("<label class=\"l-").Append(m).Append("\" for=\"").Append(id).Append('-').Append(m).Append("\">").Append(label).Append("</label>");
			html.Append("</div>\n");
		}
		else
			Radio(html, id, $"{id}-side", true, "vw m-side");

		html.Append("<div class=\"imgs\" data-both=\"").Append(both ? "1" : "0").Append("\">\n");
		foreach (var role in new[] { "verified", "received", "diff", "zoom" })
		{
			if (entry.Images.FirstOrDefault(i => i.Role == role) is not { } image)
				continue;
			html
				.Append("<figure data-role=\"")
				.Append(role)
				.Append("\"><img alt=\"")
				.Append(Encode($"{Caption(entry, role)}: {entry.Key}"))
				.Append("\" src=\"data:image/png;base64,")
				.Append(Convert.ToBase64String(image.Png))
				.Append("\"><figcaption>")
				.Append(Encode(Caption(entry, role)))
				.Append("</figcaption></figure>\n");
		}

		html.Append("</div>\n</div>\n");
	}

	/// <summary>What a picture is called on the page: the entry's own names for its two sides, the role for the rest.</summary>
	private static string Caption(ChangeEntry entry, string role) => role switch
	{
		"verified" => entry.BeforeLabel,
		"received" => entry.AfterLabel,
		_ => role,
	};

	private static void Omitted(StringBuilder html, ChangeReport report)
	{
		if (report.OmittedKeys.Count > 0)
		{
			html
				.Append("<section class=\"omitted\"><h2>")
				.Append(report.OmittedKeys.Count.ToString(CultureInfo.InvariantCulture))
				.Append(" more, not shown</h2>\n<p>Past the limit of ")
				.Append(ReportLimits.MaxEntries.ToString(CultureInfo.InvariantCulture))
				.Append(". Review them with <code>snap review</code>.</p>\n<ul>");
			foreach (var key in report.OmittedKeys)
				html.Append("<li><code>").Append(Encode(key)).Append("</code></li>");
			html.Append("</ul></section>\n");
		}

		if (report.Warnings.Count > 0)
		{
			html.Append("<section class=\"omitted\"><h2>Skipped</h2>\n<ul>");
			foreach (var warning in report.Warnings)
				html.Append("<li>").Append(Encode(warning)).Append("</li>");
			html.Append("</ul></section>\n");
		}
	}

	private static void Footer(StringBuilder html, ChangeReport report)
	{
		html.Append("</main>\n<footer>\n<p>");
		html.Append("Written by <code>snap ").Append(Encode(report.Provenance.Version)).Append("</code>");
		if (report.Provenance.Commit is { Length: > 0 } commit)
			html.Append(" for commit <code>").Append(Encode(commit.Length > 12 ? commit[..12] : commit)).Append("</code>");
		if (report.Provenance.RunUrl is { } url && url.StartsWith("https://", StringComparison.Ordinal))
			html.Append(" in <a href=\"").Append(Encode(url)).Append("\" rel=\"noreferrer noopener\">this workflow run</a>");
		html.Append(".</p>\n");
		if (report.Masked > 0)
			html
				.Append("<p>")
				.Append(report.Masked.ToString(CultureInfo.InvariantCulture))
				.Append(report.Masked == 1 ? " value was" : " values were")
				.Append(" masked as ")
				.Append(Encode(SecretMask.Replacement))
				.Append(" because they looked like credentials.</p>\n");
		html.Append("<p class=\"digest\">Report data SHA-256 <code>").Append(report.Digest()).Append("</code></p>\n</footer>\n");
	}

	private static string Encode(string text) => WebUtility.HtmlEncode(text);

	private static string Hash(string text) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

	// The style and script are named in the CSP by the hash of exactly these strings, so they are rendered unchanged.
	private const string Style =
		"""

		/* The palette of snapshots.nullean.net: dark with a frost and a lime accent. Light only with data-theme=light. */
		:root{color-scheme:dark;--bg:#08090b;--fg:#e9ecf1;--muted:#98a1ae;--line:rgba(159,201,234,.16);--panel:#0d1013;--add:#282d1e;--addfg:#c6dd7a;--del:#2d1618;--delfg:#ffa198;--hunk:#222a31;--hunkfg:#9fc9ea;--new:#c6dd7a;--chg:#9fc9ea;--accent:#9fc9ea}
		:root[data-theme=light]{color-scheme:light;--bg:#fff;--fg:#1f2328;--muted:#59636e;--line:#d1d9e0;--panel:#f6f8fa;--add:#dafbe1;--addfg:#116329;--del:#ffebe9;--delfg:#82071e;--hunk:#ddf4ff;--hunkfg:#0550ae;--new:#1a7f37;--chg:#9a6700;--accent:#0550ae}
		*{box-sizing:border-box}
		body{margin:0;padding:0 16px 48px;background:var(--bg);color:var(--fg);font:14px/1.6 "JetBrains Mono",ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;-webkit-font-smoothing:antialiased}
		body{background-image:radial-gradient(at 10% 0,rgba(159,201,234,.13) 0,transparent 50%),radial-gradient(at 92% 0,rgba(198,221,122,.09) 0,transparent 46%);background-repeat:no-repeat;background-attachment:fixed}
		header,main,footer{max-width:1100px;margin:0 auto}
		h1{font-family:"Space Grotesk",system-ui,-apple-system,"Segoe UI",sans-serif;font-size:26px;letter-spacing:-.02em;margin:28px 0 4px}.logo{float:right;margin:12px 0 0 16px}header::after{content:"";display:block;clear:both}h2{font-size:16px}
		.summary{margin:0;font-size:15px}.hint{margin:4px 0 12px;color:var(--muted)}
		code{font:12px ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;background:var(--panel);padding:1px 5px;border-radius:4px;overflow-wrap:anywhere}
		.filters{display:flex;flex-wrap:wrap;gap:6px;margin:0 0 16px}
		.filters label{font:inherit;padding:3px 10px;border:1px solid var(--line);border-radius:999px;background:var(--bg);color:var(--fg);cursor:pointer;user-select:none}
		.entry{border:1px solid var(--line);border-radius:8px;margin:0 0 12px;background:var(--bg)}
		.entry[hidden]{display:none}
		.entry>summary{cursor:pointer;padding:10px 12px;display:flex;flex-wrap:wrap;gap:8px;align-items:center}
		.entry[open]>summary{border-bottom:1px solid var(--line);background:var(--panel);border-radius:8px 8px 0 0}
		.key{font:12px ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;overflow-wrap:anywhere}
		.badge{font-size:11px;font-weight:600;text-transform:uppercase;letter-spacing:.04em;padding:1px 7px;border-radius:999px;border:1px solid var(--line)}
		.badge.new{color:var(--new);border-color:var(--new)}.badge.changed{color:var(--chg);border-color:var(--chg)}.badge.kind{color:var(--muted)}
		.body{padding:8px 12px 12px}
		.paths{display:flex;flex-wrap:wrap;gap:4px 16px;color:var(--muted);margin:4px 0 8px}
		.note{padding:6px 10px;border-left:3px solid var(--chg);background:var(--panel);margin:8px 0}
		.accept{color:var(--muted);margin:10px 0 0}
		.verdict{margin:8px 0;padding:6px 10px;border:1px solid var(--line);border-radius:6px;font-weight:600}
		.verdict.breaking{border-color:var(--delfg);color:var(--delfg)}
		.tree{border-collapse:collapse;margin:8px 0;font-size:13px;width:100%}
		.tree th,.tree td{border:1px solid var(--line);padding:3px 8px;text-align:left;vertical-align:top}
		.tree td:last-child{white-space:pre-wrap;word-break:break-word}
		.difview>.vs:checked~.unified,.difview>.vu:checked~.sbs{display:none}
		.section{font-size:12px;letter-spacing:.06em;text-transform:uppercase;color:var(--muted);margin:16px 0 4px;font-weight:500}
		.section .count{text-transform:none;letter-spacing:0;color:var(--muted);margin-left:8px}
		.paths a{color:var(--accent);text-decoration:none}.paths a:hover{text-decoration:underline}
		.steps{list-style:none;margin:8px 0;padding:0;border-left:2px solid var(--line);margin-left:12px}
		.step{position:relative;padding:4px 0 4px 22px}
		.step .dot{position:absolute;left:-13px;top:5px;width:24px;height:24px;border-radius:50%;background:var(--panel);border:2px solid var(--line);display:grid;place-items:center;font-size:11px;color:var(--muted)}
		.step.changed .dot,.step.added .dot,.step.removed .dot{border-color:var(--chg);color:var(--chg)}
		.step.failed .dot{border-color:var(--delfg);background:var(--del);color:var(--delfg);font-weight:700}
		.step .head{display:flex;gap:10px;align-items:baseline;flex-wrap:wrap;min-height:24px}
		.step .t{font-weight:500}.step.same .t{color:var(--muted);font-weight:400}
		.step .tag{font-size:11px;color:var(--muted);border:1px solid var(--line);border-radius:999px;padding:0 8px}
		.step.failed .tag{color:var(--delfg);border-color:var(--delfg)}
		.step .st{min-width:0}
		.sbs{border-collapse:collapse;width:100%;table-layout:fixed;font:12px ui-monospace,monospace;margin:8px 0}
		.sbs td{width:50%;padding:0 6px;vertical-align:top;white-space:pre-wrap;word-break:break-all;border:1px solid var(--line)}
		.sbs td.del{background:var(--del);color:var(--delfg)}
		.sbs td.add{background:var(--add);color:var(--addfg)}
		.diff mark{color:inherit;border-radius:2px;padding:0 1px}
		.l.del mark,.sbs td.del mark{background:rgba(255,161,152,.32)}
		.l.add mark,.sbs td.add mark{background:rgba(198,221,122,.32)}
		:root[data-theme=light] .l.del mark,:root[data-theme=light] .sbs td.del mark{background:rgba(255,129,130,.4)}
		:root[data-theme=light] .l.add mark,:root[data-theme=light] .sbs td.add mark{background:rgba(74,194,107,.4)}
		.sbs td.empty{background:var(--bg)}
		.sbs td.hunk{color:var(--muted)}
		.details{margin:8px 0;border:1px solid var(--line);border-radius:6px;overflow:auto;max-height:50vh;background:var(--bg)}
		.details code{display:block;background:none;padding:8px 10px;font-size:12px;white-space:pre-wrap}
		.diff{margin:8px 0;border:1px solid var(--line);border-radius:6px;overflow:auto;max-height:70vh;background:var(--bg)}
		.diff code{display:block;background:none;padding:0;font-size:12px;min-width:max-content}
		.l{display:block;white-space:pre;padding:0 10px}
		.l.add{background:var(--add);color:var(--addfg)}.l.del{background:var(--del);color:var(--delfg)}.l.hunk{background:var(--hunk);color:var(--hunkfg)}
		.imgs{margin:8px 0}
		.imgs figure{margin:0 0 8px}
		.imgs img{display:block;max-width:100%;height:auto;border:1px solid var(--line);background:repeating-conic-gradient(var(--panel) 0 25%,var(--bg) 0 50%) 0 0/16px 16px}
		.imgs figcaption{color:var(--muted);font-size:12px;margin-top:2px}
		.vw{position:absolute;opacity:0;width:0;height:0;margin:0}
		.imgbox>.m-side:checked~.imgs{display:grid;grid-template-columns:repeat(auto-fit,minmax(260px,1fr));gap:12px}
		.imgbox>.m-side:checked~.imgs figure[data-role=diff],.imgbox>.m-side:checked~.imgs figure[data-role=zoom]{display:none}
		.imgbox>.m-diff:checked~.imgs figure:not([data-role=diff]),.imgbox>.m-zoom:checked~.imgs figure:not([data-role=zoom]){display:none}
		.imgbox>.m-swipe:checked~.imgs,.imgbox>.m-onion:checked~.imgs{position:relative;display:grid;width:fit-content;max-width:100%}
		.imgbox>.m-swipe:checked~.imgs figure[data-role=diff],.imgbox>.m-swipe:checked~.imgs figure[data-role=zoom],.imgbox>.m-onion:checked~.imgs figure[data-role=diff],.imgbox>.m-onion:checked~.imgs figure[data-role=zoom]{display:none}
		.imgbox>.m-swipe:checked~.imgs figure[data-role],.imgbox>.m-onion:checked~.imgs figure[data-role]{grid-area:1/1;margin:0}
		.imgbox>.m-swipe:checked~.imgs figcaption,.imgbox>.m-onion:checked~.imgs figcaption{display:none}
		.imgbox>.m-swipe:checked~.imgs figure[data-role=received]{clip-path:inset(0 50% 0 0)}
		.imgbox>.m-onion:checked~.imgs figure[data-role=received]{opacity:.5}
		.modes{display:flex;flex-wrap:wrap;gap:6px;align-items:center;margin:8px 0 0}
		.modes label{font:inherit;font-size:12px;padding:2px 9px;border:1px solid var(--line);border-radius:6px;background:var(--bg);color:var(--fg);cursor:pointer;user-select:none}
		.imgbox>.m-side:checked~.modes .l-side,.imgbox>.m-diff:checked~.modes .l-diff,.imgbox>.m-zoom:checked~.modes .l-zoom,.imgbox>.m-swipe:checked~.modes .l-swipe,.imgbox>.m-onion:checked~.modes .l-onion,.difview>.vs:checked~.modes .ls,.difview>.vu:checked~.modes .lu{background:var(--fg);color:var(--bg)}
		.imgbox>.m-side:focus-visible~.modes .l-side,.imgbox>.m-diff:focus-visible~.modes .l-diff,.imgbox>.m-zoom:focus-visible~.modes .l-zoom,.imgbox>.m-swipe:focus-visible~.modes .l-swipe,.imgbox>.m-onion:focus-visible~.modes .l-onion,.difview>.vs:focus-visible~.modes .ls,.difview>.vu:focus-visible~.modes .lu{outline:2px solid var(--accent);outline-offset:2px}
		.modes input{flex:1;min-width:140px;max-width:320px}
		.omitted{border:1px dashed var(--line);border-radius:8px;padding:4px 12px;margin:16px 0}
		footer{margin-top:32px;color:var(--muted);font-size:12px}footer p{margin:4px 0}
		.digest code{font-size:11px}
		""";

	private const string Script =
		"""

		(function(){
		[].forEach.call(document.querySelectorAll('.imgbox'),function(box){
		var swipe=box.querySelector('.m-swipe'),onion=box.querySelector('.m-onion');
		var received=box.querySelector('figure[data-role=received]');
		var bar=box.querySelector('.modes');
		if(!swipe||!onion||!received||!bar)return;
		var slider=document.createElement('input');slider.type='range';slider.min='0';slider.max='100';slider.value='50';slider.hidden=true;
		slider.setAttribute('aria-label','Position');
		function sync(){
		var swiping=swipe.checked,fading=onion.checked;
		slider.hidden=!(swiping||fading);
		received.style.clipPath=swiping?'inset(0 '+(100-slider.value)+'% 0 0)':'';
		received.style.opacity=fading?String(slider.value/100):'';}
		[].forEach.call(box.querySelectorAll('input[type=radio]'),function(r){r.addEventListener('change',sync);});
		slider.addEventListener('input',sync);
		bar.appendChild(slider);sync();});
		})();
		""";
}
