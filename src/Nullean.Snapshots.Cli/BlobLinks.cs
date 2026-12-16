using System.IO.Abstractions;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// Where the repository's files are on GitHub for the branch the tests ran on, so the page can link a path to its file:
/// <c>https://github.com/owner/repo/blob/branch</c>. The branch and not the commit, because the branch is what a reviewer follows; for a pull
/// request from a fork it is the fork's repository and branch, and without a branch it is the commit.
/// </summary>
internal static partial class BlobLinks
{
	[GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant)]
	private static partial Regex Slug();

	/// <summary>For a job of the repository itself: a push, or a <c>pull_request</c> from a branch of it or of a fork.</summary>
	public static string? ForJob(IFileSystem fs, IReadOnlyDictionary<string, string?> env, string root)
	{
		string? Get(string name) => env.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

		var slug = Get("GITHUB_REPOSITORY");
		string? branch = Get("GITHUB_HEAD_REF");
		if (Get("GITHUB_EVENT_NAME") == "pull_request" && Get("GITHUB_EVENT_PATH") is { } path && fs.File.Exists(path))
		{
			try
			{
				using var document = JsonDocument.Parse(fs.File.ReadAllText(path, Encoding.UTF8));
				var head = document.RootElement.GetProperty("pull_request").GetProperty("head");
				slug = head.GetProperty("repo").GetProperty("full_name").GetString() ?? slug;
				branch = head.GetProperty("ref").GetString() ?? branch;
			}
			catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IOException)
			{
				// The event is not the shape we know: the environment's own names are still right for a same-repository run.
			}
		}
		else if (branch is null && Get("GITHUB_REF_TYPE") is "branch" or "tag")
			branch = Get("GITHUB_REF_NAME");

		branch ??= Get("GITHUB_SHA");
		return Build(Get("GITHUB_SERVER_URL"), slug, branch, Prefix(fs, Get("GITHUB_WORKSPACE"), root));
	}

	public static string? Build(string? server, string? slug, string? branch, string prefix = "")
	{
		if (
			server is null || !server.StartsWith("https://", StringComparison.Ordinal) || slug is null || !Slug().IsMatch(slug) || string.IsNullOrWhiteSpace(
				branch
			)
		)
			return null;
		var escaped = string.Join('/', branch.Split('/').Select(Uri.EscapeDataString));
		return $"{server.TrimEnd('/')}/{slug}/blob/{escaped}{prefix}";
	}

	/// <summary>The folder <paramref name="root"/> is inside the workspace, as <c>/sub/folder</c>, or empty when it is the workspace.</summary>
	private static string Prefix(IFileSystem fs, string? workspace, string root)
	{
		if (workspace is null)
			return string.Empty;
		var relative = fs.Path.GetRelativePath(workspace, root).Replace('\\', '/');
		if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || fs.Path.IsPathRooted(relative))
			return string.Empty;
		return "/" + string.Join('/', relative.Split('/').Select(Uri.EscapeDataString));
	}
}
