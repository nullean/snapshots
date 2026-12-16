using System.IO.Abstractions;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Cli;

/// <summary>What <c>snap journey compare</c> and <c>snap http compare</c> do with a page of the differences: where it goes, and what it must not show.</summary>
internal sealed record SiteReportOptions(
	string? Html,
	bool PrArtifact,
	string PrArtifactName,
	bool DryRun,
	bool Images,
	IReadOnlyList<string>? Redact,
	IReadOnlyDictionary<string, string?> Environment,
	HttpMessageHandler? HttpHandler = null,
	string? Data = null
);

/// <summary>
/// One site comparison's report, from the options that ask for it to the page. <see cref="Open"/> checks the options before anything
/// runs, the command adds what differs as it goes, and <see cref="FinishAsync"/> builds and delivers the page, or says nothing was
/// written when nothing differs.
/// </summary>
internal sealed class SiteReportSession
{
	private readonly IFileSystem _fs;
	private readonly string _root;
	private readonly TextWriter _output;
	private readonly SiteReportOptions _options;
	private readonly ReportDelivery _delivery;
	private readonly SecretMask _mask;
	private readonly List<SiteJourneyResult> _results = [];

	private SiteReportSession(IFileSystem fs, string root, TextWriter output, SiteReportOptions options, ReportDelivery delivery, SecretMask mask)
	{
		_fs = fs;
		_root = root;
		_output = output;
		_options = options;
		_delivery = delivery;
		_mask = mask;
	}

	/// <summary>The session, or <see langword="null"/> and the exit code to return (a message is written) when the options do not make sense.</summary>
	public static SiteReportSession? Open(SiteReportOptions options, IFileSystem fs, string root, TextWriter output, TextWriter error, out int usage)
	{
		usage = ExitCode.Ok;
		var delivery = new ReportDelivery(fs, root, output, error, options.Environment, options.HttpHandler);
		if (delivery.CheckOptions(options.Html, options.PrArtifact, options.PrArtifactName, options.DryRun, options.Data) is { } code)
		{
			usage = code;
			return null;
		}

		try
		{
			return new SiteReportSession(fs, root, output, options, delivery, new SecretMask(options.Redact, options.Environment));
		}
		catch (ArgumentException e)
		{
			error.WriteLine("Error: " + e.Message);
			usage = ExitCode.Usage;
			return null;
		}
	}

	public void Add(SiteJourneyResult result)
	{
		lock (_results)
			_results.Add(result);
	}

	/// <summary>The exit code of the delivery. Nothing is written or published when nothing differs: a page that says so is noise on a pull request.</summary>
	public async Task<int> FinishAsync(CancellationToken cancel)
	{
		if (_results.Count == 0)
		{
			_output.WriteLine("No differences: no report written.");
			await _delivery.RetractAsync(_options.PrArtifact, _options.PrArtifactName, _options.DryRun, cancel: cancel).ConfigureAwait(false);
			_delivery.WriteOutputs(0, false);
			return ExitCode.Ok;
		}

		var report = new SiteReportBuilder(_fs, _root, _mask, _options.Images).Build(_results, _delivery.Provenance());
		return await _delivery.DeliverAsync(
			report,
			_mask,
			_options.Html,
			_options.PrArtifact,
			_options.PrArtifactName,
			_options.DryRun,
			"difference(s)",
			data: _options.Data,
			claim: PullRequestArtifact.ReadClaim(_fs, _options.Environment),
			cancel: cancel
		).ConfigureAwait(false);
	}
}
