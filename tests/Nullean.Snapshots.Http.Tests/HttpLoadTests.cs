using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using AwesomeAssertions;
using Nullean.Snapshots.Cli;
using Nullean.Snapshots.Tests;

namespace Nullean.Snapshots.Http.Tests;

/// <summary>
/// The load scheduler on a clock the test advances, so arrivals, shedding and percentiles are exact, and a few runs against
/// the local test server whose assertions are about counts and statuses, never about timing.
/// </summary>
public class HttpLoadTests
{
	/// <summary>A clock that moves only when <see cref="FireNext"/> fires the earliest timer.</summary>
	private sealed class ManualTime : TimeProvider
	{
		private readonly Lock _lock = new();
		private readonly List<ManualTimer> _timers = [];
		private long _ticks;

		public override long TimestampFrequency => TimeSpan.TicksPerSecond;

		public override long GetTimestamp()
		{
			lock (_lock)
				return _ticks;
		}

		public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
		{
			var timer = new ManualTimer(this, callback, state);
			timer.Change(dueTime, period);
			return timer;
		}

		/// <summary>Moves to the earliest pending timer and fires it; <see langword="false"/> when none is pending.</summary>
		public bool FireNext()
		{
			ManualTimer? next;
			lock (_lock)
			{
				next = _timers.Where(t => t.Due is not null).OrderBy(t => t.Due).FirstOrDefault();
				if (next is null)
					return false;
				_ticks = Math.Max(_ticks, next.Due!.Value);
				next.Due = null;
			}

			next.Fire();
			return true;
		}

		/// <summary>Fires timers until <paramref name="run"/> completes, waiting for the scheduler to ask for the next one.</summary>
		public async Task<T> PumpAsync<T>(Task<T> run)
		{
			var deadline = DateTime.UtcNow.AddSeconds(30);
			while (!run.IsCompleted)
			{
				if (DateTime.UtcNow > deadline)
					throw new TimeoutException("The load run did not finish.");
				if (!FireNext())
					await Task.Delay(1);
			}

			return await run;
		}

		private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
		{
			public long? Due { get; set; }

			public bool Change(TimeSpan dueTime, TimeSpan period)
			{
				lock (owner._lock)
				{
					owner._timers.Remove(this);
					Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._ticks + dueTime.Ticks;
					if (Due is not null)
						owner._timers.Add(this);
				}

				return true;
			}

			public void Fire() => callback(state);

			public void Dispose()
			{
				lock (owner._lock)
					owner._timers.Remove(this);
			}

			public ValueTask DisposeAsync()
			{
				Dispose();
				return ValueTask.CompletedTask;
			}
		}
	}

	private static HttpLoadRequest Request(int arrival, string file, int status, int ms) =>
		new(arrival, file, "GET {{host}}/a", status, TimeSpan.FromMilliseconds(ms), null);

	[Test]
	public async Task AnArrivalThatFindsTheLimitReachedIsShedNotQueued()
	{
		var time = new ManualTime();
		var gate = new TaskCompletionSource();
		var seen = 0;
		var executed = new List<int>();
		var options = new HttpLoadOptions { Rps = 10, Concurrency = 1, Duration = TimeSpan.FromMilliseconds(500), TimeProvider = time };

		var result = await time.PumpAsync(
			HttpLoad.RunCoreAsync(
				["a.http"],
				options,
				async (arrival, _, _) =>
				{
					lock (executed)
						executed.Add(arrival);
					await gate.Task;
					return [Request(arrival, "a.http", 200, 7)];
				},
				// Every arrival is dispatched before the first run may finish, so "the limit is reached" holds for all of them.
				(_, _) =>
				{
					if (Interlocked.Increment(ref seen) == 5)
						gate.SetResult();
				},
				CancellationToken.None
			)
		);

		result.Offered.Should().Be(5);
		result.Started.Should().Be(1);
		result.Shed.Select(s => s.Arrival).Should().Equal(1, 2, 3, 4);
		result
			.Shed
			.Select(s => s.At)
			.Should()
			.Equal(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(400));
		executed.Should().Equal([0], "a shed arrival is dropped, so it never runs later");
		result.Requests.Should().ContainSingle();
	}

