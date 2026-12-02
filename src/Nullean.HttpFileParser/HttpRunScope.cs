using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nullean.HttpFileParser;

/// <summary>
/// A body field a write request must carry, and what it must match: <c>$.index</c> and <c>prefix-run1-*</c>.
/// </summary>
public sealed class HttpFieldScope
{
	private readonly JsonPath _path;

	/// <param name="jsonPath">A <c>$.name</c> style path into the JSON body, as in <c># @expect json</c>.</param>
	/// <param name="pattern">What the field's value must match; <c>*</c> stands for any characters, and the match is case-sensitive.</param>
	/// <exception cref="ArgumentException">The path is not a valid, single-valued JSONPath, or the pattern is empty.</exception>
	public HttpFieldScope(string jsonPath, string pattern)
	{
		ArgumentNullException.ThrowIfNull(jsonPath);
		ArgumentException.ThrowIfNullOrEmpty(pattern);
		if (!JsonPath.TryParse(jsonPath, out var parsed, out var problem))
			throw new ArgumentException($"'{jsonPath}' is not a JSONPath: {problem}", nameof(jsonPath));
		_path = parsed!;
		JsonPathText = jsonPath;
		Pattern = pattern;
	}

	/// <summary>The path as written.</summary>
	public string JsonPathText { get; }

	/// <summary>The pattern the field's value must match.</summary>
	public string Pattern { get; }

	/// <summary>Parses <c>$.index=prefix-run1-*</c> (the form of <c>--write-field</c>).</summary>
	public static bool TryParse(string text, out HttpFieldScope? field, out string? problem)
	{
		field = null;
		problem = null;
		var equals = text.IndexOf('=', StringComparison.Ordinal);
		if (equals <= 0 || equals == text.Length - 1)
		{
			problem = $"'{text}' is not path=pattern, such as '$.index=prefix-run1-*'";
			return false;
		}
		try
		{
			field = new HttpFieldScope(text[..equals], text[(equals + 1)..]);
			return true;
		}
		catch (ArgumentException e)
		{
			problem = e.Message;
			return false;
		}
	}

	internal string? Check(JsonElement root)
	{
		if (!_path.TrySelect(root, out var found))
			return $"the body has no {JsonPathText}";
		var value = JsonPath.ToText(found);
		return HttpRunScope.Matches(Pattern, value, anyCharacters: true) ? null : $"{JsonPathText} is '{value}', which does not match '{Pattern}'";
	}
}

/// <summary>
/// Which targets a run may send to, checked after a request's variables are resolved and before it is sent: a host
/// allow-list for every request, and for write requests an optional resource scope (a path pattern, and body fields that
/// must match). A request outside the scope is not sent and fails the run, so a write that went wrong in a template, a
/// variable or a generated case never reaches another host, project or index.
/// </summary>
/// <remarks>
/// Independent of the runner: <see cref="Check(string, Uri, ReadOnlySpan{byte}, bool)"/> takes the method, the resolved
/// URL and the body bytes, so anything that builds requests (a generated or fuzzed case, say) can ask it before sending.
/// A part left empty restricts nothing; a scope with no parts allows everything.
/// </remarks>
public sealed class HttpRunScope
{
	/// <summary>
	/// Hosts a request may reach: <c>shop.test</c>, <c>*.shop.test</c> (subdomains, not the domain itself), or <c>*</c>.
	/// Case-insensitive, port ignored. Empty allows every host.
	/// </summary>
	public IReadOnlyList<string> Hosts { get; init; } = [];

	/// <summary>
	/// Path patterns a write request's path must match one of (<c>*</c> is any characters except <c>/</c>, <c>**</c> any
	/// characters): <c>/prefix-run1-*/**</c>. Empty allows every path.
	/// </summary>
	public IReadOnlyList<string> WritePaths { get; init; } = [];

	/// <summary>Body fields every write request must carry, each matching its pattern. Empty checks no field.</summary>
	public IReadOnlyList<HttpFieldScope> WriteFields { get; init; } = [];

	/// <summary>Whether the scope restricts nothing.</summary>
	public bool IsEmpty => Hosts.Count == 0 && WritePaths.Count == 0 && WriteFields.Count == 0;

	/// <summary>
	/// Why a request may not be sent, as a message starting <c>not sent:</c>; <see langword="null"/> when it is in scope.
	/// A write is any method but GET, HEAD and OPTIONS.
	/// </summary>
	/// <param name="method">The HTTP method.</param>
	/// <param name="uri">The resolved, absolute URL.</param>
	/// <param name="body">The request body; empty when there is none.</param>
	/// <param name="declaredRead">The request is marked <c># @readonly</c> (it reads over a write method): the resource scope is not applied, the host allow-list still is.</param>
	public string? Check(string method, Uri uri, ReadOnlySpan<byte> body, bool declaredRead = false)
	{
		ArgumentNullException.ThrowIfNull(method);
		ArgumentNullException.ThrowIfNull(uri);
		if (Hosts.Count > 0 && !Hosts.Any(p => HostMatches(p, uri.Host)))
			return $"not sent: host '{uri.Host}' is not allowed (allowed: {string.Join(", ", Hosts)})";
		var upper = method.ToUpperInvariant();
		if (declaredRead || upper is "GET" or "HEAD" or "OPTIONS")
			return null;
		var path = Uri.UnescapeDataString(uri.AbsolutePath);
		if (WritePaths.Count > 0 && !WritePaths.Any(p => Matches(p, path, anyCharacters: false)))
			return $"not sent: {upper} path '{path}' matches none of the allowed write paths ({string.Join(", ", WritePaths)})";
		if (WriteFields.Count == 0)
			return null;
		JsonDocument document;
		try
		{
			// Decoded strictly first: an invalid byte must refuse the request, not throw.
			document = JsonDocument.Parse(new UTF8Encoding(false, true).GetString(body));
		}
		catch (Exception e) when (e is JsonException or ArgumentException)
		{
			return $"not sent: {upper} {path} has no single JSON body to check the write fields against";
		}
		using (document)
		{
			foreach (var field in WriteFields)
			{
				if (field.Check(document.RootElement) is { } problem)
					return $"not sent: {upper} {path}: {problem}";
			}
		}
		return null;
	}

	internal static bool HostMatches(string pattern, string host) =>
		pattern == "*" ||
			(pattern.StartsWith("*.", StringComparison.Ordinal)
				? host.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)
				: host.Equals(pattern, StringComparison.OrdinalIgnoreCase));

	/// <summary>A glob: <c>**</c> is any characters, <c>*</c> any characters except <c>/</c> (or any, when <paramref name="anyCharacters"/>).</summary>
	internal static bool Matches(string pattern, string value, bool anyCharacters)
	{
		var regex = new StringBuilder("^");
		for (var i = 0; i < pattern.Length; i++)
		{
			if (pattern[i] == '*')
			{
				if (i + 1 < pattern.Length && pattern[i + 1] == '*')
				{
					i++;
					regex.Append(".*");
				}
				else
					regex.Append(anyCharacters ? ".*" : "[^/]*");
			}
			else
				regex.Append(Regex.Escape(pattern[i].ToString()));
		}
		regex.Append('$');
		return Regex.IsMatch(value, regex.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
	}
}
