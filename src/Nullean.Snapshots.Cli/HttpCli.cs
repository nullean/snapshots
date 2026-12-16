using System.IO.Abstractions;
using System.Text.RegularExpressions;
using Nullean.Argh;
using Nullean.HttpFileParser;
using Nullean.Snapshots.Differences;
using Nullean.Snapshots.Http;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// <c>snap http run</c>: runs <c>.http</c> files and compares their transcripts with the verified snapshots, as a test
/// would. It writes received files like a test, but never accepts and never writes the run manifest: a run of some
/// files would make every other snapshot look orphaned.
/// </summary>
/// <param name="fileSystem">The file system, a mock in tests.</param>
/// <param name="root">The folder files and globs are relative to.</param>
/// <param name="output">Where results go.</param>
/// <param name="error">Where usage and parse errors go.</param>
/// <param name="run">Runs one <c>.http</c> file with its options; the runner's own client in the CLI, a fake in tests.</param>
/// <param name="getVariable">Reads environment variables.</param>
/// <param name="load">Runs a load over <c>.http</c> files; <see cref="HttpLoad.RunAsync"/> in the CLI, a fake in tests.</param>
internal sealed class HttpCli(
	IFileSystem fileSystem,
	string root,
	TextWriter output,
	TextWriter error,
	Func<string, HttpFileSnapshotOptions, CancellationToken, Task<HttpTranscript>> run,
	Func<string, string?> getVariable,
	Func<IReadOnlyList<string>, HttpLoadOptions, CancellationToken, Task<HttpLoadResult>>? load = null
)
{
	private readonly string _root = fileSystem.Path.TrimEndingDirectorySeparator(fileSystem.Path.GetFullPath(root));

	public async Task<int> RunAsync(
		IReadOnlyList<string> patterns,
		string? environment,
		IReadOnlyList<string>? variables,
		CancellationToken cancellationToken,
		IReadOnlyList<string>? headers = null,
		string? variant = null,
		string? transcript = null,
		bool readOnly = false,
		IReadOnlyList<string>? allow = null,
		IReadOnlyList<string>? writePath = null,
		IReadOnlyList<string>? writeField = null,
		string? junit = null,
		bool? githubActions = null,
		string? project = null,
		IReadOnlyList<string>? denyPattern = null
	)
	{
		if (patterns.Count == 0)
		{
			error.WriteLine("Error: name the .http files to run: files or globs such as 'http/**/*.http'.");
			return ExitCode.Usage;
		}

		if (!JourneyCli.TryParseTranscript(transcript, out var mode, out var problem, allowShape: true) || !JourneyCli.TryCheckVariant(variant, out problem))
		{
			error.WriteLine(problem);
			return ExitCode.Usage;
		}

		var values = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var variable in variables ?? [])
		{
			var equals = variable.IndexOf('=', StringComparison.Ordinal);
			if (equals <= 0)
			{
				error.WriteLine($"Error: --var '{variable}' is not name=value.");
				return ExitCode.Usage;
			}

			values[variable[..equals].Trim()] = variable[(equals + 1)..];
		}

		if (!TryBuildScope(allow, writePath, writeField, [], out var scope, out problem) || !TryBuildOracle(denyPattern, out var oracle, out problem))
		{
			error.WriteLine(problem);
			return ExitCode.Usage;
		}

		var (files, missing) = Expand(patterns);
		foreach (var pattern in missing)
			error.WriteLine($"Error: no .http file matches '{pattern}'.");
		if (missing.Count > 0)
			return ExitCode.Usage;

		if (getVariable(SnapshotEnvironment.AcceptVariable) is { Length: > 0 })
			error.WriteLine(
				$"{SnapshotEnvironment.AcceptVariable} is ignored: 'snap http run' never accepts. Review with 'snap review' or accept with 'snap accept'."
			);

		// No test identity, no manifest flush, and the accept variable hidden: comparing is all this does. The project is
		// always the one holding the .http file, found by walking up to its csproj, never this process's assembly.
		var projects = new SnapshotProjectResolver(fileSystem);
		if (!JourneyCli.TryAnchor(fileSystem, _root, projects, project, out var anchor, out problem))
		{
			error.WriteLine(problem);
			return ExitCode.Usage;
		}
		var engine = new SnapshotEngine(
			fileSystem,
			k => k == SnapshotEnvironment.AcceptVariable ? null : getVariable(k),
			() => null,
			(site, _) => JourneyCli.WithArtifactsReceived(fileSystem, anchor ?? projects.FromCallerFile(site.FilePath))
		);
		var options = new HttpFileSnapshotOptions
		{
			Environment = environment,
			Variables = values,
			Headers = headers ?? [],
			Transcript = mode,
			Variant = variant,
			ReadOnly = readOnly,
			Scope = scope,
			Oracle = oracle
		};
		var report = new CiReport(fileSystem, _root, output, error, getVariable, junit, githubActions, HttpChecks.Spec, "snap http run");
		var exit = ExitCode.Ok;
		foreach (var file in files)
		{
			var display = fileSystem.Path.GetRelativePath(_root, file).Replace('\\', '/');
			HttpTranscript recorded;
			try
			{
				recorded = await run(file, options, cancellationToken).ConfigureAwait(false);
			}
			catch (HttpFileParseException e)
			{
				error.WriteLine(e.Message);
				report.Add(HttpChecks.ParseErrors(display, file, e, p => fileSystem.Path.GetRelativePath(_root, p).Replace('\\', '/')));
				exit = Math.Max(exit, ExitCode.Usage);
				continue;
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				// The file, its environment file or user secrets could not be read: not the server's doing.
				error.WriteLine($"Error: {display}: {e.Message}");
				report.Add([HttpChecks.NotRead(display, file, e.Message)]);
				exit = Math.Max(exit, ExitCode.Io);
				continue;
			}

			var compared = mode == TranscriptMode.Off
				? new SnapshotResult(true, null, string.Empty, string.Empty, string.Empty)
				: engine.MatchFile(recorded.Text, HttpFileSnapshot.Format, file, null, null, variant);
			var result = HttpFileSnapshot.WithFailure(recorded, compared);
			report.Add(HttpChecks.Run(display, file, recorded, compared));
			foreach (var fault in recorded.KnownFaults)
				output.WriteLine($"known fault   {fault}");
			if (result.Passed)
				output.WriteLine(mode == TranscriptMode.Off ? $"ok   {display} (transcript off)" : $"ok   {result.Key}");
			else
			{
				output.WriteLine(result.FailureMessage);
				output.WriteLine();
				exit = Math.Max(exit, ExitCode.Pending);
			}
		}

		return report.Finish(exit);
	}

	/// <summary>
	/// <c>snap http compare</c>: runs each <c>.http</c> file against the baseline site and the target, and compares the two
	/// under the file's <c>.differences</c> rules. By default both are written as shapes, so only added, dropped or
	/// retyped properties differ; <paramref name="values"/> compares values too.
	/// </summary>
	public async Task<int> CompareAsync(
		IReadOnlyList<string> patterns,
		string? baseline,
		string? target,
		CancellationToken cancellationToken,
		string? baselineEnvironment = null,
		string? targetEnvironment = null,
		IReadOnlyList<string>? variables = null,
		IReadOnlyList<string>? headers = null,
		string hostVariable = "host",
		bool values = false,
		bool reuseBaseline = false,
		string? record = null,
		string? prune = null,
		bool readOnly = false,
		IReadOnlyList<string>? allow = null,
		IReadOnlyList<string>? writePath = null,
		IReadOnlyList<string>? writeField = null,
		string? junit = null,
		bool? githubActions = null,
		string? project = null,
		IReadOnlyList<string>? denyPattern = null,
		SiteReportOptions? page = null
	)
	{
		SiteReportSession? session = null;
		if (page is not null)
		{
			session = SiteReportSession.Open(page, fileSystem, _root, output, error, out var usage);
			if (session is null)
				return usage;
		}

		if (patterns.Count == 0)
		{
			error.WriteLine("Error: name the .http files to compare: files or globs such as 'http/**/*.http'.");
			return ExitCode.Usage;
		}

		if (
			!JourneyCli.TryParseSite("--baseline", baseline, out var baselineUri, out var problem) ||
			!JourneyCli.TryParseSite("--target", target, out var targetUri, out problem)
		)
		{
			error.WriteLine(problem);
			return ExitCode.Usage;
		}

		// With a host allow-list, the two sites being compared are always allowed on top of it.
		if (
			!TryBuildScope(allow, writePath, writeField, [baselineUri!.Host, targetUri!.Host], out var scope, out problem) ||
			!TryBuildOracle(denyPattern, out var oracle, out problem)
		)
		{
			error.WriteLine(problem);
			return ExitCode.Usage;
		}

		var shared = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var variable in variables ?? [])
		{
			var equals = variable.IndexOf('=', StringComparison.Ordinal);
			if (equals <= 0)
			{
				error.WriteLine($"Error: --var '{variable}' is not name=value.");
				return ExitCode.Usage;
			}

			shared[variable[..equals].Trim()] = variable[(equals + 1)..];
		}

		var (files, missing) = Expand(patterns);
		foreach (var pattern in missing)
			error.WriteLine($"Error: no .http file matches '{pattern}'.");
		if (missing.Count > 0)
			return ExitCode.Usage;

		var projects = new SnapshotProjectResolver(fileSystem);
		if (!JourneyCli.TryAnchor(fileSystem, _root, projects, project, out var anchor, out problem))
		{
			error.WriteLine(problem);
			return ExitCode.Usage;
		}
		var engine = new SnapshotEngine(
			fileSystem,
			k => k == SnapshotEnvironment.AcceptVariable ? null : getVariable(k),
			() => null,
			(site, _) => JourneyCli.WithArtifactsReceived(fileSystem, anchor ?? projects.FromCallerFile(site.FilePath))
		);
		// `{name}` in --record and --prune is the file's name, so each .http file keeps its own file of differences.
		string? RulesFile(string? path, string httpFile) =>
			path is null
				? null
				: fileSystem.Path.GetFullPath(
					fileSystem.Path.Combine(_root, path.Replace("{name}", fileSystem.Path.GetFileNameWithoutExtension(httpFile), StringComparison.Ordinal))
				);

		var report = new CiReport(fileSystem, _root, output, error, getVariable, junit, githubActions, HttpChecks.CompareSpec, "snap http compare");
		var exit = ExitCode.Ok;
		foreach (var file in files)
		{
			var display = fileSystem.Path.GetRelativePath(_root, file).Replace('\\', '/');
			var store = new SiteStore(
				text => engine.SeedBaseline(text, HttpFileSnapshot.Format.Extension, file, null),
				() => engine.ReadBaseline(HttpFileSnapshot.Format.Extension, file, null),
				(text, compare) => engine.CompareSites(text, HttpFileSnapshot.Format, HttpRuleTargets.Instance, file, compare)
			);
			var options = new HttpCompareOptions
			{
				Baseline = baselineUri,
				Target = targetUri,
				BaselineEnvironment = baselineEnvironment,
				TargetEnvironment = targetEnvironment,
				HostVariable = hostVariable,
				Values = values,
				ReuseBaseline = reuseBaseline,
				Record = RulesFile(record, file),
				Prune = RulesFile(prune, file),
				Run = new HttpFileSnapshotOptions { Variables = shared, Headers = headers ?? [], ReadOnly = readOnly, Scope = scope, Oracle = oracle },
			};
			SiteComparisonResult result;
			var started = System.Diagnostics.Stopwatch.GetTimestamp();
			try
			{
				result = await HttpFileSnapshot.CompareCoreAsync(file, options, run, store, cancellationToken).ConfigureAwait(false);
			}
			catch (HttpFileParseException e)
			{
				error.WriteLine(e.Message);
				report.Add(HttpChecks.ParseErrors(display, file, e, p => fileSystem.Path.GetRelativePath(_root, p).Replace('\\', '/')));
				exit = Math.Max(exit, ExitCode.Usage);
				continue;
			}
			catch (Exception e) when (e is ExpectedDifferencesException or InvalidOperationException)
			{
				error.WriteLine(e.Message);
				report.Add([HttpChecks.NotRead(display, file, e.Message, "compare")]);
				exit = Math.Max(exit, ExitCode.Usage);
				continue;
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				error.WriteLine($"Error: {display}: {e.Message}");
				report.Add([HttpChecks.NotRead(display, file, e.Message, "compare")]);
				exit = Math.Max(exit, ExitCode.Io);
				continue;
			}

			report.Add([HttpChecks.Compare(display, file, result, System.Diagnostics.Stopwatch.GetElapsedTime(started))]);

			if (!result.Passed)
				session?.Add(
					new SiteJourneyResult(
						display,
						result.FailureMessage,
						result.BaselinePath,
						result.TargetPath ?? string.Empty,
						[],
						string.Empty,
						string.Empty,
						"responses",
						"http"
					)
				);
			if (result.Recorded.Count > 0)
				output.WriteLine(
					$"Recorded {result.Recorded.Count} rule(s) for {display} in {fileSystem.Path.GetRelativePath(_root, RulesFile(record, file)!).Replace('\\', '/')}."
				);
			if (result.Passed)
				output.WriteLine($"ok   {display} ({result.Application.Explained.Count} expected difference(s))");
			else
			{
				output.WriteLine(result.FailureMessage);
				output.WriteLine();
				exit = Math.Max(exit, ExitCode.Pending);
			}
		}

		var finished = report.Finish(exit, targetUri!.ToString());
		if (session is null)
			return finished;
		var delivered = await session.FinishAsync(cancellationToken).ConfigureAwait(false);
		return finished == ExitCode.Ok ? delivered : finished;
	}

	/// <summary>
	/// <c>snap http load</c>: arrivals at <paramref name="rps"/> a second for <paramref name="duration"/>, each running one
	/// file (round-robin over several), at most <paramref name="concurrency"/> in flight; the rest are shed. Prints the
	/// summary and, with <paramref name="results"/>, writes every request as a JSON line.
	/// </summary>
	public async Task<int> LoadAsync(
		IReadOnlyList<string> patterns,
		double rps,
		int concurrency,
		string duration,
		CancellationToken cancellationToken,
		string? environment = null,
		IReadOnlyList<string>? variables = null,
		string? results = null,
		bool readOnly = false,
		string? junit = null,
		bool? githubActions = null
	)
	{
		if (patterns.Count == 0)
		{
			error.WriteLine("Error: name the .http files to load: files or globs such as 'http/**/*.http'.");
			return ExitCode.Usage;
		}

		if (!TryParseDuration(duration, out var span))
		{
			error.WriteLine($"Error: --duration '{duration}' is not a duration such as 30s, 500ms, 2m or 1h.");
			return ExitCode.Usage;
		}

		if (!(rps > 0) || double.IsInfinity(rps))
		{
			error.WriteLine("Error: --rps must be above 0.");
			return ExitCode.Usage;
		}

		if (concurrency < 1)
		{
			error.WriteLine("Error: --concurrency must be at least 1.");
			return ExitCode.Usage;
		}

		var values = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var variable in variables ?? [])
		{
			var equals = variable.IndexOf('=', StringComparison.Ordinal);
			if (equals <= 0)
			{
				error.WriteLine($"Error: --var '{variable}' is not name=value.");
				return ExitCode.Usage;
			}

			values[variable[..equals].Trim()] = variable[(equals + 1)..];
		}

		var (files, missing) = Expand(patterns);
		foreach (var pattern in missing)
			error.WriteLine($"Error: no .http file matches '{pattern}'.");
		if (missing.Count > 0)
			return ExitCode.Usage;

		var options = new HttpLoadOptions
		{
			Rps = rps,
			Concurrency = concurrency,
			Duration = span,
			Run = new HttpFileSnapshotOptions { Environment = environment, Variables = values, ReadOnly = readOnly },
		};
		var report = new CiReport(fileSystem, _root, output, error, getVariable, junit, githubActions, HttpChecks.Spec, "snap http load");

		string Display(string file) => fileSystem.Path.GetRelativePath(_root, file).Replace('\\', '/');

		HttpLoadResult result;
		try
		{
			result = await (load ?? HttpLoad.RunAsync)(files, options, cancellationToken).ConfigureAwait(false);
		}
		catch (HttpFileParseException e)
		{
			error.WriteLine(e.Message);
			report.Add(HttpChecks.ParseErrors(Display(e.Errors[0].Path), e.Errors[0].Path, e, Display));
			return report.Finish(ExitCode.Usage);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			error.WriteLine($"Error: {e.Message}");
			report.Add([HttpChecks.NotRead(Display(files[0]), files[0], e.Message, "load")]);
			return report.Finish(ExitCode.Io);
		}

		output.Write(result.Render(Display));
		var exit = ExitCode.Ok;
		if (results is not null)
		{
			var path = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(_root, results));
			try
			{
				if (fileSystem.Path.GetDirectoryName(path) is { Length: > 0 } folder)
					fileSystem.Directory.CreateDirectory(folder);
				fileSystem.File.WriteAllText(path, ResultLines(result));
				output.WriteLine($"Wrote {result.Requests.Count + result.Shed.Count} line(s) to {results}.");
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				error.WriteLine($"Error: {results}: {e.Message}");
				exit = ExitCode.Io;
			}
		}

		// Shed arrivals and error statuses are what a load run measures; only requests that could not complete fail it.
		if (exit == ExitCode.Ok && result.Failures.Any())
			exit = ExitCode.Pending;
		report.Add(HttpChecks.Load(result, Display));
		return report.Finish(exit, null, result.Render(Display));
	}

	/// <summary>One JSON object per request and per shed arrival: <c>arrival</c>, <c>file</c>, <c>request</c>, <c>status</c>, <c>elapsedMs</c>, <c>error</c>; a shed arrival has <c>"shed":true</c> and <c>atMs</c>.</summary>
	internal string ResultLines(HttpLoadResult result)
	{
		var text = new System.Text.StringBuilder();

		string Name(string file) => fileSystem.Path.GetRelativePath(_root, file).Replace('\\', '/');

		void Line(Action<System.Text.Json.Utf8JsonWriter> write)
		{
			using var stream = new MemoryStream();
			using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
			{
				writer.WriteStartObject();
				write(writer);
				writer.WriteEndObject();
			}

			text.Append(System.Text.Encoding.UTF8.GetString(stream.ToArray())).Append('\n');
		}

		foreach (var r in result.Requests)
			Line(w =>
			{
				w.WriteNumber("arrival", r.Arrival);
				w.WriteString("file", Name(r.File));
				w.WriteString("request", r.Request);
				if (r.Status is { } status)
					w.WriteNumber("status", status);
				else
					w.WriteNull("status");
				w.WriteNumber("elapsedMs", Math.Round(r.Elapsed.TotalMilliseconds, 3));
				if (r.Error is null)
					w.WriteNull("error");
				else
					w.WriteString("error", r.Error);
			});
		foreach (var s in result.Shed)
			Line(w =>
			{
				w.WriteNumber("arrival", s.Arrival);
				w.WriteString("file", Name(s.File));
				w.WriteBoolean("shed", true);
				w.WriteNumber("atMs", Math.Round(s.At.TotalMilliseconds, 3));
			});
		return text.ToString();
	}

	/// <summary>A duration such as <c>30s</c>, <c>500ms</c>, <c>2m</c> or <c>1h</c>; a bare number is seconds.</summary>
	internal static bool TryParseDuration(string? text, out TimeSpan span)
	{
		span = default;
		if (string.IsNullOrWhiteSpace(text))
			return false;
		text = text.Trim();
		var (digits, unit) = text.EndsWith("ms", StringComparison.OrdinalIgnoreCase)
			? (text[..^2], 0.001)
			: text[^1] switch
			{
				's' or 'S' => (text[..^1], 1.0),
				'm' or 'M' => (text[..^1], 60.0),
				'h' or 'H' => (text[..^1], 3600.0),
				_ => (text, 1.0),
			};
		if (
			!double.TryParse(digits, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) ||
			!(number > 0) || double.IsInfinity(number)
		)
			return false;
		var seconds = number * unit;
		if (seconds > TimeSpan.MaxValue.TotalSeconds)
			return false;
		span = TimeSpan.FromSeconds(seconds);
		return true;
	}

	/// <summary>Files as given, or every <c>*.http</c> below the root a glob matches, sorted.</summary>
	/// <summary>
	/// The scope of <c>--allow</c>, <c>--write-path</c> and <c>--write-field</c>; <see langword="null"/> when none is given.
	/// <paramref name="siteHosts"/> are allowed on top of <paramref name="allow"/>, but only when it is given.
	/// </summary>
	private static bool TryBuildScope(
		IReadOnlyList<string>? allow,
		IReadOnlyList<string>? writePath,
		IReadOnlyList<string>? writeField,
		IReadOnlyList<string> siteHosts,
		out HttpRunScope? scope,
		out string? problem
	)
	{
		scope = null;
		problem = null;
		var fields = new List<HttpFieldScope>();
		foreach (var text in writeField ?? [])
		{
			if (!HttpFieldScope.TryParse(text, out var field, out var why))
			{
				problem = $"Error: --write-field {why}";
				return false;
			}
			fields.Add(field!);
		}

		if ((allow?.Count ?? 0) == 0 && (writePath?.Count ?? 0) == 0 && fields.Count == 0)
			return true;
		scope = new HttpRunScope { Hosts = (allow?.Count ?? 0) == 0 ? [] : [.. allow!, .. siteHosts], WritePaths = writePath ?? [], WriteFields = fields, };
		return true;
	}

	/// <summary>
	/// The run-level check of <c>--deny-pattern</c>: an oracle that fails any response whose body matches one of the regular
	/// expressions. The reason names the pattern and never quotes the body, which is what must not leak.
	/// <see langword="null"/> when none is given.
	/// </summary>
	private static bool TryBuildOracle(IReadOnlyList<string>? denyPattern, out Func<HttpFileExchange, string?>? oracle, out string? problem)
	{
		oracle = null;
		problem = null;
		if ((denyPattern?.Count ?? 0) == 0)
			return true;
		var patterns = new List<Regex>();
		foreach (var text in denyPattern!)
		{
			try
			{
				patterns.Add(new Regex(text, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5)));
			}
			catch (ArgumentException e)
			{
				problem = $"Error: --deny-pattern '{text}' is not a regular expression: {e.Message}";
				return false;
			}
		}

		oracle = exchange =>
		{
			var body = exchange.Response.BodyText;
			foreach (var pattern in patterns)
			{
				try
				{
					if (pattern.IsMatch(body))
						return $"the response body matches --deny-pattern '{pattern}'";
				}
				catch (RegexMatchTimeoutException)
				{
					return $"matching --deny-pattern '{pattern}' against the response body timed out";
				}
			}

			return null;
		};
		return true;
	}

	private (List<string> Files, List<string> Missing) Expand(IReadOnlyList<string> patterns)
	{
		var files = new List<string>();
		var missing = new List<string>();
		List<string>? all = null;
		foreach (var pattern in patterns)
		{
			if (!SnapCli.IsGlob(pattern))
			{
				var path = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(_root, pattern));
				if (fileSystem.File.Exists(path))
					files.Add(path);
				else
					missing.Add(pattern);
				continue;
			}

			all ??=
			[
				.. fileSystem
					.Directory
					.EnumerateFiles(_root, "*.http", SearchOption.AllDirectories)
					.Where(
						f =>
							!fileSystem
								.Path
								.GetRelativePath(_root, f)
								.Split('/', '\\')
								.Any(part => part is "bin" or "obj" or "node_modules" || part.StartsWith('.'))
					)
			];
			var regex = new Regex("^" + JourneyCli.FileGlob(pattern.Replace('\\', '/').TrimStart('.', '/')) + "$", RegexOptions.CultureInvariant);
			var matched = all.Where(f => regex.IsMatch(fileSystem.Path.GetRelativePath(_root, f).Replace('\\', '/'))).ToList();
			if (matched.Count == 0)
				missing.Add(pattern);
			files.AddRange(matched);
		}

		return ([.. files.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], missing);
	}
}

