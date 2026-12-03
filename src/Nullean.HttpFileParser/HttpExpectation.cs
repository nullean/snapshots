using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nullean.HttpFileParser;

/// <summary>
/// A check on a response, written in a comment before the request:
/// <c># @expect status 200</c>, <c># @expect header content-type ~ json</c> or
/// <c># @expect json $.items[*].name contains "lamp"</c>.
/// </summary>
public abstract class HttpExpectation
{
	private protected HttpExpectation(int line, string text)
	{
		Line = line;
		Text = text;
	}

	/// <summary>The 1-based line of the directive.</summary>
	public int Line { get; }

	/// <summary>The directive as written, without the comment marker: <c>@expect status 200</c>.</summary>
	public string Text { get; }

	/// <summary>Checks <paramref name="response"/>; <see langword="null"/> when it holds, else why it does not.</summary>
	public abstract string? Check(HttpFileResponse response);

	/// <summary>Reads the text after <c>@expect</c>. <see langword="false"/> with the problem when it is not an expectation.</summary>
	internal static bool TryParse(string argument, int line, out HttpExpectation? expectation, out string problem)
	{
		expectation = null;
		var text = "@expect " + argument;
		var (kind, rest) = SplitWord(argument);
		switch (kind)
		{
			case "status":
				return HttpStatusExpectation.TryParse(rest, line, text, out expectation, out problem);
			case "header":
				return HttpHeaderExpectation.TryParse(rest, line, text, out expectation, out problem);
			case "json":
				return HttpJsonExpectation.TryParse(rest, line, text, out expectation, out problem);
			case "body":
				return HttpBodyExpectation.TryParse(rest, line, text, out expectation, out problem);
			case "transport":
				return HttpTransportExpectation.TryParse(rest, line, text, out expectation, out problem);
			default:
				problem = $"'@expect {argument}' needs a kind: '@expect status 200', '@expect header content-type ~ json' or '@expect json $.id equals 1'";
				return false;
		}
	}

	internal static (string Word, string Remainder) SplitWord(string text)
	{
		text = text.Trim();
		var space = text.IndexOfAny([' ', '\t']);
		return space < 0 ? (text, string.Empty) : (text[..space], text[(space + 1)..].Trim());
	}

	/// <summary>A value after an operator: a JSON string literal, or the rest of the line as written.</summary>
	internal static bool TryParseValue(string text, out string value)
	{
		value = text.Trim();
		if (value.Length == 0)
			return false;
		if (value[0] != '"')
			return true;
		try
		{
			using var document = JsonDocument.Parse(value);
			if (document.RootElement.ValueKind != JsonValueKind.String)
				return false;
			value = document.RootElement.GetString() ?? string.Empty;
			return true;
		}
		catch (JsonException)
		{
			return false;
		}
	}

	/// <summary>Whether this is <c>@expect transport refused</c>, which a connection failure satisfies.</summary>
	internal virtual bool IsTransportRefused => false;

	/// <summary>An optional <c>not</c> and then one of <paramref name="operators"/>, from the start of <paramref name="text"/>.</summary>
	internal static bool TryParseOperator(string text, string[] operators, out bool negated, out string op, out string remainder)
	{
		negated = false;
		(op, remainder) = SplitWord(text);
		if (op == "not")
		{
			negated = true;
			(op, remainder) = SplitWord(remainder);
		}
		return Array.IndexOf(operators, op) >= 0;
	}

	/// <summary>A pattern after <c>matches</c>, compiled; a pattern that is not a regular expression is a parse problem.</summary>
	internal static bool TryParsePattern(string text, out Regex? regex)
	{
		regex = null;
		if (!TryParseValue(text, out var pattern))
			return false;
		try
		{
			regex = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
			return true;
		}
		catch (ArgumentException)
		{
			return false;
		}
	}

	internal static bool IsMatch(Regex regex, string text)
	{
		try
		{
			return regex.IsMatch(text);
		}
		catch (RegexMatchTimeoutException)
		{
			return false;
		}
	}

	internal static string Quote(string value) =>
		"\"" + (value.Length > 80 ? value[..80] + "…" : value).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) +
			"\"";
}

internal sealed class HttpStatusExpectation : HttpExpectation
{
	private readonly int _code;
	private readonly bool _wholeClass;
	private readonly bool _negated;

	private HttpStatusExpectation(int line, string text, int code, bool wholeClass, bool negated) : base(line, text)
	{
		_code = code;
		_wholeClass = wholeClass;
		_negated = negated;
	}

