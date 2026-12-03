using System.IO.Abstractions.TestingHelpers;
using System.Xml.Linq;
using AwesomeAssertions;

namespace Nullean.Snapshots.Cli.Tests;

/// <summary>'snap process run' on a mock file system with a fake runner.</summary>
public class ProcessCliTests
{
	private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\repo" : "/repo";

	private readonly MockFileSystem _fs = new();
	private readonly StringWriter _out = new();
	private readonly StringWriter _err = new();
	private readonly List<ProcessCommand> _ran = [];
	private string _stdout = "TLSv1.2\n";

	public ProcessCliTests()
	{
		_fs.AddDirectory(_fs.Path.Combine(Root, ".git"));
		_fs.AddFile(_fs.Path.Combine(Root, "tests", "Acme.Tests", "Acme.Tests.csproj"), new MockFileData("<Project />"));
		_fs.AddDirectory(_fs.Path.Combine(Root, "tests", "Acme.Tests", "obj", "snapshots", "received"));
	}

	private string Verified => _fs.Path.Combine(Root, "tests", "Acme.Tests", ".snapshots", "process", "tls.verified.process");

	private Task<int> Invoke(
		string[] command,
		string? snapshot = "tests/Acme.Tests/process/tls.process",
		double timeout = 60,
		string? cwd = null,
		string[]? env = null,
		string? variant = null
	) =>
		new ProcessCli(
			_fs,
			Root,
			_out,
			_err,
			(c, _) =>
			{
				_ran.Add(c);
				return Task.FromResult(new ProcessResult(c, 0, _stdout, string.Empty, false));
			},
			_ => null
		).RunAsync(command, snapshot, timeout, cwd, env, variant, CancellationToken.None);

	[Test]
	public async Task ANewResultIsPendingAndRunsTheCommandWithItsArguments()
	{
		var exit = await Invoke(["openssl", "s_client", "-tls1_2", "a b"], timeout: 5, cwd: "work", env: ["A=1=2"]);

		exit.Should().Be(ExitCode.Pending);
		_out.ToString().Should().Contain("Process snapshot is new");
		_ran.Should().ContainSingle();
		_ran[0].FileName.Should().Be("openssl");
		_ran[0].Arguments.Should().Equal("s_client", "-tls1_2", "a b");
		_ran[0].Timeout.Should().Be(TimeSpan.FromSeconds(5));
		_ran[0].WorkingDirectory.Should().Be(_fs.Path.Combine(Root, "work"));
		_ran[0].Environment.Should().Equal(new Dictionary<string, string?> { ["A"] = "1=2" });
		_fs.AllFiles.Should().Contain(f => f.EndsWith("tls.received.process", StringComparison.Ordinal));
	}

	[Test]
	public async Task AMatchingResultPassesAndAChangedOneFailsWithTheDiff()
	{
		_fs.AddFile(Verified, new MockFileData("## openssl s_client\nexit: 0\n\n--- stdout\nTLSv1.2\n"));

		(await Invoke(["openssl", "s_client"])).Should().Be(ExitCode.Ok);
		_out.ToString().Should().Contain("ok   Acme.Tests/process/tls");

		_stdout = "TLSv1.3\n";
		(await Invoke(["openssl", "s_client"])).Should().Be(ExitCode.Pending);
		_out.ToString().Should().Contain("-TLSv1.2").And.Contain("+TLSv1.3");
	}

	[Test]
	public async Task NeverAcceptsEvenWithTheAcceptVariable()
	{
		var cli = new ProcessCli(
			_fs,
			Root,
			_out,
			_err,
			(c, _) => Task.FromResult(new ProcessResult(c, 0, "x\n", string.Empty, false)),
			k => k == "SNAPSHOT_ACCEPT" ? "1" : null
		);

		(await cli.RunAsync(["tool"], "tests/Acme.Tests/process/tls.process", 5, null, null, null, CancellationToken.None)).Should().Be(ExitCode.Pending);

		_fs.File.Exists(Verified).Should().BeFalse();
		_err.ToString().Should().Contain("is ignored");
	}