/// <summary>Run .http files and compare their responses with the verified snapshots.</summary>
internal sealed class HttpCommands
{
	/// <summary>
	/// Run .http files and compare each transcript with its verified snapshot, as a test does. Writes received files for
	/// 'snap review'; never accepts. Exit codes: 0 all match, 1 a transcript differs or a request failed, 2 usage or a
	/// parse error, 3 a file, environment file or user secrets file could not be read.
	/// </summary>
	/// <param name="files">.http files or globs, relative to the root (e.g. 'tests/Shop.Tests/http/**/*.http').</param>
	/// <param name="env">The environment to select from http-client.env.json.</param>
	/// <param name="var">A variable as name=value; beats file variables and the environment.</param>
	/// <param name="header">Another response header to write besides content-type and location (repeatable), as the tests' Headers option does.</param>
	/// <param name="root">The folder files and globs are relative to. Defaults to the current folder.</param>
	/// <param name="variant">Compare with {file}.{variant}.verified.responses, for output that differs per environment or flag set.</param>
	/// <param name="transcript">compare (the default); off to send the requests without comparing the transcript; or shape to compare only the properties of JSON bodies, not their values.</param>
	/// <param name="readOnly">Refuse any request that is not GET, HEAD or OPTIONS unless it carries '# @readonly', for a live service.</param>
	/// <param name="allow">Host the requests may reach (repeatable): shop.test, *.shop.test or *. Any other host is refused before the request is sent. Without it every host is allowed.</param>
	/// <param name="writePath">Path pattern a write request (not GET, HEAD or OPTIONS, not '# @readonly') must match (repeatable): '/prefix-run1-*/**'. * is any characters but /, ** any characters.</param>
	/// <param name="writeField">Body field a write request must carry as path=pattern (repeatable): '$.index=prefix-run1-*'. A write without a JSON body, or without the field, is refused.</param>
	/// <param name="junit">Write a JUnit XML report here: a test case per request and per @each case, a known fault as skipped. A report that cannot be written ends the run with exit code 3.</param>
	/// <param name="project">The folder that holds .snapshots/, relative to the root, for .http files with no *.csproj above them. Without it the folder is the nearest one above each file that holds a *.csproj.</param>
	/// <param name="denyPattern">Regular expression no response body may match (repeatable), checked on every response in the run after its own @expect lines: 'at .*\.cs:line \d+'. A match fails the request, naming the pattern and never quoting the body.</param>
	/// <param name="githubActions">Print GitHub Actions annotations (::error at the .http file and line, ::warning for a known fault) and append a step summary to $GITHUB_STEP_SUMMARY. On by default when GITHUB_ACTIONS is true; --no-github-actions turns it off.</param>
	public static async Task<int> Run(
		[Argument] string[] files,
		string? env = null,
		string[]? var = null,
		string[]? header = null,
		string? root = null,
		string? variant = null,
		string? transcript = null,
		bool readOnly = false,
		string[]? allow = null,
		string[]? writePath = null,
		string[]? writeField = null,
		string? junit = null,
		bool? githubActions = null,
		string? project = null,
		string[]? denyPattern = null
	)
	{
		var cli = new HttpCli(
			new FileSystem(),
			root ?? Directory.GetCurrentDirectory(),
			Console.Out,
			Console.Error,
			HttpFileSnapshot.RunFileAsync,
			Environment.GetEnvironmentVariable
		);
		return await cli.RunAsync(
			files,
			env,
			var,
			CancellationToken.None,
			header,
			variant,
			transcript,
			readOnly,
			allow,
			writePath,
			writeField,
			junit,
			githubActions,
			project,
			denyPattern
		).ConfigureAwait(false);
	}
	/// <summary>
	/// Run .http files against a baseline site and a target site and compare the two, so only differences nobody expected
	/// fail. Expected ones are rules in {file}.differences next to the file (which may include? a file for one preview's
	/// differences). Both runs are written as shapes unless --values is given. Exit codes: 0 every difference is expected,
	/// 1 one is not (or a rule is stale, or a request failed), 2 usage, bad rules or a parse error, 3 a file could not be read.
	/// </summary>
	/// <param name="files">.http files or globs, relative to the root (e.g. 'tests/Shop.Tests/http/**/*.http').</param>
	/// <param name="baseline">The site to take the baseline from. Each file reaches it as {{host}}. Required.</param>
	/// <param name="target">The site to compare with it. Required.</param>
	/// <param name="baselineEnv">The environment of http-client.env.json for the baseline run.</param>
	/// <param name="targetEnv">The environment for the target run.</param>
	/// <param name="var">A variable as name=value for both runs; beats file variables and the environment.</param>
	/// <param name="header">Another response header to write besides content-type and location (repeatable).</param>
	/// <param name="hostVariable">The variable that holds each site's URL. Default: host.</param>
	/// <param name="values">Compare values as well as properties, instead of shapes.</param>
	/// <param name="reuseBaseline">Use the baselines of an earlier run, and send to the baseline site only for files that have none.</param>
	/// <param name="record">Append a rule for every unexpected difference to this file, which the file's rules must include? , instead of failing. {name} stands for the file's name: known/{name}.differences.</param>
	/// <param name="prune">Remove the stale rules of this file (a rules file that is an include?), instead of failing for them.</param>
	/// <param name="root">The folder files and globs are relative to. Defaults to the current folder.</param>
	/// <param name="readOnly">Refuse any request that is not GET, HEAD or OPTIONS unless it carries '# @readonly'. Use it against a live site.</param>
	/// <param name="allow">Host the requests may reach (repeatable): shop.test, *.shop.test or *. Any other host is refused before the request is sent. The baseline and target sites are always allowed with it. Without it every host is allowed.</param>
	/// <param name="writePath">Path pattern a write request (not GET, HEAD or OPTIONS, not '# @readonly') must match (repeatable): '/prefix-run1-*/**'. * is any characters but /, ** any characters.</param>
	/// <param name="writeField">Body field a write request must carry as path=pattern (repeatable): '$.index=prefix-run1-*'. A write without a JSON body, or without the field, is refused.</param>
	/// <param name="junit">Write a JUnit XML report here: one test case per file, failed when a difference is not expected. A report that cannot be written ends the run with exit code 3.</param>
	/// <param name="project">The folder that holds .snapshots/, relative to the root, for .http files with no *.csproj above them. Without it the folder is the nearest one above each file that holds a *.csproj.</param>
	/// <param name="denyPattern">Regular expression no response body may match (repeatable), checked on every response in the run after its own @expect lines: 'at .*\.cs:line \d+'. A match fails the request, naming the pattern and never quoting the body.</param>
	/// <param name="html">Write a self-contained HTML page of the differences to this file: each .http file whose responses differ in a way no rule explains, with the message above and the rules that would explain it. Nothing is written when nothing differs. Credentials are masked.</param>
	/// <param name="prArtifact">Publish that page to the pull request this job runs for (GitHub Actions, GITHUB_TOKEN with pull-requests: write). Nothing is published when nothing differs, and a publish GitHub refuses is a warning, not a failure.</param>
	/// <param name="prArtifactName">The pull request artifact's name: a new push adds a version to it. Give it a name of its own when a journey comparison publishes too.</param>
	/// <param name="redact">A regular expression for values to mask in the page, on top of the credentials it masks by itself.</param>
	/// <param name="dryRun">With --pr-artifact: say what would be published, and publish nothing.</param>
	/// <param name="data">Write the page as data to this file, for a pull request from a fork whose job cannot publish: a workflow_run job publishes it with 'snap report-publish'. Nothing is written when nothing differs.</param>
	/// <param name="githubActions">Print GitHub Actions annotations (::error on the .http file, ::warning at a stale rule's own line) and append a step summary to $GITHUB_STEP_SUMMARY. On by default when GITHUB_ACTIONS is true; --no-github-actions turns it off.</param>
	public static async Task<int> Compare(
		[Argument] string[] files,
		string? baseline = null,
		string? target = null,
		string? baselineEnv = null,
		string? targetEnv = null,
		string[]? var = null,
		string[]? header = null,
		string hostVariable = "host",
		bool values = false,
		bool reuseBaseline = false,
		string? record = null,
		string? prune = null,
		string? root = null,
		bool readOnly = false,
		string[]? allow = null,
		string[]? writePath = null,
		string[]? writeField = null,
		string? junit = null,
		bool? githubActions = null,
		string? project = null,
		string[]? denyPattern = null,
		string? html = null,
		bool prArtifact = false,
		string prArtifactName = "site-compare",
		string[]? redact = null,
		bool dryRun = false,
		string? data = null
	)
	{
		var cli = new HttpCli(
			new FileSystem(),
			root ?? Directory.GetCurrentDirectory(),
			Console.Out,
			Console.Error,
			HttpFileSnapshot.RunFileAsync,
			Environment.GetEnvironmentVariable
		);
		var page = html is not null || prArtifact || dryRun || data is not null
			? new SiteReportOptions(html, prArtifact, prArtifactName, dryRun, false, redact, SnapCommands.Environment(), null, data)
			: null;
		return await cli.CompareAsync(
			files,
			baseline,
			target,
			CancellationToken.None,
			baselineEnv,
			targetEnv,
			var,
			header,
			hostVariable,
			values,
			reuseBaseline,
			record,
			prune,
			readOnly,
			allow,
			writePath,
			writeField,
			junit,
			githubActions,
			project,
			denyPattern,
			page
		).ConfigureAwait(false);
	}

