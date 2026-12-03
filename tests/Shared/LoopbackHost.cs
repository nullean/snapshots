using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Nullean.Snapshots.TestHosting;

/// <summary>
/// An in-process HTTP server on a port the operating system gave it. Kestrel binds <c>127.0.0.1:0</c> itself and reports the
/// port, so the port is never released between choosing it and listening on it: picking a free port first and binding it
/// afterwards races with every other test process doing the same.
/// </summary>
internal sealed class LoopbackHost : IAsyncDisposable
{
	private readonly WebApplication _app;

	public LoopbackHost(RequestDelegate handler)
	{
		var builder = WebApplication.CreateSlimBuilder();
		builder.Logging.ClearProviders();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		_app = builder.Build();
		_app.Run(handler);
		_app.Start();
		Port = new Uri(_app.Urls.First()).Port;
	}

	public int Port { get; }

	public async ValueTask DisposeAsync()
	{
		// A request still in flight must not hold the teardown for the default 30 s.
		using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(1));
		try
		{
			await _app.StopAsync(grace.Token);
		}
		catch (OperationCanceledException) { }
		await _app.DisposeAsync();
	}
}
