using System.Globalization;
using System.Net;
using System.Text;
using Nullean.HttpFileParser;

namespace Nullean.Snapshots.Http;

/// <summary>What <see cref="HttpLoad"/> does: how fast, how wide and how long.</summary>
public sealed class HttpLoadOptions
{
	/// <summary>Arrivals per second. Each arrival runs one <c>.http</c> file, every request of it in order. Must be above 0.</summary>
	public double Rps { get; init; } = 1;

	/// <summary>
	/// The most arrivals in flight at once. An arrival that finds this many running is <em>shed</em>, never queued, so a
	/// slow server shows up as latency and shed arrivals and the offered rate stays what was asked for. Must be at least 1.
	/// </summary>
	public int Concurrency { get; init; } = 1;

	/// <summary>How long arrivals are offered for. In-flight runs finish after it. Must be above zero.</summary>
	public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(10);

	/// <summary>Environment, variables, secrets, client and read-only flag of every run, as for <see cref="HttpFileSnapshot.RunAsync"/>.</summary>
	public HttpFileSnapshotOptions Run { get; init; } = new();

	/// <summary>The clock arrivals are paced on; <see cref="TimeProvider.System"/> unless a test supplies one.</summary>
	public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>One request of one arrival: its status and how long it took. A request that failed has an error.</summary>
/// <param name="Arrival">The 0-based arrival this request belongs to.</param>
/// <param name="File">The <c>.http</c> file, as given to <see cref="HttpLoad.RunAsync"/>.</param>
/// <param name="Request">The request as written in the file, variables unresolved: <c>login: POST {{host}}/api/login</c>.</param>
/// <param name="Status">The response status code; <see langword="null"/> when no response came back.</param>
/// <param name="Elapsed">Wall-clock time of the request, redirects and body included.</param>
/// <param name="Error">Why the request failed (unreachable, timed out, an unmet <c># @expect</c>, refused as a write); <see langword="null"/> when it did not.</param>
public sealed record HttpLoadRequest(int Arrival, string File, string Request, int? Status, TimeSpan Elapsed, string? Error)
{
	/// <summary>Whether the request failed. An error status such as 500 is a response, not a failure.</summary>
	public bool Failed => Error is not null;

	/// <summary>The line of the <c>.http</c> file the failure is at, for reports; <see langword="null"/> when the request did not fail.</summary>
	internal int? Line { get; init; }
}

/// <summary>An arrival that found the concurrency limit reached and was dropped.</summary>
/// <param name="Arrival">The 0-based arrival.</param>
/// <param name="File">The file it would have run.</param>
/// <param name="At">When it arrived, from the start of the run.</param>
public sealed record HttpLoadShed(int Arrival, string File, TimeSpan At);

/// <summary>Latency percentiles by the nearest-rank method.</summary>
/// <param name="Count">How many requests.</param>
/// <param name="P50">The median.</param>
/// <param name="P90">The 90th percentile.</param>
/// <param name="P99">The 99th percentile.</param>
/// <param name="Max">The slowest.</param>
public sealed record HttpLoadLatency(int Count, TimeSpan P50, TimeSpan P90, TimeSpan P99, TimeSpan Max)
{
	/// <summary>Percentiles of <paramref name="elapsed"/>; all zero when it is empty.</summary>
	public static HttpLoadLatency Of(IEnumerable<TimeSpan> elapsed)
	{
		ArgumentNullException.ThrowIfNull(elapsed);
		var sorted = elapsed.Order().ToArray();
		if (sorted.Length == 0)
			return new HttpLoadLatency(0, default, default, default, default);

		TimeSpan At(double p) => sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1)];

		return new HttpLoadLatency(sorted.Length, At(0.5), At(0.9), At(0.99), sorted[^1]);
	}
}

/// <summary>
/// What a load run did. Timings are not stable between runs, so a result is not a snapshot: read it, assert thresholds
/// on it (<see cref="Shed"/> empty, <see cref="Latency"/> under a budget), or keep <see cref="Render"/> as a report.
/// </summary>
public sealed class HttpLoadResult
{
	internal HttpLoadResult(HttpLoadOptions options, int offered, IReadOnlyList<HttpLoadRequest> requests, IReadOnlyList<HttpLoadShed> shed, TimeSpan elapsed)
	{
		Rps = options.Rps;
		Concurrency = options.Concurrency;
		Duration = options.Duration;
		Offered = offered;
		Requests = requests;
		Shed = shed;
		Elapsed = elapsed;
		Latency = HttpLoadLatency.Of(requests.Select(r => r.Elapsed));
	}

	/// <summary>The arrival rate asked for.</summary>
	public double Rps { get; }

	/// <summary>The concurrency limit.</summary>
	public int Concurrency { get; }

	/// <summary>How long arrivals were offered for.</summary>
	public TimeSpan Duration { get; }

	/// <summary>Arrivals offered: started plus shed.</summary>
	public int Offered { get; }

	/// <summary>Arrivals that ran.</summary>
	public int Started => Offered - Shed.Count;

	/// <summary>The arrivals dropped for finding the concurrency limit reached.</summary>
	public IReadOnlyList<HttpLoadShed> Shed { get; }

