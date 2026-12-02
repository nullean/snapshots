using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;

namespace Nullean.Snapshots.Http.Tests;

/// <summary>The authenticated proxy, in front of an upstream that records the headers it received.</summary>
public class AuthProxyTests
{
	/// <summary>An upstream answering <c>/echo</c> with the received headers, one per line, and <c>/gzip</c> with a gzipped body and its own framing headers.</summary>
	private sealed class Upstream : IDisposable
	{
		private readonly HttpListener _listener = new();
		public int Port { get; }
		public List<string> Received { get; } = [];
		public string Body { get; private set; } = "";

		public Upstream()
		{
			for (var attempt = 1; ; attempt++)
			{
				var port = TestServer.FreePort();
				var listener = new HttpListener();
				listener.Prefixes.Add($"http://127.0.0.1:{port}/");
				try
				{
					listener.Start();
				}
				catch (HttpListenerException) when (attempt < 10)
				{
					listener.Close();
					continue;
				}
				_listener = listener;
				Port = port;
				break;
			}
			_ = Task.Run(Loop);
		}

		public Uri Address => new($"http://127.0.0.1:{Port}/");

		private async Task Loop()
		{
			while (true)
			{
				HttpListenerContext context;
				try
				{
					context = await _listener.GetContextAsync();
				}
				catch (Exception)
				{
					return;
				}
				var request = context.Request;
				var response = context.Response;
				Received.Clear();
				foreach (var name in request.Headers.AllKeys)
					foreach (var value in request.Headers.GetValues(name!)!)
						Received.Add($"{name}: {value}");
				using (var reader = new StreamReader(request.InputStream))
					Body = reader.ReadToEnd();
				if (request.Url!.AbsolutePath == "/gzip")
				{
					using var compressed = new MemoryStream();
					using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, true))
						gzip.Write(Encoding.UTF8.GetBytes(new string('a', 5000)));
					var bytes = compressed.ToArray();
					response.ContentType = "text/plain";
					response.AddHeader("Content-Encoding", "gzip");
					response.ContentLength64 = bytes.Length;
					response.OutputStream.Write(bytes);
				}
				else
				{
					var bytes = Encoding.UTF8.GetBytes(string.Join("\n", Received));
					response.ContentType = "text/plain";
					response.ContentLength64 = bytes.Length;
					response.OutputStream.Write(bytes);
				}
				response.Close();
			}
		}

		public void Dispose() => _listener.Close();
	}

	private static HttpClient Plain() => new(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None });

	[Test]
	public async Task InjectsABearerHeaderAndReadsTheTokenPerRequest()
	{
		using var upstream = new Upstream();
		var token = "first-token";
		using var proxy = AuthProxy.StartBearer(upstream.Address, () => token);
		using var client = Plain();

		var one = await client.GetStringAsync(new Uri(proxy.Url, "echo?x=1"));
		one.Should().Contain("Authorization: Bearer first-token");

		token = "second-token";
		var two = await client.GetStringAsync(new Uri(proxy.Url, "echo"));
		two.Should().Contain("Authorization: Bearer second-token").And.NotContain("first-token");
	}

	[Test]
	public async Task MatchesHeaderNamesCaseInsensitively()
	{
		using var upstream = new Upstream();
		using var proxy = AuthProxy.Start(upstream.Address, new Dictionary<string, Func<string>> { ["Authorization"] = () => "Bearer injected" });

		// A raw client, so the names go on the wire exactly as written, like a Node fetch sending lowercase ones.
		using var tcp = new TcpClient();
		await tcp.ConnectAsync(IPAddress.Loopback, proxy.Url.Port);
		await using var stream = tcp.GetStream();
		var request =
			$"GET /echo HTTP/1.1\r\nhost: 127.0.0.1:{proxy.Url.Port}\r\nauthorization: Bearer client-own\r\ncontent-type: application/json\r\nconnection: close\r\n\r\n";
		await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
		using var reader = new StreamReader(stream, Encoding.UTF8);
		var text = await reader.ReadToEndAsync();

		text.Should().StartWith("HTTP/1.1 200");
		var received = upstream.Received.Where(h => h.StartsWith("authorization:", StringComparison.OrdinalIgnoreCase)).ToList();
		received.Should().ContainSingle().Which.Should().EndWith("Bearer injected");
		upstream.Received.Should().Contain(h => h.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase) && h.EndsWith("application/json"));
	}

	[Test]
	public async Task DoesNotForwardEncodingLengthOrHostHeaders()
	{
		using var upstream = new Upstream();
		using var proxy = AuthProxy.StartBearer(upstream.Address, () => "t");
		using var client = Plain();
		using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(proxy.Url, "echo"))
		{
			Content = new StringContent("hello", Encoding.UTF8, "text/plain")
		};
		message.Headers.TryAddWithoutValidation("Accept-Encoding", "x-client-encoding");

		using var response = await client.SendAsync(message);
		var echoed = await response.Content.ReadAsStringAsync();

		upstream.Received.Should().NotContain(h => h.Contains("x-client-encoding", StringComparison.Ordinal));
		echoed.Should().NotContain("Transfer-Encoding");
		upstream.Body.Should().Be("hello");
		// The upstream sees the body's real length and its own host, not the proxy's.
		upstream.Received.Should().Contain("Content-Length: 5");
		upstream.Received.Should().Contain(h => h.StartsWith("Host: 127.0.0.1:" + upstream.Port, StringComparison.Ordinal));
	}

	[Test]
	public async Task SendsADecodedBodyWithItsOwnLength()
	{
		using var upstream = new Upstream();
		using var proxy = AuthProxy.StartBearer(upstream.Address, () => "t");
		// No automatic decompression in the client: a forwarded Content-Encoding or the upstream's compressed length would show here.
		using var client = Plain();

		using var response = await client.GetAsync(new Uri(proxy.Url, "gzip"));
		var body = await response.Content.ReadAsStringAsync();

		body.Should().Be(new string('a', 5000));
		response.Content.Headers.ContentEncoding.Should().BeEmpty();
		response.Content.Headers.ContentLength.Should().Be(5000);
	}

	private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			Task.FromResult(respond(request));
	}

	[Test]
	public async Task DropsTheUpstreamsFramingHeadersFromTheResponse()
	{
		// A transport that already decoded the body but left the headers that described the encoded one: forwarded
		// as they are, the client would try to decode plain text and stop at the wrong length.
		var handler = new StubHandler(_ =>
		{
			var content = new ByteArrayContent(Encoding.UTF8.GetBytes("decoded body"));
			content.Headers.ContentEncoding.Add("gzip");
			content.Headers.ContentLength = 999;
			var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
			response.Headers.TransferEncodingChunked = false;
			response.Headers.TryAddWithoutValidation("X-Kept", "yes");
			return response;
		});
		using var proxy = AuthProxy.StartBearer(new Uri("http://upstream.invalid/"), () => "t", handler);
		using var client = Plain();

		using var response = await client.GetAsync(new Uri(proxy.Url, "x"));

		(await response.Content.ReadAsStringAsync()).Should().Be("decoded body");
		response.Content.Headers.ContentEncoding.Should().BeEmpty();
		response.Content.Headers.ContentLength.Should().Be(12);
		response.Headers.GetValues("X-Kept").Should().Equal("yes");
	}
}
