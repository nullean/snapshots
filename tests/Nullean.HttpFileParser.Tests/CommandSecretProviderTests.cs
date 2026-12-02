using AwesomeAssertions;

namespace Nullean.HttpFileParser.Tests;

public class CommandSecretProviderTests
{
	private sealed class ManualTime : TimeProvider
	{
		public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

		public override DateTimeOffset GetUtcNow() => Now;
	}

	/// <summary>Each run appends a line to a counter file and prints <c>tok-{runs so far}</c>.</summary>
	private static (CommandSecretProvider Provider, string Counter) Counting(TimeSpan lifetime, TimeProvider time)
	{
		var counter = Path.Combine(TempDir.Create(), "runs");
		var provider = new CommandSecretProvider(
			"sh",
			["-c", "echo x >> \"$1\"; echo tok-$(wc -l < \"$1\" | tr -d ' ')", "sh", counter],
			lifetime,
			timeProvider: time
		);
		return (provider, counter);
	}

	private static int Runs(string counter) => File.ReadAllLines(counter).Length;

	[Test]
	public void KeepsTheValueUntilItExpires()
	{
		if (OperatingSystem.IsWindows())
			return;
		var time = new ManualTime();
		var (provider, counter) = Counting(TimeSpan.FromMinutes(5), time);

		provider.GetValue().Should().Be("tok-1");
		time.Now += TimeSpan.FromMinutes(4);
		provider.GetValue().Should().Be("tok-1");
		Runs(counter).Should().Be(1);

		time.Now += TimeSpan.FromMinutes(2);
		provider.GetValue().Should().Be("tok-2");
		Runs(counter).Should().Be(2);

		provider.Invalidate();
		provider.GetValue().Should().Be("tok-3");
	}

	[Test]
	public void ZeroLifetimeRunsEveryTime()
	{
		if (OperatingSystem.IsWindows())
			return;
		var (provider, counter) = Counting(TimeSpan.Zero, new ManualTime());
		provider.GetValue().Should().Be("tok-1");
		provider.GetValue().Should().Be("tok-2");
		Runs(counter).Should().Be(2);
	}

	[Test]
	public void AFailingCommandThrowsWithoutItsOutput()
	{
		if (OperatingSystem.IsWindows())
			return;
		var provider = new CommandSecretProvider("sh", ["-c", "echo leaked-token-value; echo login expired >&2; exit 3"]);
		var act = () => provider.GetValue();
		var message = act.Should().Throw<SecretProviderException>().Which.Message;
		message.Should().Contain("exited with code 3").And.Contain("login expired").And.NotContain("leaked-token-value");
	}

	[Test]
	public void EmptyOutputAndAMissingCommandThrow()
	{
		if (OperatingSystem.IsWindows())
			return;
		var empty = new CommandSecretProvider("sh", ["-c", "true"]);
		((Action)(() => empty.GetValue())).Should().Throw<SecretProviderException>().WithMessage("*printed nothing*");
		var missing = new CommandSecretProvider("definitely-not-a-command-xyz");
		((Action)(() => missing.GetValue())).Should().Throw<SecretProviderException>().WithMessage("*did not start*");
	}

	[Test]
	public async Task AnswersSecretsInARunAndRedactsTheValue()
	{
		if (OperatingSystem.IsWindows())
			return;
		await using var server = new TestServer();
		var provider = new CommandSecretProvider("sh", ["-c", "echo run-token-0123456789"], TimeSpan.FromMinutes(1));
		var dir = TempDir.Create();
		var path = Path.Combine(dir, "api.http");
		File.WriteAllText(path, "GET {{host}}/echo\nX-Echo: {{$secret Token}}");
		var file = HttpFile.Load(path);
		using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = server.BaseAddress };
		var options = new HttpFileRunOptions
		{
			Variables = new Dictionary<string, string> { ["host"] = server.BaseAddress.ToString().TrimEnd('/') },
			Secrets = CommandSecretProvider.Lookup(new Dictionary<string, CommandSecretProvider> { ["Token"] = provider }),
		};

		var result = await HttpFileRunner.RunAsync(file, client, options);
		result.Failure.Should().BeNull(result.Failure?.ToString());
		result.Exchanges[0].Response.GetHeaderValues("X-Echo-Back").Single().Should().Be("run-token-0123456789");

		// A provider that fails is a failed run naming the secret, not an exception, and not the value.
		var broken = new CommandSecretProvider("sh", ["-c", "exit 1"]);
		var failed = await HttpFileRunner.RunAsync(
			file,
			client,
			new HttpFileRunOptions
			{
				Variables = options.Variables,
				Secrets = CommandSecretProvider.Lookup(new Dictionary<string, CommandSecretProvider> { ["Token"] = broken }),
			}
		);
		failed.Failure.Should().NotBeNull();
		failed.Failure.ToString().Should().Contain("secret 'Token'").And.Contain("exited with code 1");
	}

	[Test]
	public async Task AFailingProviderFailsEveryEachCaseOfAContinuingRequestAndNamesTheCase()
	{
		if (OperatingSystem.IsWindows())
			return;
		await using var server = new TestServer();
		var path = Path.Combine(TempDir.Create(), "api.http");
		File.WriteAllText(path, "# @continue-on-failure\n# @each n in a, b\nGET {{host}}/echo?n={{n}}\nX-Echo: {{$secret Token}}\n\n###\nGET {{host}}/target");
		var broken = new CommandSecretProvider("sh", ["-c", "exit 1"]);

		var result = await HttpFileRunner.RunAsync(
			HttpFile.Load(path),
			options: new HttpFileRunOptions
			{
				Variables = new Dictionary<string, string> { ["host"] = server.BaseAddress.ToString().TrimEnd('/') },
				Secrets = CommandSecretProvider.Lookup(new Dictionary<string, CommandSecretProvider> { ["Token"] = broken }),
			}
		);

		result.Failures.Select(f => f.Case).Should().Equal("n=a", "n=b");
		result.Failures.Should().OnlyContain(f => f.Message.Contains("secret 'Token'", StringComparison.Ordinal));
		result.Exchanges.Should().ContainSingle("the request after the cases still ran");
	}

	[Test]
	public void LookupFallsBackForOtherNames()
	{
		var lookup = CommandSecretProvider.Lookup(new Dictionary<string, CommandSecretProvider>(), name => name == "A" ? "a-value" : null);
		lookup("A").Should().Be("a-value");
		lookup("B").Should().BeNull();
	}
}
