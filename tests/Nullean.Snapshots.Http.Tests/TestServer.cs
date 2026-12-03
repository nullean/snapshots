using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Nullean.Snapshots.Http.Tests;

/// <summary>An in-process HTTP server on a port the operating system gave it, with the endpoints the HTTP snapshot tests need.</summary>
internal sealed class TestServer : IAsyncDisposable
{
	public const string Token = "tok-0123456789";

	private static readonly Lazy<TestServer> SharedServer = new(
		() =>
		{
			var server = new TestServer();
			AppDomain.CurrentDomain.ProcessExit += (_, _) => server.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
			return server;
		},
		LazyThreadSafetyMode.ExecutionAndPublication
	);

	/// <summary>One server for the whole test process, started on first use.</summary>
	public static TestServer Shared => SharedServer.Value;

	private readonly WebApplication _app;

	/// <summary>The preview of a site: <c>/api/catalog</c> has another value, and an extra property.</summary>
	private readonly bool _preview;

	/// <remarks>
	/// Kestrel binds <c>127.0.0.1:0</c> itself and reports the port it got, so the port is never released between choosing it
	/// and listening on it. Picking a free port and binding it afterwards races with every other test process doing the same.
	/// </remarks>
	public TestServer(bool preview = false)
	{
		_preview = preview;
		var builder = WebApplication.CreateSlimBuilder();
		builder.Logging.ClearProviders();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		_app = builder.Build();
		_app.Run(HandleAsync);
		_app.Start();
		Port = new Uri(_app.Urls.First()).Port;
	}

	public int Port { get; }

	/// <summary><c>http://localhost:{port}</c>, without a trailing slash, as a <c>{{host}}</c> variable.</summary>
	public string Host => $"http://localhost:{Port}";

	public Uri BaseAddress => new($"http://localhost:{Port}/");

	/// <summary>
	/// A port that refuses connections. A port from <see cref="FreePort"/> is released at once, so a test that expects a
	/// refusal there can find another test's server listening on it. Port 1 is well-known: outside the range ports are
	/// handed out from, so no parallel test's server can take it, and a connection to it is refused on every platform.
	/// (A bound socket that never listens does not do: macOS drops the connection and the connect times out.)
	/// </summary>
	public const int RefusedPort = 1;

	/// <remarks>Released at once: another process can take it before the caller binds it. Prefer a server that binds port 0 itself.</remarks>
	public static int FreePort()
	{
		var socket = new TcpListener(IPAddress.Loopback, 0);
		socket.Start();
		var port = ((IPEndPoint)socket.LocalEndpoint).Port;
		socket.Stop();
		return port;
	}

	private async Task HandleAsync(HttpContext context)
	{
		var request = context.Request;
		var response = context.Response;
		using var reader = new StreamReader(request.Body, Encoding.UTF8);
		var body = await reader.ReadToEndAsync();
		switch (request.Path.Value)
		{
			case "/api/login" when request.Method == "POST":
				await Json(response, 200, $$"""{"token":"{{Token}}","user":{"name":"ada","roles":["admin","dev"]} }""");
				break;
			case "/api/orders":
				if (request.Headers.Authorization == "Bearer " + Token)
					await Json(response, 200, /*lang=json,strict*/ """{"orders":[{"id":1,"total":12.5},{"id":2,"total":3}]}""");
				else
					await Json(response, 401, /*lang=json,strict*/ """{"error":"unauthorized"}""");
				break;
			case "/api/catalog":
				// "self" holds this server's own address, as a page that links to itself does: only the origin scrub makes two sites equal.
				await Json(
					response,
					200,
					_preview
						? $$"""{"items":[{"sku":"a","price":2.5,"badge":"new"},{"sku":"b","price":4}],"home":"http://preview.test/catalog","self":"{{Host}}/api/catalog"}"""
						: $$"""{"items":[{"sku":"a","price":1.5},{"sku":"b","price":3}],"home":"http://prod.test/catalog","self":"{{Host}}/api/catalog"}"""
				);
				break;
			case "/api/whoami":
				await Json(response, 200, $$"""{"user":"{{request.Query["user"]}}"}""");
				break;
			case "/api/echo":
				// Echoes what it was sent, in its body and a header, as a careless server would: secrets included.
				var key = request.Headers["X-Api-Key"].ToString();
				response.Headers["X-Echo"] = key;
				response.Headers["Set-Cookie"] = "session=" + key;
				await Json(response, 200, $$"""{"key":"{{key}}","escaped":"{{Escape(key)}}","body":""" + System.Text.Json.JsonSerializer.Serialize(body) + "}");
				break;
			case "/api/text":
				await Text(response, 200, "line one\n## not a section\n\nstatus: 500\n> quoted");
				break;
			case "/api/binary":
				response.StatusCode = 200;
				response.ContentType = "image/png";
				await Write(response, [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0x00]);
				break;
			case "/api/gzip":
				await Compressed(response, "gzip", s => new GZipStream(s, CompressionLevel.Fastest), /*lang=json,strict*/ """{"zipped":true}""");
				break;
			case "/api/plain":
				await Json(response, 200, /*lang=json,strict*/ """{"zipped":true}""");
				break;
			case "/api/created":
				response.Headers.Location = "/api/orders/3";
				response.Headers["X-Request-Id"] = "r-1";
				response.Headers["Authorization"] = "Bearer leaked";
				await Json(response, 201, /*lang=json,strict*/ """{"id":3}""");
				break;
			case "/api/invalid-json":
				await Json(response, 200, "{not json");
				break;
			default:
				await Text(response, 404, "not found");
				break;
		}
	}

	// Every character as a \uXXXX escape: valid JSON that never contains the value as written.
	private static string Escape(string value) => string.Concat(value.Select(c => $"\\u{(int)c:X4}"));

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

	private static Task Compressed(HttpResponse response, string encoding, Func<Stream, Stream> compressor, string json)
	{
		using var buffer = new MemoryStream();
		using (var compress = compressor(buffer))
			compress.Write(Encoding.UTF8.GetBytes(json));
		response.StatusCode = 200;
		response.ContentType = "application/json; charset=utf-8";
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
		using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(1));
		try
		{
			await _app.StopAsync(grace.Token);
		}
		catch (OperationCanceledException) { }
		await _app.DisposeAsync();
	}
}