	[Test]
	public async Task ArrivalsComeOnTheScheduleWhateverTheServerDoes()
	{
		var time = new ManualTime();
		var options = new HttpLoadOptions { Rps = 10, Concurrency = 100, Duration = TimeSpan.FromSeconds(2), TimeProvider = time };

		var result = await time.PumpAsync(
			HttpLoad.RunCoreAsync(
				["a.http"],
				options,
				(arrival, _, _) => Task.FromResult<IReadOnlyList<HttpLoadRequest>>([Request(arrival, "a.http", 200, 1)]),
				null,
				CancellationToken.None
			)
		);

		result.Offered.Should().Be(20);
		result.Shed.Should().BeEmpty();
		result.Requests.Should().HaveCount(20);
		result.Requests.Select(r => r.Arrival).Should().Equal(Enumerable.Range(0, 20), "results are in arrival order");
		result.Elapsed.Should().Be(TimeSpan.FromMilliseconds(1900), "the last arrival is due at 19/10 s, and the run ends when it has finished");
	}

	[Test]
	public async Task SeveralFilesAreUsedRoundRobin()
	{
		var time = new ManualTime();
		var options = new HttpLoadOptions { Rps = 10, Concurrency = 100, Duration = TimeSpan.FromMilliseconds(500), TimeProvider = time };
		string[] files = ["a.http", "b.http", "c.http"];

		var result = await time.PumpAsync(
			HttpLoad.RunCoreAsync(
				files,
				options,
				(arrival, index, _) => Task.FromResult<IReadOnlyList<HttpLoadRequest>>([Request(arrival, files[index], 200, 1)]),
				null,
				CancellationToken.None
			)
		);

		result.Requests.Select(r => r.File).Should().Equal("a.http", "b.http", "c.http", "a.http", "b.http");
	}

	[Test]
	public void PercentilesAreNearestRank()
	{
		var hundred = HttpLoadLatency.Of(Enumerable.Range(1, 100).Reverse().Select(ms => TimeSpan.FromMilliseconds(ms)));
		hundred.Should().Be(
			new HttpLoadLatency(
				100,
				TimeSpan.FromMilliseconds(50),
				TimeSpan.FromMilliseconds(90),
				TimeSpan.FromMilliseconds(99),
				TimeSpan.FromMilliseconds(100)
			)
		);

		var two = HttpLoadLatency.Of([TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(10)]);
		two.Should().Be(
			new HttpLoadLatency(2, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20))
		);

