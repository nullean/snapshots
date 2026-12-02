using System.Text;
using System.Text.Json;

namespace Nullean.HttpFileParser;

/// <summary>
/// <c># @each</c>: a data source that expands one request into a case per value. <c># @each kind in "a", "b", 3</c> binds
/// <c>{{kind}}</c> to each inline value; <c># @each kind, mode in file ./cases.json</c> reads a JSON array of objects (or of
/// arrays, by position) and binds one variable per name. Several lines make a matrix: every combination, the last line
/// varying fastest. Each case is a section of the transcript, headed by the request and a label such as <c>[kind=a]</c>.
/// </summary>
public sealed class HttpFileEach
{
	internal HttpFileEach(int line, IReadOnlyList<string> names, IReadOnlyList<string>? values, string? filePath, string? fullPath)
	{
		Line = line;
		Names = names;
		Values = values;
		FilePath = filePath;
		FullPath = fullPath;
	}

	/// <summary>The 1-based line of the directive.</summary>
	public int Line { get; }

	/// <summary>The variables each case binds.</summary>
	public IReadOnlyList<string> Names { get; }

	/// <summary>The inline values; <see langword="null"/> for a data file.</summary>
	public IReadOnlyList<string>? Values { get; }

	/// <summary>The data file as written; <see langword="null"/> for inline values.</summary>
	public string? FilePath { get; }

	/// <summary>The data file resolved against the <c>.http</c> file's folder; <see langword="null"/> for inline values.</summary>
	public string? FullPath { get; }

	/// <summary>Parses the text after <c>@each</c>; <see langword="null"/> and a <paramref name="problem"/> when it is malformed.</summary>
	internal static HttpFileEach? TryParse(string argument, int line, string directory, out string problem)
	{
		const string usage = "'@each' reads '@each name in \"a\", \"b\"' or '@each name, other in file ./cases.json'";
		var at = argument.IndexOf(" in ", StringComparison.Ordinal);
		if (at < 0)
		{
			problem = usage;
			return null;
		}
		var names = argument[..at].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		if (names.Length == 0 || names.Any(n => !IsName(n)) || names.Distinct(StringComparer.Ordinal).Count() != names.Length)
		{
			problem = $"'@each' needs distinct variable names (letters, digits, '_', '-', '.'): {usage}";
			return null;
		}
		var source = argument[(at + 4)..].Trim();
		if (source.StartsWith("file ", StringComparison.Ordinal))
		{
			var path = source[5..].Trim().Trim('"');
			if (path.Length == 0)
			{
				problem = usage;
				return null;
			}
			problem = "";
			return new HttpFileEach(line, names, null, path, Path.GetFullPath(Path.Combine(directory, path)));
		}
		if (names.Length != 1)
		{
			problem = $"inline '@each' binds one variable; use a data file for several: {usage}";
			return null;
		}
		var values = SplitValues(source, out problem);
		if (values is null)
			return null;
		problem = "";
		return new HttpFileEach(line, names, values, null, null);
	}

	private static bool IsName(string n) => n.Length > 0 && n.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

	/// <summary>Comma separated values: <c>"quoted"</c> (JSON escapes) or bare words, trimmed.</summary>
	private static List<string>? SplitValues(string text, out string problem)
	{
		var values = new List<string>();
		var i = 0;
		problem = "";
		while (true)
		{
			while (i < text.Length && char.IsWhiteSpace(text[i]))
				i++;
			if (i >= text.Length)
			{
				problem = "'@each' has an empty value; write \"\" for an empty string";
				return null;
			}
			if (text[i] == '"')
			{
				var j = i + 1;
				while (j < text.Length && text[j] != '"')
					j += text[j] == '\\' ? 2 : 1;
				if (j >= text.Length)
				{
					problem = "'@each' has a quoted value with no closing quote";
					return null;
				}
				try
				{
					using var quoted = JsonDocument.Parse(text[i..(j + 1)]);
					values.Add(quoted.RootElement.GetString()!);
				}
				catch (JsonException)
				{
					problem = $"'@each' has a bad escape in {text[i..(j + 1)]}";
					return null;
				}
				i = j + 1;
				while (i < text.Length && char.IsWhiteSpace(text[i]))
					i++;
				if (i < text.Length && text[i] != ',')
				{
					problem = "'@each' expects ',' between values";
					return null;
				}
			}
			else
			{
				var j = text.IndexOf(',', i);
				var end = j < 0 ? text.Length : j;
				var bare = text[i..end].Trim();
				if (bare.Length == 0)
				{
					problem = "'@each' has an empty value; write \"\" for an empty string";
					return null;
				}
				values.Add(bare);
				i = end;
			}
			if (i >= text.Length)
				return values;
			i++; // the comma
		}
	}