	public static bool TryParse(string rest, int line, string text, out HttpExpectation? expectation, out string problem)
	{
		expectation = null;
		problem = $"'{text}' needs a status code or a class: '@expect status 200' or '@expect status 2xx'";
		var word = rest.Trim();
		var negated = false;
		if (word.StartsWith("not ", StringComparison.Ordinal))
		{
			negated = true;
			word = word[4..].Trim();
		}
		if (word.Length == 3 && char.IsAsciiDigit(word[0]) && word[1..].Equals("xx", StringComparison.OrdinalIgnoreCase))
		{
			expectation = new HttpStatusExpectation(line, text, word[0] - '0', wholeClass: true, negated);
			return word[0] is >= '1' and <= '5';
		}
		if (word.Length == 3 && int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is >= 100 and <= 599)
		{
			expectation = new HttpStatusExpectation(line, text, code, wholeClass: false, negated);
			return true;
		}
		return false;
	}

	public override string? Check(HttpFileResponse response)
	{
		var holds = _wholeClass ? response.StatusCode / 100 == _code : response.StatusCode == _code;
		return holds != _negated ? null : $"{Text} failed: the response was {response.StatusCode} {response.ReasonPhrase}".TrimEnd();
	}
}

internal sealed class HttpHeaderExpectation : HttpExpectation
{
	private readonly string _name;
	private readonly string _contains;
	private readonly bool _negated;

	private HttpHeaderExpectation(int line, string text, string name, string contains, bool negated) : base(line, text)
	{
		_name = name;
		_contains = contains;
		_negated = negated;
	}

	public static bool TryParse(string rest, int line, string text, out HttpExpectation? expectation, out string problem)
	{
		expectation = null;
		problem = $"'{text}' needs a header name, '~' and the text it contains: '@expect header content-type ~ json'";
		var (name, afterName) = SplitWord(rest);
		if (name.Length == 0 || !TryParseOperator(afterName, ["~"], out var negated, out _, out var afterOp) || !TryParseValue(afterOp, out var contains))
			return false;
		expectation = new HttpHeaderExpectation(line, text, name, contains, negated);
		return true;
	}

	public override string? Check(HttpFileResponse response)
	{
		var values = response.GetHeaderValues(_name).ToList();
		if (_negated)
		{
			// A header that is not there does not contain the text.
			return values.Any(v => v.Contains(_contains, StringComparison.OrdinalIgnoreCase))
				? $"{Text} failed: {_name} was {string.Join(", ", values.Select(Quote))}"
				: null;
		}
		if (values.Count == 0)
			return $"{Text} failed: the response has no {_name} header";
		if (values.Any(v => v.Contains(_contains, StringComparison.OrdinalIgnoreCase)))
			return null;
		return $"{Text} failed: {_name} was {string.Join(", ", values.Select(Quote))}";
	}
}

internal sealed class HttpJsonExpectation : HttpExpectation
{
	private const int ShownValues = 5;

	private readonly JsonPath _path;
	private readonly string _operator;
	private readonly bool _negated;
	private readonly string _expected;
	private readonly Regex? _pattern;

	private HttpJsonExpectation(int line, string text, JsonPath path, string op, bool negated, string expected, Regex? pattern) : base(line, text)
	{
		_path = path;
		_operator = op;
		_negated = negated;
		_expected = expected;
		_pattern = pattern;
	}

	public static bool TryParse(string rest, int line, string text, out HttpExpectation? expectation, out string problem)
	{
		expectation = null;
		problem = $"'{text}' needs a JSONPath, 'equals' or 'contains', and a value: '@expect json $.items[*].name contains \"lamp\"'";
		var (pathText, afterPath) = SplitPath(rest);
		if (
			!TryParseOperator(afterPath, ["equals", "contains", "matches"], out var negated, out var op, out var afterOp) ||
			!TryParseValue(afterOp, out var expected)
		)
			return false;
		Regex? pattern = null;
		if (op == "matches" && !TryParsePattern(afterOp, out pattern))
		{
			problem = $"'{text}': the value after 'matches' is not a regular expression";
			return false;
		}
		if (!JsonPath.TryParse(pathText, out var path, out var pathProblem, allowWildcard: true))
		{
			problem = $"'{text}': {pathProblem}";
			return false;
		}
		expectation = new HttpJsonExpectation(line, text, path!, op, negated, expected, pattern);
		return true;
	}