	/// <summary>Every request that was sent, by arrival and then file order. A run stopped by a failure ends at the failing request; an <c>@each</c> case is a request of its own, and so is every failure continued past with <c># @continue-on-failure</c>.</summary>
	public IReadOnlyList<HttpLoadRequest> Requests { get; }

	/// <summary>Time from the first arrival until the last run finished.</summary>
	public TimeSpan Elapsed { get; }

	/// <summary>Percentiles of <see cref="Requests"/>' elapsed times, failed requests included.</summary>
	public HttpLoadLatency Latency { get; }

	/// <summary>The requests that failed.</summary>
	public IEnumerable<HttpLoadRequest> Failures => Requests.Where(r => r.Failed);

	/// <summary>How many responses had each status, by status code.</summary>
	public IReadOnlyDictionary<int, int> StatusCounts =>
		Requests.Where(r => r.Status is not null).GroupBy(r => r.Status!.Value).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count());

	/// <summary>A plain-text report: the offered load, shed arrivals, statuses and latency overall and per request.</summary>
	/// <param name="displayName">Maps a file path to what the report shows; the path as given by default.</param>
	public string Render(Func<string, string>? displayName = null)
	{
		displayName ??= f => f;
		var text = new StringBuilder();
		var invariant = CultureInfo.InvariantCulture;
		text.Append(invariant, $"load: {Rps:0.##} arrivals/s for {Format(Duration)}, concurrency {Concurrency}\n");
		var shedPercent = Offered == 0 ? 0 : 100.0 * Shed.Count / Offered;
		text.Append(invariant, $"arrivals: {Offered} offered, {Started} started, {Shed.Count} shed ({shedPercent:0.#}%), finished after {Format(Elapsed)}\n");
		var statuses = string.Join(", ", StatusCounts.Select(s => $"{s.Key} x{s.Value}"));
		text.Append(invariant, $"requests: {Requests.Count}, status: {(statuses.Length == 0 ? "none" : statuses)}, failed {Failures.Count()}\n");
		text.Append(invariant, $"latency: {Describe(Latency)}\n");
		foreach (var group in Requests.GroupBy(r => (r.File, r.Request)).OrderBy(g => g.Key.File, StringComparer.Ordinal).ThenBy(g => g.Min(r => r.Arrival)))
		{
			var latency = HttpLoadLatency.Of(group.Select(r => r.Elapsed));
			var codes = string.Join(
				", ",
				group.Where(r => r.Status is not null).GroupBy(r => r.Status!.Value).OrderBy(g => g.Key).Select(g => $"{g.Key} x{g.Count()}")
			);
			var errors = group.Count(r => r.Failed);
			text.Append(
				invariant,
				$"  {displayName(group.Key.File)}: {group.Key.Request}: {group.Count()} requests, {(codes.Length == 0 ? "no status" : codes)}"
			);
			text.Append(errors == 0 ? $", {Describe(latency)}\n" : $", {errors} failed, {Describe(latency)}\n");
		}
		foreach (var message in Failures.Select(f => f.Error!).Distinct(StringComparer.Ordinal).Take(5))
			text.Append(invariant, $"failure: {message.Split('\n')[0]}\n");
		return text.ToString();
	}

	private static string Describe(HttpLoadLatency l) => $"p50 {Format(l.P50)}, p90 {Format(l.P90)}, p99 {Format(l.P99)}, max {Format(l.Max)}";

	private static string Format(TimeSpan t) =>
		t.TotalSeconds >= 1
			? $"{t.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture)}s"
			: $"{t.TotalMilliseconds.ToString("0.#", CultureInfo.InvariantCulture)}ms";
}

