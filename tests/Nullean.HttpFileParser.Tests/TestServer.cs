using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Nullean.HttpFileParser.Tests;

/// <summary>An in-process HTTP server on a port the operating system gave it, with the endpoints the runner tests need.</summary>
/// <remarks>
/// Kestrel binds <c>127.0.0.1:0</c> itself and reports the port it got, so the port is never released between choosing it
/// and listening on it. Picking a free port and binding it afterwards races with every other test process doing the same.
/// </remarks>
internal sealed class TestServer : IAsyncDisposable
{
	public const string Token = "tok-0123456789";

	private readonly WebApplication _app;

	public TestServer()
	{
		var builder = WebApplication.CreateSlimBuilder();
		builder.Logging.ClearProviders();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		_app = builder.Build();
		_app.Run(HandleAsync);
		_app.Start();
		Port = new Uri(_app.Urls.First()).Port;
	}

	public int Port { get; }

	public Uri BaseAddress => new($"http://localhost:{Port}/");

	/// <summary>
	/// A port that refuses connections. A port the operating system hands out is released at once, so a test that expects a
	/// refusal there can find another test's server listening on it. Port 1 is well-known: outside the range ports are
	/// handed out from, so no parallel test's server can take it, and a connection to it is refused on every platform.
	/// (A bound socket that never listens does not do: macOS drops the connection and the connect times out.)
	/// </summary>
	public const int RefusedPort = 1;

	private static async Task HandleAsync(HttpContext context)
	{
		var request = context.Request;
		var response = context.Response;
		using var reader = new StreamReader(request.Body, Encoding.UTF8);
		var body = await reader.ReadToEndAsync();
		switch (request.Path.Value)
		{
			case "/login" when request.Method == "POST":
				await Json(
					response,
					200,
					$$"""{"token":"{{Token}}","user":{"name":"ada","roles":["admin","dev"]},"echo":{{(body.Length == 0 ? "null" : body)}}}"""
				);
				break;
			case "/secure":
				if (request.Headers.Authorization == "Bearer " + Token)
					await Json(response, 200, /*lang=json,strict*/ """{"ok":true}""");
				else
					await Json(response, 401, /*lang=json,strict*/ """{"ok":false}""");
				break;
			case "/redirect":
				response.StatusCode = 302;
				response.Headers.Location = "/target";
				break;
			case "/redirect-to":
				response.StatusCode = 307;
				response.Headers.Location = request.Query["to"].ToString();
				break;
			case "/redirect-303":
				response.StatusCode = 303;
				response.Headers.Location = "/echo";
				break;
			case "/loop":
				response.StatusCode = 302;
				response.Headers.Location = "/loop";
				break;
			case "/target":
				await Text(response, 200, "target reached");
				break;
			case "/gzip":
				await Compressed(response, "gzip", s => new GZipStream(s, CompressionLevel.Fastest), "zipped hello");
				break;
			case "/brotli":
				await Compressed(response, "br", s => new BrotliStream(s, CompressionLevel.Fastest), "brotli hello");
				break;
			case "/echo":
				var echo = request.Headers["X-Echo"].ToString();
				response.Headers["X-Echo-Back"] = echo;
				await Json(
					response,
					200,
					$$"""{"method":"{{request.Method}}","header":"{{echo}}","q":"{{request.Query["q"]}}","cookie":"{{request.Headers.Cookie}}","contentType":"{{request.ContentType}}","body":{{System.Text.Json.JsonSerializer.Serialize(body)}}}"""
				);
				break;
			case "/slow":
				await Task.Delay(2000);
				await Text(response, 200, "slow");
				break;
			case "/set-cookie":
				response.Headers.Append("Set-Cookie", "session=abc123; Path=/");
				await Text(response, 200, "set");
				break;
			default:
				await Text(response, 404, "not found");
				break;
		}
	}

	private static Task Json(HttpResponse response, int status, string json)
	{
		response.StatusCode = status;
		response.ContentType = "application/json; charset=utf-8";
		return Write(response, Encoding.UTF8.GetBytes(json));
	}

	private static Task Text(HttpResponse response, int status, string text)
	{
		response.StatusCode = status;
		response.ContentType = "text/plain; charset=utf-8";
		return Write(response, Encoding.UTF8.GetBytes(text));
	}

	private static Task Compressed(HttpResponse response, string encoding, Func<Stream, Stream> compressor, string text)
	{
		using var buffer = new MemoryStream();
		using (var compress = compressor(buffer))
			compress.Write(Encoding.UTF8.GetBytes(text));
		response.StatusCode = 200;
		response.ContentType = "text/plain; charset=utf-8";
		response.Headers.ContentEncoding = encoding;
		return Write(response, buffer.ToArray());
	}

	private static Task Write(HttpResponse response, byte[] bytes)
	{
		response.ContentLength = bytes.Length;
		return response.Body.WriteAsync(bytes).AsTask();
	}

	public async ValueTask DisposeAsync()
	{
		// A request still in flight (a test that stopped waiting for /slow) must not hold the teardown for the default 30 s.
		using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(1));
		try
		{
			await _app.StopAsync(grace.Token);
		}
		catch (OperationCanceledException) { }
		await _app.DisposeAsync();
	}
}