		HttpLoadLatency.Of([]).Should().Be(new HttpLoadLatency(0, default, default, default, default));
	}

	[Test]
	public void TheReportNamesShedStatusesAndPercentiles()
	{
		var options = new HttpLoadOptions { Rps = 4, Concurrency = 2, Duration = TimeSpan.FromSeconds(1) };
		var result = new HttpLoadResult(
			options,
			4,
			[
				Request(0, "a.http", 200, 10),
				Request(1, "a.http", 200, 30),
				new HttpLoadRequest(1, "a.http", "GET {{host}}/b", 503, TimeSpan.FromMilliseconds(2500), null),
				new HttpLoadRequest(1, "a.http", "GET {{host}}/c", null, TimeSpan.FromMilliseconds(5), "GET {{host}}/c: connection refused"),
			],
			[new HttpLoadShed(3, "a.http", TimeSpan.FromMilliseconds(750))],
			TimeSpan.FromMilliseconds(2750)
		);

		result
			.Render()
			.Should()
			.Be(
				"""
			load: 4 arrivals/s for 1s, concurrency 2
			arrivals: 4 offered, 3 started, 1 shed (25%), finished after 2.75s
			requests: 4, status: 200 x2, 503 x1, failed 1
			latency: p50 10ms, p90 2.5s, p99 2.5s, max 2.5s
			  a.http: GET {{host}}/a: 2 requests, 200 x2, p50 10ms, p90 30ms, p99 30ms, max 30ms
			  a.http: GET {{host}}/b: 1 requests, 503 x1, p50 2.5s, p90 2.5s, p99 2.5s, max 2.5s
			  a.http: GET {{host}}/c: 1 requests, no status, 1 failed, p50 5ms, p90 5ms, p99 5ms, max 5ms
			failure: GET {{host}}/c: connection refused

			""".ReplaceLineEndings(
					"\n"
				)
			);
	}

	[Test]
	[Arguments(0.0, 1, 1000)]
	[Arguments(double.NaN, 1, 1000)]
	[Arguments(1.0, 0, 1000)]
	[Arguments(1.0, 1, 0)]
	public async Task OutOfRangeOptionsAreRefused(double rps, int concurrency, int milliseconds)
	{
		var options = new HttpLoadOptions { Rps = rps, Concurrency = concurrency, Duration = TimeSpan.FromMilliseconds(milliseconds) };

		var act = () => HttpLoad.RunAsync(["a.http"], options);

		await act.Should().ThrowAsync<ArgumentException>();
	}

	[Test]
	public async Task RunsFilesAgainstARealServerWithAStatusAndATimePerRequest()
	{
		using var folder = new TempFolder();
		var file = folder.Write("shop.http", "GET {{host}}/api/catalog\n\n###\n\nGET {{host}}/api/missing\n");
		var options = new HttpLoadOptions
		{
			Rps = 20,
			Concurrency = 10,
			Duration = TimeSpan.FromMilliseconds(250),
			Run = new HttpFileSnapshotOptions { Variables = new Dictionary<string, string> { ["host"] = TestServer.Shared.Host } },
		};

		var result = await HttpLoad.RunAsync([file], options);

		// Which arrivals were shed depends on the machine; what the ones that ran did does not.
		result.Offered.Should().Be(5);
		result.Started.Should().BeGreaterThan(0);
		result.Requests.Should().HaveCount(result.Started * 2);
		result.Requests.Where(r => r.Request.EndsWith("/api/catalog", StringComparison.Ordinal)).Should().OnlyContain(r => r.Status == 200);
		result.Requests.Where(r => r.Request.EndsWith("/api/missing", StringComparison.Ordinal)).Should().OnlyContain(r => r.Status == 404);
		result.Requests.Should().OnlyContain(r => r.Elapsed > TimeSpan.Zero && r.Error == null && r.File == file);
		result.Latency.Count.Should().Be(result.Requests.Count);
		result.Latency.Max.Should().BeGreaterThanOrEqualTo(result.Latency.P50);
	}

	[Test]
	public async Task AnUnreachableServerIsAFailedRequestWithNoStatus()
	{
		using var folder = new TempFolder();
		var file = folder.Write("down.http", "GET {{host}}/api/catalog\n");
		var options = new HttpLoadOptions
		{
			Rps = 10,
			Concurrency = 5,
			Duration = TimeSpan.FromMilliseconds(100),
			Run = new HttpFileSnapshotOptions { Variables = new Dictionary<string, string> { ["host"] = $"http://localhost:{TestServer.RefusedPort}" } },
		};

		var result = await HttpLoad.RunAsync([file], options);

		result.Requests.Should().NotBeEmpty().And.OnlyContain(r => r.Status == null && r.Failed);
		result.Failures.Should().HaveCount(result.Requests.Count);
		result.StatusCounts.Should().BeEmpty();
	}

	[Test]
	public async Task EveryEachCaseAndEveryContinuedFailureIsARequestOfItsOwn()
	{
		using var folder = new TempFolder();
		var file = folder.Write(
			"cases.http",
			"# @continue-on-failure\n# @each n in a, b\n# @expect status 201\nGET {{host}}/api/catalog?n={{n}}\n\n###\nGET {{host}}/api/catalog\n"
		);
		var options = new HttpLoadOptions
		{
			Rps = 10,
			Concurrency = 5,
			Duration = TimeSpan.FromMilliseconds(200),
			Run = new HttpFileSnapshotOptions { Variables = new Dictionary<string, string> { ["host"] = TestServer.Shared.Host } },
		};

		var result = await HttpLoad.RunAsync([file], options);

		result.Started.Should().BeGreaterThan(0);
		result.Requests.Should().HaveCount(result.Started * 3, "two cases and the request after them, each reported");
		result.Failures.Should().HaveCount(result.Started * 2).And.OnlyContain(r => r.Status == 200);
		result
			.Failures
			.Select(r => r.Request)
			.Distinct()
			.Should()
			.HaveCount(2)
			.And
			.OnlyContain(r => r.Contains("[n=a]", StringComparison.Ordinal) || r.Contains("[n=b]", StringComparison.Ordinal));
		result.Requests.Where(r => !r.Failed).Should().OnlyContain(r => r.Request.EndsWith("/api/catalog", StringComparison.Ordinal));
	}

	[Test]
	public async Task ARequestThatBreaksItsExpectationKeepsItsStatus()
	{
		using var folder = new TempFolder();
		var file = folder.Write("expect.http", "# @expect status 201\nGET {{host}}/api/catalog\n");
		var options = new HttpLoadOptions
		{
			Rps = 10,
			Concurrency = 5,
			Duration = TimeSpan.FromMilliseconds(100),
			Run = new HttpFileSnapshotOptions { Variables = new Dictionary<string, string> { ["host"] = TestServer.Shared.Host } },
		};

		var result = await HttpLoad.RunAsync([file], options);

		result.Requests.Should().NotBeEmpty().And.OnlyContain(r => r.Status == 200 && r.Failed);
	}

	private sealed class Cli
	{
		public TestProject P { get; } = new();
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();
		public List<(IReadOnlyList<string> Files, HttpLoadOptions Options)> Loaded { get; } = [];
		public HttpLoadResult Result { get; set; } = new(new HttpLoadOptions(), 0, [], [], TimeSpan.Zero);

		public Cli()
		{
			P.Fs.AddFile(P.Fs.Path.Combine(P.Project.Directory, "http", "shop.http"), new MockFileData("GET {{host}}/a\n"));
			P.Fs.AddFile(P.Fs.Path.Combine(P.Project.Directory, "http", "basket.http"), new MockFileData("GET {{host}}/b\n"));
		}

		public Task<int> Invoke(
			string[] patterns,
			double rps = 5,
			int concurrency = 2,
			string duration = "3s",
			string? results = null,
			string? env = null,
			string[]? vars = null,
			bool readOnly = false
		) =>
			new HttpCli(P.Fs, P.Project.Directory, Out, Err, (file, _, _) => Task.FromResult(new HttpTranscript(file, "", null)), _ => null, (
				files,
				options,
				_
			) =>
			{
				Loaded.Add((files, options));
				return Task.FromResult(Result);
			}).LoadAsync(patterns, rps, concurrency, duration, CancellationToken.None, env, vars, results, readOnly);
	}

	[Test]
	public async Task TheCliPassesRateConcurrencyDurationAndFilesToTheRunner()
	{
		var cli = new Cli();

		var exit = await cli.Invoke(["http/*.http"], rps: 12.5, concurrency: 4, duration: "500ms", env: "dev", vars: ["host=http://x"], readOnly: true);

		exit.Should().Be(0);
		var (files, options) = cli.Loaded.Should().ContainSingle().Subject;
		files.Select(f => cli.P.Fs.Path.GetFileName(f)).Should().Equal("basket.http", "shop.http");
		options.Rps.Should().Be(12.5);
		options.Concurrency.Should().Be(4);
		options.Duration.Should().Be(TimeSpan.FromMilliseconds(500));
		options.Run.Environment.Should().Be("dev");
		options.Run.Variables.Should().Equal(new Dictionary<string, string> { ["host"] = "http://x" });
		options.Run.ReadOnly.Should().BeTrue();
		cli.Out.ToString().Should().StartWith("load: 1 arrivals/s");
	}

	[Test]
	[Arguments("1.5", 1500)]
	[Arguments("30s", 30000)]
	[Arguments("250ms", 250)]
	[Arguments("2m", 120000)]
	[Arguments("1h", 3600000)]
	public void DurationsParse(string text, int milliseconds)
	{
		HttpCli.TryParseDuration(text, out var span).Should().BeTrue();
		span.Should().Be(TimeSpan.FromMilliseconds(milliseconds));
	}

	[Test]
	[Arguments("")]
	[Arguments("fast")]
	[Arguments("0s")]
	[Arguments("-1s")]
	[Arguments("ms")]
	public void BadDurationsAreRefused(string text) => HttpCli.TryParseDuration(text, out _).Should().BeFalse();

	[Test]
	public async Task TheCliRefusesBadUsageWithExitCodeTwoAndRunsNothing()
	{
		var cli = new Cli();

		(await cli.Invoke([])).Should().Be(2);
		(await cli.Invoke(["http/shop.http"], duration: "soon")).Should().Be(2);
		(await cli.Invoke(["http/shop.http"], rps: 0)).Should().Be(2);
		(await cli.Invoke(["http/shop.http"], concurrency: 0)).Should().Be(2);
		(await cli.Invoke(["http/shop.http"], vars: ["nope"])).Should().Be(2);
		(await cli.Invoke(["http/none.http"])).Should().Be(2);

		cli.Loaded.Should().BeEmpty();
		cli.Err.ToString().Should().Contain("--duration 'soon'").And.Contain("no .http file matches 'http/none.http'");
	}

	[Test]
	public async Task OnlyFailedRequestsFailTheRunNotShedArrivalsOrErrorStatuses()
	{
		var options = new HttpLoadOptions { Rps = 2, Concurrency = 1, Duration = TimeSpan.FromSeconds(1) };
		var cli = new Cli
		{
			Result = new HttpLoadResult(
				options,
				2,
				[Request(0, "a.http", 500, 3)],
				[new HttpLoadShed(1, "a.http", TimeSpan.FromMilliseconds(500))],
				TimeSpan.FromSeconds(1)
			),
		};
		(await cli.Invoke(["http/shop.http"])).Should().Be(0);

		cli.Result = new HttpLoadResult(
			options,
			1,
			[new HttpLoadRequest(0, "a.http", "GET /a", null, TimeSpan.FromMilliseconds(3), "refused")],
			[],
			TimeSpan.FromSeconds(1)
		);
		(await cli.Invoke(["http/shop.http"])).Should().Be(1);
	}

	[Test]
	public async Task TheResultsFileHasALinePerRequestAndPerShedArrival()
	{
		var options = new HttpLoadOptions { Rps = 2, Concurrency = 1, Duration = TimeSpan.FromSeconds(1) };
		var cli = new Cli();
		var shop = cli.P.Fs.Path.Combine(cli.P.Project.Directory, "http", "shop.http");
		cli.Result = new HttpLoadResult(
			options,
			2,
			[Request(0, shop, 200, 12), new HttpLoadRequest(0, shop, "GET {{host}}/b", null, TimeSpan.FromMilliseconds(3), "refused")],
			[new HttpLoadShed(1, shop, TimeSpan.FromMilliseconds(500))],
			TimeSpan.FromSeconds(1)
		);

		var exit = await cli.Invoke(["http/shop.http"], results: "out/load.jsonl");

		exit.Should().Be(1);
		var path = cli.P.Fs.Path.Combine(cli.P.Project.Directory, "out", "load.jsonl");
		cli
			.P
			.Fs
			.File
			.ReadAllText(path)
			.Should()
			.Be(
				"""
			{"arrival":0,"file":"http/shop.http","request":"GET {{host}}/a","status":200,"elapsedMs":12,"error":null}
			{"arrival":0,"file":"http/shop.http","request":"GET {{host}}/b","status":null,"elapsedMs":3,"error":"refused"}
			{"arrival":1,"file":"http/shop.http","shed":true,"atMs":500}

			""".ReplaceLineEndings(
					"\n"
				)
			);
		cli.Out.ToString().Should().Contain("Wrote 3 line(s) to out/load.jsonl.");
	}

	private sealed class TempFolder : IDisposable
	{
		private readonly string _path = Directory.CreateTempSubdirectory("snap-load").FullName;

		public string Write(string name, string text)
		{
			var file = Path.Combine(_path, name);
			File.WriteAllText(file, text);
			return file;
		}

		public void Dispose() => Directory.Delete(_path, true);
	}
}