	/// <summary>
	/// Offer load to the services the .http files call: arrivals on a fixed schedule, each running one file (round-robin
	/// over several), at most --concurrency in flight. An arrival that finds the limit reached is shed, never queued, so a
	/// slow server shows as latency and shed arrivals. Prints status counts and p50/p90/p99/max per request; the timings
	/// are not a snapshot. Exit codes: 0 every request completed (error statuses and shed arrivals are reported, not
	/// failures), 1 a request failed (unreachable, timed out, an unmet @expect), 2 usage or a parse error, 3 a file could not be read.
	/// </summary>
	/// <param name="files">.http files or globs, relative to the root; several files are used round-robin.</param>
	/// <param name="rps">Arrivals per second; each runs one whole file.</param>
	/// <param name="concurrency">The most arrivals in flight at once; an arrival beyond it is shed.</param>
	/// <param name="duration">How long to offer arrivals for: 30s, 500ms, 2m, 1h; a bare number is seconds.</param>
	/// <param name="env">The environment to select from http-client.env.json.</param>
	/// <param name="var">A variable as name=value; beats file variables and the environment.</param>
	/// <param name="results">Write every request (and shed arrival) as a JSON line to this file.</param>
	/// <param name="root">The folder files and globs are relative to. Defaults to the current folder.</param>
	/// <param name="readOnly">Refuse any request that is not GET, HEAD or OPTIONS unless it carries '# @readonly'. Use it against a live service.</param>
	/// <param name="junit">Write a JUnit XML report here: one test case per file and request, its time the total of that request over the run, failed when any of its requests failed. A report that cannot be written ends the run with exit code 3.</param>
	/// <param name="githubActions">Print GitHub Actions annotations (::error on the .http file at the line of a failure) and append a step summary with the load report to $GITHUB_STEP_SUMMARY. Shed arrivals are in the summary, not a failure. On by default when GITHUB_ACTIONS is true; --no-github-actions turns it off.</param>
	public static async Task<int> Load(
		[Argument] string[] files,
		double rps = 1,
		int concurrency = 1,
		string duration = "10s",
		string? env = null,
		string[]? var = null,
		string? results = null,
		string? root = null,
		bool readOnly = false,
		string? junit = null,
		bool? githubActions = null
	)
	{
		var cli = new HttpCli(
			new FileSystem(),
			root ?? Directory.GetCurrentDirectory(),
			Console.Out,
			Console.Error,
			HttpFileSnapshot.RunFileAsync,
			Environment.GetEnvironmentVariable
		);
		return await cli.LoadAsync(files, rps, concurrency, duration, CancellationToken.None, env, var, results, readOnly, junit, githubActions).ConfigureAwait(
			false
		);
	}
}