	/// <summary>The rows of the source: for each, the value of every name and the label the row gave itself (<c>$case</c>), if any.</summary>
	private List<(string[] Values, string? Label)> Rows()
	{
		if (Values is not null)
			return [.. Values.Select(v => (new[] { v }, (string?)null))];
		if (!File.Exists(FullPath))
			throw new ResolveException(Line, $"@each data file '{FilePath}' does not exist ({FullPath})");
		JsonDocument document;
		try
		{
			document = JsonDocument.Parse(File.ReadAllText(FullPath));
		}
		catch (JsonException e)
		{
			throw new ResolveException(Line, $"@each data file '{FilePath}' is not valid JSON: {e.Message}");
		}
		using (document)
		{
			if (document.RootElement.ValueKind != JsonValueKind.Array)
				throw new ResolveException(Line, $"@each data file '{FilePath}' must be a JSON array of cases");
			var rows = new List<(string[], string?)>();
			var n = 0;
			foreach (var item in document.RootElement.EnumerateArray())
			{
				n++;
				string? label = null;
				var values = new string[Names.Count];
				if (item.ValueKind == JsonValueKind.Object)
				{
					for (var k = 0; k < Names.Count; k++)
					{
						if (!item.TryGetProperty(Names[k], out var v))
							throw new ResolveException(Line, $"@each case {n} of '{FilePath}' has no '{Names[k]}'");
						values[k] = Text(v);
					}
					if (item.TryGetProperty("$case", out var c) && c.ValueKind == JsonValueKind.String)
						label = c.GetString();
				}
				else if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == Names.Count)
				{
					var k = 0;
					foreach (var v in item.EnumerateArray())
						values[k++] = Text(v);
				}
				else if (Names.Count == 1)
				{
					values[0] = Text(item);
				}
				else
				{
					throw new ResolveException(
						Line,
						$"@each case {n} of '{FilePath}' must be an object with {string.Join(", ", Names)} or an array of {Names.Count} values"
					);
				}
				rows.Add((values, label));
			}
			return rows;
		}
	}

	/// <summary>A string as it is; anything else as its JSON text, so a case can carry a number, a boolean or a whole JSON fragment.</summary>
	private static string Text(JsonElement v) => v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();

	/// <summary>
	/// Expands the directives of <paramref name="request"/> into its cases, in a stable order. A request with none has one case with no label.
	/// A label is the case's <c>name=value</c> pairs (or its <c>$case</c>); two cases with the same label get <c> #2</c>, <c> #3</c>.
	/// </summary>
	internal static List<HttpFileCase> Expand(HttpFileRequest request)
	{
		var each = request.Directives.Each;
		if (each.Count == 0)
			return [HttpFileCase.None];
		var partial = new List<(Dictionary<string, string> Variables, List<string> Parts)> { (new Dictionary<string, string>(StringComparer.Ordinal), []) };
		foreach (var e in each)
		{
			var rows = e.Rows();
			if (rows.Count == 0)
				throw new ResolveException(e.Line, "@each has no values, so the request would never run");
			var next = new List<(Dictionary<string, string>, List<string>)>(partial.Count * rows.Count);
			foreach (var (variables, parts) in partial)
			{
				foreach (var (values, own) in rows)
				{
					var merged = new Dictionary<string, string>(variables, StringComparer.Ordinal);
					for (var k = 0; k < e.Names.Count; k++)
						merged[e.Names[k]] = values[k];
					next.Add((merged, [.. parts, own ?? string.Join(", ", e.Names.Select((n, k) => $"{n}={Short(values[k])}"))]));
				}
			}
			partial = next;
		}
		var seen = new Dictionary<string, int>(StringComparer.Ordinal);
		var cases = new List<HttpFileCase>(partial.Count);
		foreach (var (variables, parts) in partial)
		{
			var label = string.Join(", ", parts);
			var count = seen.TryGetValue(label, out var s) ? s + 1 : 1;
			seen[label] = count;
			cases.Add(new HttpFileCase(count == 1 ? label : $"{label} #{count}", variables));
		}
		return cases;
	}

	private const int MaxValueLength = 40;

	/// <summary>A value as it reads in a case label: one line, at most 40 characters.</summary>
	private static string Short(string value)
	{
		var text = new StringBuilder(value.Length);
		foreach (var ch in value)
			text.Append(char.IsControl(ch) ? ' ' : ch);
		var line = text.ToString();
		return line.Length <= MaxValueLength ? line : line[..MaxValueLength] + "...";
	}
}

/// <summary>One expansion of a request: the variables it binds and the label its section is named with.</summary>
internal sealed class HttpFileCase(string? label, IReadOnlyDictionary<string, string> variables)
{
	internal static HttpFileCase None { get; } = new(null, new Dictionary<string, string>());

	public string? Label { get; } = label;
	public IReadOnlyDictionary<string, string> Variables { get; } = variables;
}