	/// <summary>The path runs to the first space outside brackets and quotes, so <c>$["a b"]</c> is one path.</summary>
	private static (string Path, string Remainder) SplitPath(string text)
	{
		text = text.Trim();
		var depth = 0;
		char quote = '\0';
		for (var i = 0; i < text.Length; i++)
		{
			var c = text[i];
			if (quote != '\0')
				quote = c == quote ? '\0' : quote;
			else if (c is '"' or '\'')
				quote = c;
			else if (c == '[')
				depth++;
			else if (c == ']')
				depth--;
			else if (char.IsWhiteSpace(c) && depth <= 0)
				return (text[..i], text[(i + 1)..].Trim());
		}
		return (text, string.Empty);
	}

	public override string? Check(HttpFileResponse response)
	{
		JsonDocument document;
		try
		{
			document = JsonDocument.Parse(response.Body);
		}
		catch (JsonException)
		{
			return $"{Text} failed: the body is not JSON{(response.MediaType is { } type ? $" ({type})" : string.Empty)}";
		}

		using (document)
		{
			var selected = _path.SelectAll(document.RootElement);
			if (selected.Count == 0)
				return _negated ? null : $"{Text} failed: {_path.Text} selects nothing";
			var texts = selected.Select(e => (Element: e, Text: JsonPath.ToText(e))).ToList();
			// not: no selected value may have it, and selecting nothing holds, as there is nothing that could leak it.
			// equals: every selected value must equal it; contains and matches: one selected value is enough.
			var holds = _negated
				? !texts.Any(t => Holds(t.Element, t.Text))
				: _operator == "equals" ? texts.All(t => t.Text == _expected) : texts.Any(t => Holds(t.Element, t.Text));
			return holds ? null : $"{Text} failed: {_path.Text} selected {Describe([.. texts.Select(t => t.Text)])}";
		}
	}

	private bool Holds(JsonElement element, string text) => _operator switch
	{
		"equals" => text == _expected,
		"matches" => IsMatch(_pattern!, text),
		_ =>
			element.ValueKind == JsonValueKind.Array
				? element.EnumerateArray().Any(e => JsonPath.ToText(e) == _expected)
				: text.Contains(_expected, StringComparison.Ordinal),
	};

	private static string Describe(List<string> values)
	{
		var shown = new StringBuilder(string.Join(", ", values.Take(ShownValues).Select(Quote)));
		if (values.Count > ShownValues)
			shown.Append(CultureInfo.InvariantCulture, $", and {values.Count - ShownValues} more");
		return shown.ToString();
	}
}

/// <summary><c>@expect body not contains "Exception"</c> or <c>@expect body matches "^[{]"</c>: the whole body as text.</summary>
internal sealed class HttpBodyExpectation : HttpExpectation
{
	private readonly string _operator;
	private readonly bool _negated;
	private readonly string _expected;
	private readonly Regex? _pattern;

	private HttpBodyExpectation(int line, string text, string op, bool negated, string expected, Regex? pattern) : base(line, text)
	{
		_operator = op;
		_negated = negated;
		_expected = expected;
		_pattern = pattern;
	}

	public static bool TryParse(string rest, int line, string text, out HttpExpectation? expectation, out string problem)
	{
		expectation = null;
		problem = $"'{text}' needs 'contains' or 'matches', optionally after 'not', and a value: '@expect body not contains \"at System.\"'";
		if (!TryParseOperator(rest, ["contains", "matches"], out var negated, out var op, out var afterOp) || !TryParseValue(afterOp, out var expected))
			return false;
		Regex? pattern = null;
		if (op == "matches" && !TryParsePattern(afterOp, out pattern))
		{
			problem = $"'{text}': the value after 'matches' is not a regular expression";
			return false;
		}
		expectation = new HttpBodyExpectation(line, text, op, negated, expected, pattern);
		return true;
	}

	public override string? Check(HttpFileResponse response)
	{
		var body = response.BodyText;
		var found = _operator == "matches" ? IsMatch(_pattern!, body) : body.Contains(_expected, StringComparison.Ordinal);
		if (found != _negated)
			return null;
		return _negated ? $"{Text} failed: the body has it, at {Where(body)}" : $"{Text} failed: the body does not have it";
	}

	private string Where(string body)
	{
		var index = _operator == "matches" ? _pattern!.Match(body).Index : body.IndexOf(_expected, StringComparison.Ordinal);
		var start = Math.Max(0, index - 20);
		var length = Math.Min(60, body.Length - start);
		return $"offset {index}: {Quote(body.Substring(start, length))}";
	}
}