/// <summary>
/// Open-loop load over <c>.http</c> files: arrivals on a fixed schedule (<see cref="HttpLoadOptions.Rps"/> a second),
/// each running one file, at most <see cref="HttpLoadOptions.Concurrency"/> in flight. An arrival that finds the limit
/// reached is counted as shed and dropped; nothing queues, so the offered rate does not quietly drop when the server
/// slows down. Several files are used round-robin, arrival by arrival.
/// </summary>
public static class HttpLoad
{
	/// <summary>Runs the load. Files are parsed once, up front.</summary>
	/// <param name="files">The <c>.http</c> files, at full paths or relative to the working folder.</param>
	/// <param name="options">Rate, concurrency, duration and how each file runs.</param>
	/// <param name="cancellationToken">Stops the run; cancellation throws.</param>
	/// <exception cref="HttpFileParseException">A file has syntax errors.</exception>
	/// <exception cref="ArgumentException">A rate, concurrency or duration is out of range, or no file is given.</exception>
	public static async Task<HttpLoadResult> RunAsync(IReadOnlyList<string> files, HttpLoadOptions options, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(files);
		ArgumentNullException.ThrowIfNull(options);
		Validate(files, options);
		var parsed = files.Select(f => HttpFile.Load(Path.GetFullPath(f))).ToArray();
		var runOptions = HttpFileSnapshot.RunOptions(options.Run);
		var ownsClient = options.Run.Client is null;
		// One client for every arrival, so connections are reused as a real caller would. It keeps no cookies: a jar shared
		// by all arrivals would make them one user.
		var client = options.Run.Client ?? new HttpClient(new SocketsHttpHandler
		{
			AllowAutoRedirect = false,
			UseCookies = false,
			AutomaticDecompression = DecompressionMethods.All
		});
		try
		{
			return await RunCoreAsync(
				files,
				options,
				async (arrival, index, ct) =>
				{
					var started = System.Diagnostics.Stopwatch.GetTimestamp();
					var result = await HttpFileRunner.RunAsync(parsed[index], client, runOptions, ct).ConfigureAwait(false);
					var requests = new List<HttpLoadRequest>();
					foreach (var exchange in result.Exchanges)
						requests.Add(
							new HttpLoadRequest(
								arrival,
								files[index],
								HttpTranscript.Heading(exchange.Request, exchange.Case),
								exchange.Response.StatusCode,
								exchange.Elapsed,
								null
							)
						);
					// A run holds several failures when a request says @continue-on-failure, and an @each request fails per case.
					var spent = System.Diagnostics.Stopwatch.GetElapsedTime(started) - result.Exchanges.Aggregate(TimeSpan.Zero, (sum, e) => sum + e.Elapsed);
					foreach (var failure in result.Failures)
					{
						var heading = HttpTranscript.Heading(failure.Request, failure.Case);
						var message = $"{heading}: {failure.Message}";
						var at = result.Exchanges.ToList().FindLastIndex(e => e.Request == failure.Request && e.Case == failure.Case);
						if (at >= 0 && requests[at].Error is null)
							requests[at] = requests[at] with { Error = message, Line = failure.Line };
						else
						{
							// No exchange: the time the run spent beyond the requests that did complete is the first failing one's.
							requests.Add(new HttpLoadRequest(arrival, files[index], heading, null, spent < TimeSpan.Zero ? TimeSpan.Zero : spent, message)
							{
								Line = failure.Line
							});
							spent = TimeSpan.Zero;
						}
					}
					return requests;
				},
				null,
				cancellationToken
			).ConfigureAwait(false);
		}
		finally
		{
			if (ownsClient)
				client.Dispose();
		}
	}

	private static void Validate(IReadOnlyList<string> files, HttpLoadOptions options)
	{
		if (files.Count == 0)
			throw new ArgumentException("Name at least one .http file.", nameof(files));
		if (!(options.Rps > 0) || double.IsInfinity(options.Rps))
			throw new ArgumentException("Rps must be above 0.", nameof(options));
		if (options.Concurrency < 1)
			throw new ArgumentException("Concurrency must be at least 1.", nameof(options));
		if (options.Duration <= TimeSpan.Zero)
			throw new ArgumentException("Duration must be above zero.", nameof(options));
	}

	/// <summary>
	/// The scheduler. <paramref name="execute"/> runs arrival <c>arrival</c> of file <c>index</c> and returns its requests;
	/// <paramref name="observe"/> hears each arrival and whether it was shed, so a test can wait for them.
	/// </summary>
	internal static async Task<HttpLoadResult> RunCoreAsync(
		IReadOnlyList<string> files,
		HttpLoadOptions options,
		Func<int, int, CancellationToken, Task<IReadOnlyList<HttpLoadRequest>>> execute,
		Action<int, bool>? observe,
		CancellationToken cancellationToken
	)
	{
		Validate(files, options);
		var time = options.TimeProvider;
		var arrivals = (int)Math.Ceiling((options.Rps * options.Duration.TotalSeconds) - 1e-9);
		var start = time.GetTimestamp();
		var results = new IReadOnlyList<HttpLoadRequest>?[arrivals];
		var shed = new List<HttpLoadShed>();
		var running = new List<Task>();
		var inFlight = 0;
		for (var i = 0; i < arrivals; i++)
		{
			var due = TimeSpan.FromSeconds(i / options.Rps);
			var wait = due - time.GetElapsedTime(start);
			// Behind schedule: arrive now. Arrivals are never skipped to catch up, and never delayed by the work in flight.
			if (wait > TimeSpan.Zero)
				await Task.Delay(wait, time, cancellationToken).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();

			var index = i % files.Count;
			if (Volatile.Read(ref inFlight) >= options.Concurrency)
			{
				shed.Add(new HttpLoadShed(i, files[index], due));
				observe?.Invoke(i, true);
				continue;
			}

			Interlocked.Increment(ref inFlight);
			var arrival = i;
			observe?.Invoke(i, false);
			running.Add(
				Task.Run(
					async () =>
					{
						try
						{
							results[arrival] = await execute(arrival, index, cancellationToken).ConfigureAwait(false);
						}
						finally
						{
							Interlocked.Decrement(ref inFlight);
						}
					},
					CancellationToken.None
				)
			);
		}

		await Task.WhenAll(running).ConfigureAwait(false);
		return new HttpLoadResult(options, arrivals, [.. results.Where(r => r is not null).SelectMany(r => r!)], shed, time.GetElapsedTime(start));
	}
}
