using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Nullean.Snapshots.Http;

/// <summary>
/// A local reverse proxy that adds headers to every request it passes to an upstream server, for a tool that cannot be
/// configured to send them (a validator that only knows an unauthenticated server, pointed at a bearer-token one).
/// Point the tool at <see cref="Url"/>. The header values are read per request, so a token from
/// <c>Nullean.HttpFileParser.CommandSecretProvider</c> is renewed as it expires. Values are never logged or written.
/// </summary>
/// <remarks>
/// Header names match case-insensitively: an injected <c>Authorization</c> replaces the client's own
/// <c>authorization</c>. <c>Host</c>, <c>Accept-Encoding</c> and the framing headers (<c>Content-Length</c>,
/// <c>Transfer-Encoding</c>, <c>Content-Encoding</c>) are not forwarded in either direction: the proxy asks the upstream
/// for a decoded body and sends the client that body with its own length, so decompression on one side cannot desync
/// the framing on the other. Bodies are buffered, which suits API calls, not streaming.
/// </remarks>
public sealed class AuthProxy : IDisposable
{
	/// <summary>Headers that describe one hop or the body's framing; never copied from request to upstream or back.</summary>
	private static readonly HashSet<string> NotForwarded =
	[
		with(StringComparer.OrdinalIgnoreCase),
		"Host",
		"Accept-Encoding",
		"Content-Length",
		"Content-Encoding",
		"Transfer-Encoding",
		"Connection",
		"Keep-Alive",
		"Proxy-Connection",
		"TE",
		"Upgrade",
	];

	private readonly HttpListener _listener = new();
	private readonly HttpClient _client;
	private readonly Uri _upstream;
	private readonly Dictionary<string, Func<string>> _headers;
	private readonly CancellationTokenSource _stop = new();
	private readonly Task _loop;

	private AuthProxy(Uri upstream, IReadOnlyDictionary<string, Func<string>> headers, HttpMessageHandler? handler)
	{
		_upstream = upstream;
		_headers = new Dictionary<string, Func<string>>(headers, StringComparer.OrdinalIgnoreCase);
		_client = handler is null
			? new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false })
			: new HttpClient(handler);
		// A free port is picked, released and bound again, so another process can take it in between: pick again.
		for (var attempt = 1; ; attempt++)
		{
			var port = FreePort();
			_listener.Prefixes.Clear();
			_listener.Prefixes.Add($"http://127.0.0.1:{port}/");
			try
			{
				_listener.Start();
			}
			catch (HttpListenerException) when (attempt < 10)
			{
				continue;
			}
			Url = new Uri($"http://127.0.0.1:{port}/");
			break;
		}
		_loop = Task.Run(LoopAsync);
	}

	/// <summary>The address to point the tool at, with a trailing slash. Paths and queries pass through to the upstream.</summary>
	public Uri Url { get; private set; } = null!;

	/// <summary>Starts a proxy to <paramref name="upstream"/> that sets <paramref name="headers"/> (name, then a function giving the value) on every request.</summary>
	/// <param name="upstream">The server to pass requests to.</param>
	/// <param name="headers">The headers to set, replacing the client's own of the same name.</param>
	/// <param name="handler">The upstream transport, for a test; defaults to one that decompresses and does not follow redirects. A handler that decompresses itself is expected.</param>
	public static AuthProxy Start(Uri upstream, IReadOnlyDictionary<string, Func<string>> headers, HttpMessageHandler? handler = null)
	{
		ArgumentNullException.ThrowIfNull(upstream);
		ArgumentNullException.ThrowIfNull(headers);
		return new AuthProxy(upstream, headers, handler);
	}

	/// <summary>Starts a proxy to <paramref name="upstream"/> that sends <c>Authorization: Bearer</c> with the token from <paramref name="token"/>, read per request.</summary>
	public static AuthProxy StartBearer(Uri upstream, Func<string> token, HttpMessageHandler? handler = null)
	{
		ArgumentNullException.ThrowIfNull(token);
		return Start(upstream, new Dictionary<string, Func<string>> { ["Authorization"] = () => "Bearer " + token() }, handler);
	}

	/// <summary>Whether a header is copied from request to upstream and back; the rest is the proxy's to set.</summary>
	internal static bool IsForwarded(string name) => !NotForwarded.Contains(name);

	private async Task LoopAsync()
	{
		while (!_stop.IsCancellationRequested)
		{
			HttpListenerContext context;
			try
			{
				context = await _listener.GetContextAsync().ConfigureAwait(false);
			}
			catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
			{
				return;
			}
			_ = Task.Run(() => HandleAsync(context));
		}
	}

	private async Task HandleAsync(HttpListenerContext context)
	{
		try
		{
			var request = context.Request;
			var target = new Uri(_upstream, request.RawUrl!.TrimStart('/'));
			using var upstreamRequest = new HttpRequestMessage(new HttpMethod(request.HttpMethod), target);

			using var body = new MemoryStream();
			if (request.HasEntityBody)
				await request.InputStream.CopyToAsync(body, _stop.Token).ConfigureAwait(false);
			if (request.HasEntityBody)
			{
				upstreamRequest.Content = new ByteArrayContent(body.ToArray());
			}

			foreach (var name in request.Headers.AllKeys)
			{
				if (name is null || !IsForwarded(name) || _headers.ContainsKey(name))
					continue;
				var values = request.Headers.GetValues(name) ?? [];
				if (!upstreamRequest.Headers.TryAddWithoutValidation(name, values))
				{
					upstreamRequest.Content ??= new ByteArrayContent([]);
					upstreamRequest.Content.Headers.TryAddWithoutValidation(name, values);
				}
			}
			foreach (var (name, value) in _headers)
				upstreamRequest.Headers.TryAddWithoutValidation(name, value());

			using var response = await _client.SendAsync(upstreamRequest, HttpCompletionOption.ResponseContentRead, _stop.Token).ConfigureAwait(false);
			var bytes = await response.Content.ReadAsByteArrayAsync(_stop.Token).ConfigureAwait(false);

			context.Response.StatusCode = (int)response.StatusCode;
			context.Response.StatusDescription = response.ReasonPhrase ?? "";
			Copy(response.Headers, context.Response);
			Copy(response.Content.Headers, context.Response);
			context.Response.ContentLength64 = bytes.Length;
			if (request.HttpMethod != "HEAD")
				await context.Response.OutputStream.WriteAsync(bytes, _stop.Token).ConfigureAwait(false);
			context.Response.Close();
		}
		catch (Exception e) when (e is HttpRequestException or TaskCanceledException or HttpListenerException or IOException or OperationCanceledException)
		{
			try
			{
				context.Response.StatusCode = 502;
				context.Response.Close();
			}
			catch (Exception inner) when (inner is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
		}
	}

	private static void Copy(HttpHeaders from, HttpListenerResponse to)
	{
		foreach (var (name, values) in from)
		{
			if (!IsForwarded(name))
				continue;
			if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
			{
				to.ContentType = string.Join(", ", values);
				continue;
			}
			foreach (var value in values)
				to.AddHeader(name, value);
		}
	}

	private static int FreePort()
	{
		var socket = new TcpListener(IPAddress.Loopback, 0);
		socket.Start();
		var port = ((IPEndPoint)socket.LocalEndpoint).Port;
		socket.Stop();
		return port;
	}

	/// <summary>Stops the proxy.</summary>
	public void Dispose()
	{
		_stop.Cancel();
		_listener.Close();
		try
		{
			_loop.Wait(TimeSpan.FromSeconds(5));
		}
		catch (AggregateException) { }
		_client.Dispose();
		_stop.Dispose();
	}
}
