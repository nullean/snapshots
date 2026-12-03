using System.IO.Abstractions.TestingHelpers;
using AwesomeAssertions;
using Nullean.Cdp.Journeys;
using Nullean.Snapshots.Cli;
using Nullean.Snapshots.Tests;

namespace Nullean.Snapshots.Browser.Tests;

/// <summary>The <c>--github-actions</c> switch of <c>snap journey run</c>, with a fake browser and the variables a test gives the CLI.</summary>
public class JourneyCliReportingTests
{
	private static async Task<(string Output, string? Summary)> RunAsync(bool? githubActions, Dictionary<string, string?> variables)
	{
		var p = new TestProject();
		var journey = p.Fs.Path.Combine(p.Project.Directory, "journeys", "pay.journey");
		p.Fs.AddFile(journey, new MockFileData("open /\nclick #pay\n"));
		p.Fs.AddDirectory(p.Project.ReceivedDirectory);
		var output = new StringWriter();
		var summary = Path.Combine(Path.GetTempPath(), "snapshots-summary-" + Guid.NewGuid().ToString("N") + ".md");
		variables["GITHUB_STEP_SUMMARY"] = summary;
		try
		{
			_ = await new JourneyCli(
				p.Fs,
				p.Project.Directory,
				output,
				new StringWriter(),
				(file, _, _) => Task.FromResult(new JourneyTranscript(file, "", new JourneyFailure(2, "click #pay", "no element matches."))),
				k => variables.GetValueOrDefault(k)
			).RunAsync(
				["journeys/pay.journey"],
				"http://shop.test/",
				CancellationToken.None,
				more: new JourneyRunArgs { Interactive = false, GitHubActions = githubActions }
			);
			return (output.ToString(), File.Exists(summary) ? File.ReadAllText(summary) : null);
		}
		finally
		{
			File.Delete(summary);
		}
	}

	[Test]
	public async Task ActionsAreDetectedFromTheVariablesTheCliWasGiven()
	{
		var (output, summary) = await RunAsync(null, new() { ["GITHUB_ACTIONS"] = "true" });

		output.Should().Contain("::error title=Journey failed%3A journeys/pay::");
		summary.Should().StartWith("### Journeys");
	}

	[Test]
	public async Task WithoutActionsNothingIsAnnotatedAndTheProcessEnvironmentIsNotRead()
	{
		Environment.SetEnvironmentVariable("GITHUB_ACTIONS", "true");
		try
		{
			var (output, _) = await RunAsync(null, []);

			output.Should().NotContain("::error");
		}
		finally
		{
			Environment.SetEnvironmentVariable("GITHUB_ACTIONS", null);
		}
	}

	[Test]
	public async Task TheSwitchOffSuppressesAnnotationsAndTheSummaryInsideAnActionsJob()
	{
		var (output, summary) = await RunAsync(false, new() { ["GITHUB_ACTIONS"] = "true" });

		output.Should().NotContain("::error");
		summary.Should().BeNull();
	}

	[Test]
	public async Task TheSwitchOnAnnotatesOutsideAnActionsJob()
	{
		var (output, _) = await RunAsync(true, []);

		output.Should().Contain("::error title=Journey failed%3A journeys/pay::");
	}
}
