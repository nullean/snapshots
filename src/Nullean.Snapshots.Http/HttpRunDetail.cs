using Nullean.HttpFileParser;

namespace Nullean.Snapshots.Http;

/// <summary>A failed request or case: the line of the problem and what went wrong, redacted.</summary>
internal sealed record HttpCaseFailure(int Line, string Message);

/// <summary>A request marked <c>@known-fault</c> whose expectations did not hold: the directive's line, its reference and each problem, redacted.</summary>
internal sealed record HttpCaseKnownFault(int Line, string Reference, IReadOnlyList<string> Problems);

/// <summary>
/// One request of a <c>.http</c> file, or one <c>@each</c> case of it, as a run left it. Not part of the public API: reports
/// (<c>snap http run --junit</c>) need what the transcript text and <see cref="HttpTranscript.Failure"/> leave out.
/// </summary>
/// <param name="Name">The request as written, prefixed with its name and followed by <c>[label]</c> for a case: the heading of its section.</param>
/// <param name="Line">The 1-based line of the request.</param>
internal sealed record HttpCaseRun(string Name, int Line)
{
	/// <summary>How long it took; <see langword="null"/> when no response came back, so a request that was never reached or never sent.</summary>
	public TimeSpan? Elapsed { get; init; }

	/// <summary>Why it failed.</summary>
	public HttpCaseFailure? Failure { get; init; }

	/// <summary>The known fault it showed.</summary>
	public HttpCaseKnownFault? KnownFault { get; init; }

	/// <summary>It was not reached: the run stopped at an earlier request.</summary>
	public bool NotRun => Elapsed is null && Failure is null && KnownFault is null;
}

/// <summary>What a run did, request by request, in file order. Every request of the file is there, those never reached as <see cref="HttpCaseRun.NotRun"/>.</summary>
internal sealed record HttpRunDetail(IReadOnlyList<HttpCaseRun> Cases)
{
	/// <summary>The detail of <paramref name="result"/>. Messages are redacted, as the transcript's are.</summary>
	public static HttpRunDetail From(HttpFileRunResult result)
	{
		var found = new List<(int Index, string? Case, HttpCaseRun Run)>();

		void Update(HttpFileRequest request, string? @case, Func<HttpCaseRun, HttpCaseRun> change)
		{
			var at = found.FindIndex(f => f.Index == request.Index && f.Case == @case);
			if (at < 0)
			{
				found.Add((request.Index, @case, change(new HttpCaseRun(HttpTranscript.Heading(request, @case), request.Line))));
				return;
			}

			found[at] = found[at] with { Run = change(found[at].Run) };
		}

		foreach (var exchange in result.Exchanges)
			Update(exchange.Request, exchange.Case, run => run with { Elapsed = exchange.Elapsed });
		foreach (var failure in result.Failures)
			Update(failure.Request, failure.Case, run => run with { Failure = new HttpCaseFailure(failure.Line, result.Redact(failure.Message)) });
		foreach (var fault in result.KnownFaults)
			Update(
				fault.Request,
				fault.Case,
				run =>
					run with
					{
						KnownFault = new HttpCaseKnownFault(fault.Line, result.Redact(fault.Reference), [.. fault.Problems.Select(p => result.Redact(p))])
					}
			);

		var cases = new List<HttpCaseRun>();
		foreach (var request in result.File.Requests)
		{
			var mine = found.Where(f => f.Index == request.Index).ToList();
			if (mine.Count == 0)
				cases.Add(new HttpCaseRun(HttpTranscript.Heading(request), request.Line));
			else
				cases.AddRange(mine.Select(f => f.Run));
		}

		return new HttpRunDetail(cases);
	}
}