	[Test]
	public async Task UsageErrorsExitWithTwoAndRunNothing()
	{
		(await Invoke([])).Should().Be(ExitCode.Usage);
		(await Invoke(["x"], snapshot: null)).Should().Be(ExitCode.Usage);
		(await Invoke(["x"], timeout: 0)).Should().Be(ExitCode.Usage);
		(await Invoke(["x"], env: ["novalue"])).Should().Be(ExitCode.Usage);
		(await Invoke(["x"], variant: "bad/name")).Should().Be(ExitCode.Usage);

		_ran.Should().BeEmpty();
		_err.ToString().Should().Contain("name the command").And.Contain("--snapshot").And.Contain("--timeout").And.Contain("--env").And.Contain("--variant");
	}

	[Test]
	public async Task ByDefaultTheEnvironmentIsNotInheritedAndTheOutputLimitIsTheLibrarys()
	{
		await Invoke(["tool"]);

		_ran[0].InheritEnvironment.Should().BeFalse();
		_ran[0].MaxOutput.Should().Be(1_000_000);
		_ran[0].Redact.Should().BeEmpty();
	}

	[Test]
	public async Task InheritRedactAndMaxOutputReachTheRunner()
	{
		var cli = new ProcessCli(
			_fs,
			Root,
			_out,
			_err,
			(c, _) =>
			{
				_ran.Add(c);
				return Task.FromResult(new ProcessResult(c, 0, "x\n", string.Empty, false));
			},
			k => k == "CI_TOKEN" ? "tok-1234" : null
		);

		await cli.RunAsync(["tool"], "tests/Acme.Tests/process/tls.process", 5, null, null, null, CancellationToken.None, true, ["CI_TOKEN", "UNSET_ONE"], 42);

		_ran[0].InheritEnvironment.Should().BeTrue();
		_ran[0].MaxOutput.Should().Be(42);
		_ran[0].Redact.Should().Equal("tok-1234");
		_err.ToString().Should().Contain("UNSET_ONE is not set").And.NotContain("tok-1234");
	}

	[Test]
	public async Task ANonPositiveMaxOutputIsAUsageError()
	{
		var cli = new ProcessCli(_fs, Root, _out, _err, (c, _) => Task.FromResult(new ProcessResult(c, 0, "", "", false)), _ => null);

		(await cli.RunAsync(["tool"], "tests/Acme.Tests/process/tls.process", 5, null, null, null, CancellationToken.None, maxOutput: 0)).Should().Be(
			ExitCode.Usage
		);
		_err.ToString().Should().Contain("--max-output");
	}

	// Reporting to CI

	private Dictionary<string, string?> Env { get; } = [];

	private string JunitFile => _fs.Path.Combine(Root, "out", "junit.xml");

	private Task<int> Report(
		string[] command,
		string? junit = null,
		bool? githubActions = null,
		string[]? redactEnv = null,
		Func<ProcessCommand, CancellationToken, Task<ProcessResult>>? runner = null
	) =>
		new ProcessCli(
			_fs,
			Root,
			_out,
			_err,
			runner ?? ((c, _) => Task.FromResult(new ProcessResult(c, 0, _stdout, string.Empty, false))),
			k => Env.GetValueOrDefault(k)
		).RunAsync(
			command,
			"tests/Acme.Tests/process/tls.process",
			60,
			null,
			null,
			null,
			CancellationToken.None,
			redactEnvironment: redactEnv,
			junit: junit,
			githubActions: githubActions
		);

	private void AcceptReceived()
	{
		var received = _fs.AllFiles.Single(f => f.EndsWith("tls.received.process", StringComparison.Ordinal));
		_fs.Directory.CreateDirectory(_fs.Path.GetDirectoryName(Verified)!);
		_fs.File.Move(received, Verified);
	}

