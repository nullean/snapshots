using System.Diagnostics;
using AwesomeAssertions;
using TUnit.Core.Enums;

namespace Nullean.Snapshots.Tests;

/// <summary>Runs real processes through <c>sh</c>, so the whole class is for Unix; Windows runs the pure rendering tests.</summary>
public class ProcessSnapshotTests
{
	private static ProcessCommand Sh(string script, TimeSpan? timeout = null) => new("sh", ["-c", script]) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task CapturesStdoutStderrAndExitCode()
	{
		var result = await ProcessSnapshot.RunAsync(Sh("echo out; echo err >&2; exit 3"));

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
		var result = await ProcessSnapshot.RunAsync(new("printf", ["[%s]\n", "a b", "$HOME", "*", "", "it's \"quoted\""]));

		result.StandardOutput.Should().Be("[a b]\n[$HOME]\n[*]\n[]\n[it's \"quoted\"]\n");
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task StdinWorkingDirectoryAndEnvironmentAreApplied()
	{
		var folder = Directory.CreateTempSubdirectory("snap-process-");
		try
		{
			var command = Sh("read line; echo \"$line $GREETING\"; touch here") with
			{
				Input = "in\n",
				WorkingDirectory = folder.FullName,
				Environment = new Dictionary<string, string?> { ["GREETING"] = "hi" },
			};

			var result = await ProcessSnapshot.RunAsync(command);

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
		var marker = Path.Combine(Path.GetTempPath(), "snap-process-" + Guid.NewGuid().ToString("N"));
		try
		{
			// The grandchild would create the marker after 3 seconds; it holds the pipes open, so a kill of only the
			// shell would also leave the run hanging.
			var watch = Stopwatch.StartNew();
			var result = await ProcessSnapshot.RunAsync(Sh($"echo started; (sleep 3; touch '{marker}') & sleep 30", TimeSpan.FromMilliseconds(700)));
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

		var act = async () => await ProcessSnapshot.RunAsync(Sh("sleep 30"), cts.Token);

		await act.Should().ThrowAsync<OperationCanceledException>();
		watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
	}

	[Test]
	public async Task AMissingExecutableIsAResultNotAnException()
	{
		var result = await ProcessSnapshot.RunAsync(new("snap-no-such-program-" + Guid.NewGuid().ToString("N"), ["x"]));

		result.StartFailure.Should().NotBeNull();
		result.ExitCode.Should().BeNull();
		result.Render().Should().Contain("status: could not start").And.NotContain("exit:");
	}

	[Test]
	public void RenderOmitsEmptyStreamsQuotesAndReducesOutput()
	{
		var result = new ProcessResult(new("tool", ["--name", "two words", ""]), 0, "noise 1\nkeep me\nnoise 2\r\n", string.Empty, false);

		result.Render().Should().Be("## tool --name \"two words\" \"\"\nexit: 0\n\n--- stdout\nnoise 1\nkeep me\nnoise 2\n");
		ProcessSnapshot
			.Render(result, text => string.Join('\n', text.Split('\n').Where(l => l.StartsWith("keep", StringComparison.Ordinal))))
			.Should()
			.Be("## tool --name \"two words\" \"\"\nexit: 0\n\n--- stdout\nkeep me\n");
	}

	[Test]
	public void ANonPositiveTimeoutIsRefused()
	{
		var act = async () => await ProcessSnapshot.RunAsync(new("x", []) { Timeout = TimeSpan.Zero });

		act.Should().ThrowAsync<ArgumentException>();
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task ARunPinsAsAProcessSnapshotFile()
	{
		var result = await ProcessSnapshot.RunAsync(Sh("echo hello; echo careful >&2; exit 2"));

		result.Render().Should().MatchSnapshot(ProcessSnapshot.Format);
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task ARunIsPinnedLikeAnyOtherSnapshot()
	{
		var p = new TestProject();
		var file = p.Fs.Path.Combine(p.Project.Directory, "process", "probe.process");
		var result = await ProcessSnapshot.RunAsync(Sh("echo one; exit 1"));
		p.Fs.AddFile(p.VerifiedFile("process/probe", "process"), new(result.Render()));

		p.Engine.MatchFile(result.Render(), ProcessSnapshot.Format, file, null, null).Passed.Should().BeTrue();
		var changed = await ProcessSnapshot.RunAsync(Sh("echo two; exit 1"));
		var failed = p.Engine.MatchFile(changed.Render(), ProcessSnapshot.Format, file, null, null);
		failed.Passed.Should().BeFalse();
		failed.FailureMessage.Should().Contain("-one").And.Contain("+two");
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task TheProgramDoesNotSeeThisProcessesEnvironmentUnlessAskedTo()
	{
		const string name = "SNAP_PROCESS_TEST_VISIBLE";
		Environment.SetEnvironmentVariable(name, "from-parent");
		try
		{
			var script = $"echo \"[${name}] [$GREETING]\"";
			var isolated = await ProcessSnapshot.RunAsync(Sh(script) with { Environment = new Dictionary<string, string?> { ["GREETING"] = "hi" } });
			var inherited = await ProcessSnapshot.RunAsync(Sh(script) with { InheritEnvironment = true });

			isolated.StandardOutput.Should().Be("[] [hi]\n");
			inherited.StandardOutput.Should().Be("[from-parent] []\n");
		}
		finally
		{
			Environment.SetEnvironmentVariable(name, null);
		}
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task TheBaselineLetsAProgramFindItsToolsAndTempFolder()
	{
		var result = await ProcessSnapshot.RunAsync(Sh("command -v sh >/dev/null && echo \"path=${PATH:+set} home=${HOME:+set}\""));

		result.StandardOutput.Should().Be("path=set home=set\n");
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task RedactsExplicitValuesAndSecretNamedVariablesEverywhere()
	{
		var result = await ProcessSnapshot.RunAsync(new("sh", ["-c", "echo out=$MY_TOKEN; echo err=$MY_TOKEN >&2; echo $0", "arg-hunter2-arg"])
		{
			Environment = new Dictionary<string, string?> { ["MY_TOKEN"] = "s3cr3t-value", ["PLAIN"] = "visible-value" },
			Redact = ["hunter2"],
		});

		result.StandardOutput.Should().Be("out=<redacted>\narg-<redacted>-arg\n");
		result.StandardError.Should().Be("err=<redacted>\n");
		result.Render().Should().NotContain("s3cr3t-value").And.NotContain("hunter2");
		result.Render().Should().Contain("arg-<redacted>-arg");
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task RedactsInheritedSecretNamedVariablesButNotOthers()
	{
		const string secret = "SNAP_PROCESS_TEST_TOKEN";
		const string plain = "SNAP_PROCESS_TEST_PLAIN";
		Environment.SetEnvironmentVariable(secret, "abcd-1234-secret");
		Environment.SetEnvironmentVariable(plain, "plain-value");
		try
		{
			var result = await ProcessSnapshot.RunAsync(Sh($"echo ${secret} ${plain}") with { InheritEnvironment = true });

			result.StandardOutput.Should().Be("<redacted> plain-value\n");
		}
		finally
		{
			Environment.SetEnvironmentVariable(secret, null);
			Environment.SetEnvironmentVariable(plain, null);
		}
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task KeepsOnlyTheFirstMaxOutputCharactersAndSaysSo()
	{
		var result = await ProcessSnapshot.RunAsync(Sh("head -c 500000 /dev/zero | tr '\\0' a; echo done >&2") with { MaxOutput = 1000 });

		result.StandardOutput.Should().StartWith(new string('a', 1000)).And.EndWith("\n[output truncated at 1000 characters]");
		result.StandardOutput.Length.Should().BeLessThan(1100);
		result.StandardError.Should().Be("done\n");
		result.ExitCode.Should().Be(0);
	}

	[Test]
	[ExcludeOn(OS.Windows)]
	public async Task ASecretCutInTwoByTheLimitLeavesNoPrefix()
	{
		// 14 characters, then a 12-character secret: the limit of 20 falls inside it.
		var result = await ProcessSnapshot.RunAsync(Sh("printf 'aaaaaaaaaaaaaaSECRETSECRET'") with { MaxOutput = 20, Redact = ["SECRETSECRET"] });

		result.StandardOutput.Should().NotContain("SECRET").And.Contain("[output truncated");
	}

	[Test]
	public async Task AnOutputLimitMustBePositive()
	{
		var act = async () => await ProcessSnapshot.RunAsync(new("x", []) { MaxOutput = 0 });

		await act.Should().ThrowAsync<ArgumentException>();
	}
}
