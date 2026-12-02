using System.IO.Abstractions.TestingHelpers;
using AwesomeAssertions;

namespace Nullean.Snapshots.Cli.Tests;

/// <summary>'snap external run' on a mock file system with a fake runner.</summary>
public class ExternalCliTests
{
	private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\repo" : "/repo";

	private readonly MockFileSystem _fs = new();
	private readonly StringWriter _out = new();
	private readonly StringWriter _err = new();
	private readonly List<ExternalCommand> _ran = [];
	private string _stdout = "TLSv1.2\n";

	public ExternalCliTests()
	{
		_fs.AddDirectory(_fs.Path.Combine(Root, ".git"));
		_fs.AddFile(_fs.Path.Combine(Root, "tests", "Acme.Tests", "Acme.Tests.csproj"), new MockFileData("<Project />"));
		_fs.AddDirectory(_fs.Path.Combine(Root, "tests", "Acme.Tests", "obj", "snapshots", "received"));
	}

	private string Verified => _fs.Path.Combine(Root, "tests", "Acme.Tests", ".snapshots", "external", "tls.verified.external");

	private Task<int> Invoke(
		string[] command,
		string? snapshot = "tests/Acme.Tests/external/tls.external",
		double timeout = 60,
		string? cwd = null,
		string[]? env = null,
		string? variant = null
	) =>
		new ExternalCli(
			_fs,
			Root,
			_out,
			_err,
			(c, _) =>
			{
				_ran.Add(c);
				return Task.FromResult(new ExternalResult(c, 0, _stdout, string.Empty, false));
			},
			_ => null
		).RunAsync(command, snapshot, timeout, cwd, env, variant, CancellationToken.None);

	[Test]
	public async Task ANewResultIsPendingAndRunsTheCommandWithItsArguments()
	{
		var exit = await Invoke(["openssl", "s_client", "-tls1_2", "a b"], timeout: 5, cwd: "work", env: ["A=1=2"]);

		exit.Should().Be(ExitCode.Pending);
		_out.ToString().Should().Contain("External snapshot is new");
		_ran.Should().ContainSingle();
		_ran[0].FileName.Should().Be("openssl");
		_ran[0].Arguments.Should().Equal("s_client", "-tls1_2", "a b");
		_ran[0].Timeout.Should().Be(TimeSpan.FromSeconds(5));
		_ran[0].WorkingDirectory.Should().Be(_fs.Path.Combine(Root, "work"));
		_ran[0].Environment.Should().Equal(new Dictionary<string, string?> { ["A"] = "1=2" });
		_fs.AllFiles.Should().Contain(f => f.EndsWith("tls.received.external", StringComparison.Ordinal));
	}

	[Test]
	public async Task AMatchingResultPassesAndAChangedOneFailsWithTheDiff()
	{
		_fs.AddFile(Verified, new MockFileData("## openssl s_client\nexit: 0\n\n--- stdout\nTLSv1.2\n"));

		(await Invoke(["openssl", "s_client"])).Should().Be(ExitCode.Ok);
		_out.ToString().Should().Contain("ok   Acme.Tests/external/tls");

		_stdout = "TLSv1.3\n";
		(await Invoke(["openssl", "s_client"])).Should().Be(ExitCode.Pending);
		_out.ToString().Should().Contain("-TLSv1.2").And.Contain("+TLSv1.3");
	}

	[Test]
	public async Task NeverAcceptsEvenWithTheAcceptVariable()
	{
		var cli = new ExternalCli(
			_fs,
			Root,
			_out,
			_err,
			(c, _) => Task.FromResult(new ExternalResult(c, 0, "x\n", string.Empty, false)),
			k => k == "SNAPSHOT_ACCEPT" ? "1" : null
		);

		(await cli.RunAsync(["tool"], "tests/Acme.Tests/external/tls.external", 5, null, null, null, CancellationToken.None)).Should().Be(ExitCode.Pending);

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
}
