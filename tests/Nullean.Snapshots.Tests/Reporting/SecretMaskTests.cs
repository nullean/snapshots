using AwesomeAssertions;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Tests.Reporting;

public class SecretMaskTests
{
	// Shapes only: none of these is a real credential.
	private const string GitHubToken = "ghp_0123456789abcdefghijABCDEFGHIJ012345";
	private const string FineGrained = "github_pat_11ABCDEFG0abcdefghijkl_0123456789abcdefghijklmnopqrstuvwxyz";
	private const string AwsKey = "AKIAIOSFODNN7EXAMPLE";
	private const string Jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dBjftJeZ4CVPmB92K27uhbUJU1p1r";

	[Test]
	[Arguments(GitHubToken)]
	[Arguments(FineGrained)]
	[Arguments(AwsKey)]
	[Arguments(Jwt)]
	public void MasksTheShapeOfAWellKnownCredential(string secret)
	{
		var mask = new SecretMask();

		var masked = mask.Apply($"before {secret} after");

		masked.Should().Be("before *** after");
		mask.Count.Should().Be(1);
	}

	[Test]
	public void MasksAPrivateKeyBlockAndWhatFollowsAnUnterminatedOne()
	{
		var mask = new SecretMask();

		mask.Apply("a\n-----BEGIN RSA PRIVATE KEY-----\nMIIabc\ndef\n-----END RSA PRIVATE KEY-----\nb").Should().Be("a\n***\nb");
		mask.Apply("x\n-----BEGIN PRIVATE KEY-----\nMIIabc\nnever ends").Should().Be("x\n***");
	}

	[Test]
	[Arguments("Authorization: Bearer abc.def", "Authorization: ***")]
	[Arguments("authorization: Basic dXNlcjpwYXNz", "authorization: ***")]
	[Arguments("Cookie: session=abc; theme=dark", "Cookie: ***")]
	[Arguments("""{"authorization": "Bearer abc"}""", """{"authorization": "***"}""")]
	[Arguments("x-api-key=0123456789", "x-api-key=***")]
	public void MasksTheValueOfACredentialHeaderAndKeepsTheName(string text, string expected) => new SecretMask().Apply(text).Should().Be(expected);

	[Test]
	public void MasksTheValueOfAnEnvironmentVariableNamedLikeASecret()
	{
		var mask = new SecretMask(environment: new Dictionary<string, string?>
		{
			["DEPLOY_TOKEN"] = "plainvalue-123",
			["Db_Password"] = "hunter2-hunter2",
			["PATH"] = "/usr/bin:/bin:/usr/local/bin",
			["SHORT_SECRET"] = "abc",
			["EMPTY_KEY"] = null,
		});

		mask
			.Apply("t=plainvalue-123 p=hunter2-hunter2 path=/usr/bin:/bin:/usr/local/bin s=abc")
			.Should()
			.Be("t=*** p=*** path=/usr/bin:/bin:/usr/local/bin s=abc");
		mask.Count.Should().Be(2);
	}

	[Test]
	public void AValueThatContainsAnotherIsMaskedWhole()
	{
		var mask = new SecretMask(environment: new Dictionary<string, string?> { ["A_TOKEN"] = "abcdefgh", ["B_TOKEN"] = "abcdefghijkl" });

		mask.Apply("x abcdefghijkl y").Should().Be("x *** y");
	}

	[Test]
	public void MasksWhatACustomPatternMatches()
	{
		var mask = new SecretMask(["acme-[0-9]{4}"]);

		mask.Apply("id acme-1234 and acme-99").Should().Be("id *** and acme-99");
	}

	[Test]
	public void AnInvalidCustomPatternSaysWhich()
	{
		var invalid = () => new SecretMask(["(unclosed"]);

		invalid.Should().Throw<ArgumentException>().WithMessage("*'(unclosed'*not a valid regular expression*");
	}

	[Test]
	public void CountsEveryMaskedValueButNeverCountsAMaskTwice()
	{
		var mask = new SecretMask();

		mask.Apply($"{GitHubToken} {GitHubToken}");
		mask.Count.Should().Be(2);
		mask.Apply("authorization: ***");
		mask.Count.Should().Be(2, "a value that is already a mask is not a secret");
	}

	[Test]
	public void LogMasksListsOnlyValuesSafeToRegisterWithTheRunner()
	{
		var mask = new SecretMask();
		mask.Apply($"{GitHubToken}\nCookie: a=b\n-----BEGIN PRIVATE KEY-----\nabc\n-----END PRIVATE KEY-----");

		mask.LogMasks.Should().Equal(GitHubToken);
	}

	[Test]
	public void TextWithNoSecretIsReturnedAsItWas()
	{
		var mask = new SecretMask();
		const string text = "the quick\nbrown fox: 12345678901234567890";

		mask.Apply(text).Should().BeSameAs(text);
		mask.Count.Should().Be(0);
	}
}
