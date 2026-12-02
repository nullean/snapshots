using System.Diagnostics;
using AwesomeAssertions;
using TUnit.Core.Enums;

namespace Nullean.Snapshots.Tests;

/// <summary>Runs real processes through <c>sh</c>, so the whole class is for Unix; Windows runs the pure rendering tests.</summary>
public class ExternalProcessTests
{
	private static ExternalCommand Sh(string script, TimeSpan? timeout = null) => new("sh", ["-c", script]) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task CapturesStdoutStderrAndExitCode()
	{
		var result = await ExternalSnapshot.RunAsync(Sh("echo out; echo err >&2; exit 3"));

		result.ExitCode.Should().Be(3);
		result.StandardOutput.Should().Be("out\n");
		result.StandardError.Should().Be("err\n");
		result.TimedOut.Should().BeFalse();
		result.Render().Should().Be("## sh -c \"echo out; echo err >&2; exit 3\"\nexit: 3\n\n--- stdout\nout\n\n--- stderr\nerr\n");
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task ArgumentsArePassedAsAListWithoutAShell()
	{
		// A shell would expand $HOME, split on spaces and glob the star; an argument list keeps each one as it is.
		var result = await ExternalSnapshot.RunAsync(new("printf", ["[%s]\n", "a b", "$HOME", "*", "", "it's \"quoted\""]));

		result.StandardOutput.Should().Be("[a b]\n[$HOME]\n[*]\n[]\n[it's \"quoted\"]\n");
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task StdinWorkingDirectoryAndEnvironmentAreApplied()
	{
		var folder = Directory.CreateTempSubdirectory("snap-external-");
		try
		{
			var command = Sh("read line; echo \"$line $GREETING\"; touch here") with
			{
				Input = "in\n",
				WorkingDirectory = folder.FullName,
				Environment = new Dictionary<string, string?> { ["GREETING"] = "hi" },
			};

			var result = await ExternalSnapshot.RunAsync(command);

			result.StandardOutput.Should().Be("in hi\n");
			File.Exists(Path.Combine(folder.FullName, "here")).Should().BeTrue();
		}
		finally
		{
			folder.Delete(true);
		}
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task ATimeoutKillsTheWholeProcessTree()
	{
		var marker = Path.Combine(Path.GetTempPath(), "snap-external-" + Guid.NewGuid().ToString("N"));
		try
		{
			// The grandchild would create the marker after 3 seconds; it holds the pipes open, so a kill of only the
			// shell would also leave the run hanging.
			var watch = Stopwatch.StartNew();
			var result = await ExternalSnapshot.RunAsync(Sh($"echo started; (sleep 3; touch '{marker}') & sleep 30", TimeSpan.FromMilliseconds(700)));
			watch.Stop();

			result.TimedOut.Should().BeTrue();
			result.ExitCode.Should().BeNull();
			result.StandardOutput.Should().Be("started\n");
			watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
			result.Render().Should().Contain("status: timed out after 0.7s");

			await Task.Delay(TimeSpan.FromSeconds(4));
			File.Exists(marker).Should().BeFalse("the grandchild was killed with its parent");
		}
		finally
		{
			File.Delete(marker);
		}
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task CancellingKillsTheProcessAndThrows()
	{
		using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
		var watch = Stopwatch.StartNew();

		var act = async () => await ExternalSnapshot.RunAsync(Sh("sleep 30"), cts.Token);

		await act.Should().ThrowAsync<OperationCanceledException>();
		watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
	}

	[Test]
	public async Task AMissingExecutableIsAResultNotAnException()
	{
		var result = await ExternalSnapshot.RunAsync(new("snap-no-such-program-" + Guid.NewGuid().ToString("N"), ["x"]));

		result.StartFailure.Should().NotBeNull();
		result.ExitCode.Should().BeNull();
		result.Render().Should().Contain("status: could not start").And.NotContain("exit:");
	}

	[Test]
	public void RenderOmitsEmptyStreamsQuotesAndReducesOutput()
	{
		var result = new ExternalResult(new("tool", ["--name", "two words", ""]), 0, "noise 1\nkeep me\nnoise 2\r\n", string.Empty, false);

		result.Render().Should().Be("## tool --name \"two words\" \"\"\nexit: 0\n\n--- stdout\nnoise 1\nkeep me\nnoise 2\n");
		ExternalSnapshot
			.Render(result, text => string.Join('\n', text.Split('\n').Where(l => l.StartsWith("keep", StringComparison.Ordinal))))
			.Should()
			.Be("## tool --name \"two words\" \"\"\nexit: 0\n\n--- stdout\nkeep me\n");
	}

	[Test]
	public void ANonPositiveTimeoutIsRefused()
	{
		var act = async () => await ExternalSnapshot.RunAsync(new("x", []) { Timeout = TimeSpan.Zero });

		act.Should().ThrowAsync<ArgumentException>();
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task ARunPinsAsAnExternalSnapshotFile()
	{
		var result = await ExternalSnapshot.RunAsync(Sh("echo hello; echo careful >&2; exit 2"));

		result.Render().Should().MatchSnapshot(ExternalSnapshot.Format);
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task ARunIsPinnedLikeAnyOtherSnapshot()
	{
		var p = new TestProject();
		var file = p.Fs.Path.Combine(p.Project.Directory, "external", "probe.external");
		var result = await ExternalSnapshot.RunAsync(Sh("echo one; exit 1"));
		p.Fs.AddFile(p.VerifiedFile("external/probe", "external"), new(result.Render()));

		p.Engine.MatchFile(result.Render(), ExternalSnapshot.Format, file, null, null).Passed.Should().BeTrue();
		var changed = await ExternalSnapshot.RunAsync(Sh("echo two; exit 1"));
		var failed = p.Engine.MatchFile(changed.Render(), ExternalSnapshot.Format, file, null, null);
		failed.Passed.Should().BeFalse();
		failed.FailureMessage.Should().Contain("-one").And.Contain("+two");
	}
}