	[Test]
	public async Task AMatchingResultIsAPassedCaseAndSaysNothingToGitHubOutsideAJob()
	{
		await Report(["tool"]);
		AcceptReceived();

		var exit = await Report(["tool"], junit: "out/junit.xml");

		exit.Should().Be(ExitCode.Ok);
		var report = XDocument.Parse(_fs.File.ReadAllText(JunitFile)).Root!;
		report.Attribute("name")!.Value.Should().Be("snap process run");
		report.Attribute("tests")!.Value.Should().Be("1");
		report.Attribute("failures")!.Value.Should().Be("0");
		report.Element("testcase")!.Attribute("classname")!.Value.Should().Be("process");
		_out.ToString().Should().NotContain("::");
	}

	[Test]
	public async Task ADifferingResultIsAFailedCaseAndAnAnnotationOnTheSnapshotFile()
	{
		await Report(["tool"]);
		AcceptReceived();
		_stdout = "TLSv1.3\n";
		(Env["GITHUB_ACTIONS"], Env["GITHUB_WORKSPACE"], Env["GITHUB_STEP_SUMMARY"]) = ("true", Root, _fs.Path.Combine(Root, "summary.md"));

		var exit = await Report(["tool"], junit: "out/junit.xml");

		exit.Should().Be(ExitCode.Pending);
		var report = XDocument.Parse(_fs.File.ReadAllText(JunitFile)).Root!;
		report.Attribute("failures")!.Value.Should().Be("1");
		report.Element("testcase")!.Element("failure").Should().NotBeNull();
		var annotation = _out.ToString().Split('\n').Single(l => l.StartsWith("::error", StringComparison.Ordinal));
		annotation.Should().Contain("file=tests/Acme.Tests/process/tls.process").And.Contain("title=Process failed");
		_fs.File.ReadAllText(_fs.Path.Combine(Root, "summary.md")).Should().Contain("### Processes").And.Contain("1 failed");
	}

	[Test]
	public async Task AJunitFileThatCannotBeWrittenIsExitThreeAndNoGitHubActionsSwitchIsQuiet()
	{
		_fs.AddFile(_fs.Path.Combine(Root, "out"), new MockFileData("a file where the folder should be"));
		Env["GITHUB_ACTIONS"] = "true";

		var exit = await Report(["tool"], junit: "out/junit.xml", githubActions: false);

		exit.Should().Be(ExitCode.Io);
		_out.ToString().Should().NotContain("::");
	}

	[Test]
	public async Task ASecretRedactedInTheResultIsInNoReport()
	{
		if (OperatingSystem.IsWindows())
			return;
		const string secret = "hunter2-s3cr3t";
		Env["MYSECRET"] = secret;
		Env["GITHUB_ACTIONS"] = "true";
		Env["GITHUB_WORKSPACE"] = Root;
		Env["GITHUB_STEP_SUMMARY"] = _fs.Path.Combine(Root, "summary.md");

		// A verified result that the secret-printing command will differ from, so the failure and its diff are in every report.
		await Report(["sh", "-c", "echo fine"], runner: ProcessSnapshot.RunAsync);
		AcceptReceived();
		var exit = await Report(["sh", "-c", $"echo {secret}"], junit: "out/junit.xml", redactEnv: ["MYSECRET"], runner: ProcessSnapshot.RunAsync);

		exit.Should().Be(ExitCode.Pending);
		var reports = new[] { _fs.File.ReadAllText(JunitFile), _out.ToString(), _err.ToString(), _fs.File.ReadAllText(_fs.Path.Combine(Root, "summary.md")) };
		reports[0].Should().Contain("<failure").And.Contain("redacted");
		reports.Should().OnlyContain(r => !r.Contains(secret, StringComparison.Ordinal));
	}
}
