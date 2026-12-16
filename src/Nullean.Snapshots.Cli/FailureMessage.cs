using System.Text.RegularExpressions;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// The message of a failed site comparison, cut into what a page can lay out: the file, the summary, the differences, and the blocks of
/// rules. The message is the console's, a wall of text with a few headings; a line this does not know is not lost, the page then shows
/// the whole text (<see cref="IsStructured"/> is <see langword="false"/>).
/// </summary>
internal sealed partial record FailureMessage(
	string? Source,
	string? Summary,
	IReadOnlyList<string> Differences,
	IReadOnlyList<ChangeSection> Sections,
	bool IsStructured
)
{
	[GeneratedRegex(@"^(?:\w+) differs between baseline and target: (?<file>.+)$", RegexOptions.CultureInvariant)]
	private static partial Regex Header();

	[GeneratedRegex(@"^(?<n>\d+) unexplained difference\(s\)", RegexOptions.CultureInvariant)]
	private static partial Regex Unexplained();

	[GeneratedRegex(@"^\d+ rule\(s\) matched nothing", RegexOptions.CultureInvariant)]
	private static partial Regex Stale();

	[GeneratedRegex(@"^\$\[(?<i>\d+)\]", RegexOptions.CultureInvariant)]
	private static partial Regex StepPath();

	public static FailureMessage Parse(string text)
	{
		string? source = null;
		string? summary = null;
		var differences = new List<string>();
		var sections = new List<ChangeSection>();
		var lines = text.Split('\n');
		var i = 0;
		while (i < lines.Length)
		{
			var line = lines[i];
			if (Header().Match(line) is { Success: true } header)
				source = header.Groups["file"].Value.Trim();
			else if (Unexplained().Match(line) is { Success: true } unexplained)
			{
				summary = $"{unexplained.Groups["n"].Value} difference(s) no rule explains";
				// The differences run until the next heading of the message.
				while (i + 1 < lines.Length && lines[i + 1].Length > 0 && !IsHeading(lines[i + 1]))
					differences.Add(lines[++i].TrimEnd());
			}
			else if (line.StartsWith("Rules that would explain", StringComparison.Ordinal))
				sections.Add(new ChangeSection("Rules that would explain them", Indented(lines, ref i, 2)));
			else if (Stale().IsMatch(line))
				sections.Add(new ChangeSection(line.TrimEnd(':'), Indented(lines, ref i, 2)));
			i++;
		}

		return new FailureMessage(source, summary, differences, sections, summary is not null || differences.Count > 0);
	}

	private static bool IsHeading(string line) =>
		line.StartsWith("Rules that would", StringComparison.Ordinal) || Stale().IsMatch(line) || line.StartsWith(
			"Baseline:",
			StringComparison.Ordinal
		) || line.StartsWith("Target:", StringComparison.Ordinal) || line.StartsWith("Rules:", StringComparison.Ordinal);

	/// <summary>The indented lines under a heading, with the indent removed, and <paramref name="i"/> left on the last of them.</summary>
	private static List<string> Indented(string[] lines, ref int i, int indent)
	{
		var block = new List<string>();
		while (i + 1 < lines.Length && lines[i + 1].StartsWith(new string(' ', indent), StringComparison.Ordinal))
			block.Add(lines[++i][indent..].TrimEnd());
		return block;
	}

	/// <summary>The step a difference is in, from its <c>$[2].tree[0]</c> path, or <see langword="null"/> when it names none.</summary>
	public static int? StepOf(string difference) =>
		StepPath().Match(difference) is { Success: true } m ? int.Parse(m.Groups["i"].Value, System.Globalization.CultureInfo.InvariantCulture) : null;

	/// <summary>The difference without its <c>$[2]</c>: inside a step it is <c>.tree[0].children[2]</c>.</summary>
	public static string WithoutStep(string difference) => StepPath().Replace(difference, "$", 1);

	/// <summary>A transcript cut at its <c>## </c> headings: one step each, the lines before the first are not a step.</summary>
	public static List<(string Title, string Body)> Split(string transcript)
	{
		var steps = new List<(string, string)>();
		string? title = null;
		var body = new List<string>();
		foreach (var line in transcript.Split('\n'))
		{
			if (line.StartsWith("## ", StringComparison.Ordinal))
			{
				if (title is not null)
					steps.Add((title, string.Join('\n', body).TrimEnd('\n')));
				title = line[3..].Trim();
				body.Clear();
			}
			else if (title is not null)
				body.Add(line);
		}

		if (title is not null)
			steps.Add((title, string.Join('\n', body).TrimEnd('\n')));
		return steps;
	}
}
