using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Nullean.Snapshots.Reporting;

/// <summary>
/// What changed inside a line: a removed line and the added line that replaced it, cut into words, spaces and single symbols and matched
/// by their longest common run, with what is left of each wrapped in <c>&lt;mark&gt;</c>. The output is encoded HTML; the input is never
/// markup.
/// </summary>
internal static partial class WordDiff
{
	// Past this many tokens a line is shown without marks: the table of matches grows with the product of the two.
	private const int MaxTokens = 400;

	[GeneratedRegex(@"\w+|\s+|[^\w\s]", RegexOptions.CultureInvariant)]
	private static partial Regex Token();

	/// <summary>
	/// Both lines as encoded HTML with their differing parts marked. Lines that share no word are different lines, not an edit, and get no
	/// marks: a whole line highlighted says nothing the line's colour does not.
	/// </summary>
	public static (string Removed, string Added) Mark(string removed, string added)
	{
		var a = Tokens(removed);
		var b = Tokens(added);
		if (a.Length > MaxTokens || b.Length > MaxTokens)
			return (WebUtility.HtmlEncode(removed), WebUtility.HtmlEncode(added));

		// Longest common subsequence of tokens, from the ends so the walk below reads front to back.
		var table = new int[a.Length + 1, b.Length + 1];
		for (var i = a.Length - 1; i >= 0; i--)
		{
			for (var j = b.Length - 1; j >= 0; j--)
				table[i, j] = a[i] == b[j] ? table[i + 1, j + 1] + 1 : Math.Max(table[i + 1, j], table[i, j + 1]);
		}

		var keptA = new bool[a.Length];
		var keptB = new bool[b.Length];
		var sharedWord = false;
		for (int i = 0, j = 0; i < a.Length && j < b.Length;)
		{
			if (a[i] == b[j])
			{
				keptA[i] = keptB[j] = true;
				sharedWord |= char.IsLetterOrDigit(a[i][0]);
				i++;
				j++;
			}
			else if (table[i + 1, j] >= table[i, j + 1])
				i++;
			else
				j++;
		}

		if (!sharedWord)
			return (WebUtility.HtmlEncode(removed), WebUtility.HtmlEncode(added));

		return (Render(a, keptA), Render(b, keptB));
	}

	private static string[] Tokens(string line) => [.. Token().Matches(line).Select(m => m.Value)];

	private static string Render(string[] tokens, bool[] kept)
	{
		var html = new StringBuilder();
		var open = false;
		for (var i = 0; i < tokens.Length; i++)
		{
			// A space between two changed tokens belongs to the change, so one edited phrase is one mark.
			var changed = !kept[i] || (char.IsWhiteSpace(tokens[i][0]) && i > 0 && i + 1 < tokens.Length && !kept[i - 1] && !kept[i + 1]);
			if (changed && !open)
				html.Append("<mark>");
			else if (!changed && open)
				html.Append("</mark>");
			open = changed;
			html.Append(WebUtility.HtmlEncode(tokens[i]));
		}

		if (open)
			html.Append("</mark>");
		return html.ToString();
	}
}