/// <summary>
/// <c>@expect transport refused</c>: the request is not answered. A refused or reset connection, or a TLS handshake that
/// fails, holds; any response, whatever its status, does not.
/// </summary>
internal sealed class HttpTransportExpectation : HttpExpectation
{
	private HttpTransportExpectation(int line, string text) : base(line, text)
	{ }

	internal override bool IsTransportRefused => true;

	public static bool TryParse(string rest, int line, string text, out HttpExpectation? expectation, out string problem)
	{
		expectation = null;
		problem = $"'{text}' is '@expect transport refused'";
		if (rest.Trim() != "refused")
			return false;
		expectation = new HttpTransportExpectation(line, text);
		return true;
	}

	public override string? Check(HttpFileResponse response) => $"{Text} failed: the server answered {response.StatusCode} {response.ReasonPhrase}".TrimEnd();

	/// <summary>Whether a failed send is a refusal: the connection or the TLS handshake failed. A name that does not resolve and a timeout are not.</summary>
	internal static bool IsRefusal(HttpRequestException e) =>
		e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or HttpRequestError.ResponseEnded;
}

/// <summary>
/// <c>@expect-if &lt;condition&gt; then &lt;expectation&gt;</c>: when the condition holds of the response, the expectation must
/// hold too. A response that does not meet the condition passes without the expectation being looked at, so it states what
/// depends on the response itself, such as <c>status 401 then header www-authenticate ~ bearer</c>. Both halves are written
/// as an <c>@expect</c> argument.
/// </summary>
internal sealed class HttpConditionalExpectation : HttpExpectation
{
	private readonly HttpExpectation _condition;
	private readonly HttpExpectation _then;

	private HttpConditionalExpectation(int line, string text, HttpExpectation condition, HttpExpectation then) : base(line, text)
	{
		_condition = condition;
		_then = then;
	}

	/// <summary>Reads the text after <c>@expect-if</c>.</summary>
	public static bool TryParseConditional(string argument, int line, out HttpExpectation? expectation, out string problem)
	{
		expectation = null;
		var text = "@expect-if " + argument;
		var usage = $"'{text}' needs a condition, 'then' and an expectation: '@expect-if status 401 then header www-authenticate ~ bearer'";
		var at = FindThen(argument);
		if (at < 0)
		{
			problem = usage;
			return false;
		}

		var conditionText = argument[..at].Trim();
		var thenText = argument[(at + "then".Length)..].Trim();
		if (conditionText.Length == 0 || thenText.Length == 0)
		{
			problem = usage;
			return false;
		}

		if (!HttpExpectation.TryParse(conditionText, line, out var condition, out var why) || !HttpExpectation.TryParse(thenText, line, out var then, out why))
		{
			problem = $"'{text}': {why}";
			return false;
		}

		if (condition!.IsTransportRefused || then!.IsTransportRefused)
		{
			problem = $"'{text}': '@expect transport refused' stands alone, since a refused request has no response to test a condition on";
			return false;
		}

		expectation = new HttpConditionalExpectation(line, text, condition, then);
		problem = string.Empty;
		return true;
	}

	/// <summary>
	/// The index of the first <c>then</c> that is a word of its own and not inside a JSON string, or -1. A condition whose
	/// unquoted value contains the word <c>then</c> is ambiguous: quote the value.
	/// </summary>
	private static int FindThen(string text)
	{
		var inString = false;
		for (var i = 0; i < text.Length; i++)
		{
			var c = text[i];
			if (inString)
			{
				if (c == '\\')
					i++;
				else if (c == '"')
					inString = false;
				continue;
			}

			if (c == '"')
				inString = true;
			else if (
				c == 't' && string.CompareOrdinal(text, i, "then", 0, 4) == 0 && (i == 0 || char.IsWhiteSpace(text[i - 1])) && i +
					4 < text.Length && char.IsWhiteSpace(text[i + 4])
			)
				return i;
		}

		return -1;
	}

	public override string? Check(HttpFileResponse response)
	{
		if (_condition.Check(response) is not null)
			return null;
		if (_then.Check(response) is not { } problem)
			return null;
		var prefix = _then.Text + " failed: ";
		var reason = problem.StartsWith(prefix, StringComparison.Ordinal) ? problem[prefix.Length..] : problem;
		return $"{Text} failed: the condition '{_condition.Text["@expect ".Length..]}' holds, but {reason}";
	}
}
