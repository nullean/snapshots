using System.Text;
using Microsoft.AspNetCore.Http;
using Nullean.Snapshots.TestHosting;

namespace Nullean.Snapshots.Browser.Tests;

/// <summary>
/// A local page that posts to /save when its button is clicked, and records the user agent, the <c>X-Run</c> header and
/// the method of every request it receives.
/// </summary>
internal sealed class RunOptionsServer : IAsyncDisposable
{
	private const string Page =
		"""
		<!doctype html><title>Run</title><link rel="icon" href="data:,">
		<button id="save" onclick="fetch('/save', { method: 'POST', body: 'x' })">Save</button>
		""";

	private readonly LoopbackHost _host;
	private readonly List<string> _userAgents = [];
	private readonly List<string> _runHeaders = [];
	private readonly List<string> _methods = [];

	public RunOptionsServer()
	{
		_host = new LoopbackHost(HandleAsync);
		Url = $"http://localhost:{_host.Port}/";
	}

	public string Url { get; }

	public IReadOnlyList<string> UserAgents => Snapshot(_userAgents);
	public IReadOnlyList<string> RunHeaders => Snapshot(_runHeaders);
	public IReadOnlyList<string> Methods => Snapshot(_methods);

	private static string[] Snapshot(List<string> list)
	{
		lock (list)
			return [.. list];
	}

	private async Task HandleAsync(HttpContext context)
	{
		Record(_userAgents, context.Request.Headers.UserAgent.ToString());
		Record(_runHeaders, context.Request.Headers["X-Run"].ToString());
		Record(_methods, context.Request.Method + " " + context.Request.Path.Value);
		context.Response.ContentType = "text/html; charset=utf-8";
		await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(Page));
	}

	private static void Record(List<string> list, string value)
	{
		lock (list)
			list.Add(value);
	}

	public ValueTask DisposeAsync() => _host.DisposeAsync();
}
