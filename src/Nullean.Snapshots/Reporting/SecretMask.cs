using System.Text.RegularExpressions;

namespace Nullean.Snapshots.Reporting;

/// <summary>
/// Masks credentials in text that is about to leave the machine in a report: well-known token shapes, the values of
/// <c>Authorization</c> and <c>Cookie</c> headers, the values of environment variables that look like secrets, and whatever the
/// caller's own patterns match. There is deliberately no way to turn the built-in masks off. It is a safety net under the
/// scrubbers a test already uses, not a replacement for them, and says only how many values it masked, never which.
/// </summary>
internal sealed partial class SecretMask
{
	/// <summary>What a masked value is replaced with.</summary>
	public const string Replacement = "***";

	/// <summary>An environment variable value shorter than this is not masked: it would hit ordinary words.</summary>
	internal const int MinimumEnvironmentValueLength = 8;

	private readonly List<Regex> _custom = [];
	private readonly List<string> _literals = [];
	private readonly HashSet<string> _found = [];

	/// <param name="patterns">Extra regular expressions: what each matches is masked. An invalid one throws <see cref="ArgumentException"/>.</param>
	/// <param name="environment">The process environment: values of variables named like a secret are masked wherever they appear.</param>
	public SecretMask(IEnumerable<string>? patterns = null, IEnumerable<KeyValuePair<string, string?>>? environment = null)
	{
		foreach (var pattern in patterns ?? [])
		{
			try
			{
				// A timeout so a pattern from a workflow file cannot hang the job.
				_custom.Add(new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
			}
			catch (ArgumentException e)
			{
				throw new ArgumentException($"'{pattern}' is not a valid regular expression: {e.Message}", nameof(patterns), e);
			}
		}

		foreach (var (name, value) in environment ?? [])
		{
			if (value is { Length: >= MinimumEnvironmentValueLength } && !string.IsNullOrWhiteSpace(value) && LooksLikeSecretName(name))
				_literals.Add(value);
		}

		// The longest first, so a value that contains another is masked whole.
		_literals.Sort((a, b) => b.Length.CompareTo(a.Length));
	}

	/// <summary>How many values were masked so far.</summary>
	public int Count { get; private set; }

	/// <summary>
	/// The single-line values masked so far that are long enough to be safe to register with <c>::add-mask::</c>: masking a short
	/// string in a log would hide it everywhere.
	/// </summary>
	public IReadOnlyList<string> LogMasks =>
		[.. _found.Where(v => v.Length >= MinimumEnvironmentValueLength && !v.Contains('\n') && !v.Contains('\r')).Order(StringComparer.Ordinal)];

	public string Apply(string text)
	{
		if (text.Length == 0)
			return text;
		foreach (var literal in _literals)
		{
			if (!text.Contains(literal, StringComparison.Ordinal))
				continue;
			Count += CountOf(text, literal);
			_found.Add(literal);
			text = text.Replace(literal, Replacement, StringComparison.Ordinal);
		}

		foreach (var regex in BuiltIn)
			text = Replace(regex, text);
		foreach (var regex in _custom)
		{
			try
			{
				text = Replace(regex, text);
			}
			catch (RegexMatchTimeoutException)
			{
				// Fail closed: text a pattern could not be run over is not shown.
				Count++;
				text = Replacement;
			}
		}

		return text;
	}

	private string Replace(Regex regex, string text) =>
		regex.Replace(text, match =>
		{
			var secret = match.Groups["secret"].Success ? match.Groups["secret"] : match.Groups[0];
			if (secret.Value.Length == 0 || secret.Value == Replacement)
				return match.Value;
			Count++;
			_found.Add(secret.Value);
			var before = secret.Index - match.Index;
			return string.Concat(match.ValueSpan[..before], Replacement, match.ValueSpan[(before + secret.Length)..]);
		});

	private static int CountOf(string text, string value)
	{
		var count = 0;
		for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
			count++;
		return count;
	}

	internal static bool LooksLikeSecretName(string name) =>
		name.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) || name.Contains("SECRET", StringComparison.OrdinalIgnoreCase) || name.Contains(
			"PASSWORD",
			StringComparison.OrdinalIgnoreCase
		) || name.Contains("PASSWD", StringComparison.OrdinalIgnoreCase) || name.Contains("CREDENTIAL", StringComparison.OrdinalIgnoreCase) || name.Contains(
			"KEY",
			StringComparison.OrdinalIgnoreCase
		);

	private static Regex[] BuiltIn => [GitHubToken(), GitHubFineGrainedToken(), AwsAccessKey(), Jwt(), PrivateKey(), SecretHeader()];

	/// <summary><c>ghp_</c>, <c>gho_</c>, <c>ghu_</c>, <c>ghs_</c> and <c>ghr_</c> tokens.</summary>
	[GeneratedRegex(@"\bgh[pousr]_[A-Za-z0-9]{30,}", RegexOptions.CultureInvariant)]
	private static partial Regex GitHubToken();

	[GeneratedRegex(@"\bgithub_pat_[A-Za-z0-9_]{20,}", RegexOptions.CultureInvariant)]
	private static partial Regex GitHubFineGrainedToken();

	[GeneratedRegex(@"\b(?:AKIA|ASIA)[A-Z0-9]{16}\b", RegexOptions.CultureInvariant)]
	private static partial Regex AwsAccessKey();

	[GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}", RegexOptions.CultureInvariant)]
	private static partial Regex Jwt();

	/// <summary>A PEM private key block, to its end line or, when that is missing, to the end of the text.</summary>
	[GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)", RegexOptions.CultureInvariant)]
	private static partial Regex PrivateKey();

	/// <summary>The value of a credential header or setting, in a header block, JSON or YAML: <c>authorization: Bearer x</c>, <c>"cookie": "a=b"</c>.</summary>
	[GeneratedRegex(@"[""']?(?:authorization|proxy-authorization|cookie|set-cookie|x-api-key|x-auth-token)[""']?[ \t]*[:=][ \t]*[""']?(?<secret>[^""'\r\n]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
	private static partial Regex SecretHeader();
}
