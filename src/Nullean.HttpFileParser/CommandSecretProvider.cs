using System.Diagnostics;
using System.Text;

namespace Nullean.HttpFileParser;

/// <summary>
/// A secret from a command: runs it, takes its standard output (trimmed) as the value and keeps that until it expires,
/// then runs it again. Any login mechanism that can print a token (an OAuth client, <c>az</c>, <c>gh auth token</c>)
/// plugs in this way. Use <see cref="Lookup"/> to hand providers to <see cref="HttpFileRunOptions.Secrets"/>.
/// </summary>
/// <remarks>
/// The command runs directly, not through a shell. Its output is never logged and a failure message never contains it;
/// it does carry the first line of the command's standard error, so the command must not print a secret there.
/// </remarks>
public sealed class CommandSecretProvider
{
	private readonly string _fileName;
	private readonly string[] _arguments;
	private readonly string? _workingDirectory;
	private readonly TimeSpan _lifetime;
	private readonly TimeProvider _time;
	private readonly TimeSpan _timeout;
	private readonly Lock _gate = new();
	private string? _value;
	private DateTimeOffset _expires;

	/// <param name="fileName">The executable to run.</param>
	/// <param name="arguments">Its arguments, passed as they are.</param>
	/// <param name="lifetime">How long a value is kept before the command runs again; <see cref="TimeSpan.Zero"/> runs it on every read.</param>
	/// <param name="workingDirectory">The command's working directory; defaults to the current one.</param>
	/// <param name="timeProvider">The clock for the expiry; defaults to the system clock.</param>
	/// <param name="timeout">How long the command may run; defaults to 60 seconds.</param>
	public CommandSecretProvider(
		string fileName,
		IEnumerable<string>? arguments = null,
		TimeSpan lifetime = default,
		string? workingDirectory = null,
		TimeProvider? timeProvider = null,
		TimeSpan? timeout = null
	)
	{
		ArgumentException.ThrowIfNullOrEmpty(fileName);
		ArgumentOutOfRangeException.ThrowIfLessThan(lifetime, TimeSpan.Zero);
		_fileName = fileName;
		_arguments = arguments is null ? [] : [.. arguments];
		_lifetime = lifetime;
		_workingDirectory = workingDirectory;
		_time = timeProvider ?? TimeProvider.System;
		_timeout = timeout ?? TimeSpan.FromSeconds(60);
	}

	/// <summary>The current value, running the command when there is none yet or it has expired. Throws <see cref="SecretProviderException"/> when the command fails or prints nothing.</summary>
	public string GetValue()
	{
		lock (_gate)
		{
			if (_value is not null && _time.GetUtcNow() < _expires)
				return _value;
			_value = null;
			var value = Run();
			_value = value;
			_expires = _time.GetUtcNow() + _lifetime;
			return value;
		}
	}

	/// <summary>Drops the kept value, so the next read runs the command again.</summary>
	public void Invalidate()
	{
		lock (_gate)
			_value = null;
	}

	/// <summary>
	/// A <see cref="HttpFileRunOptions.Secrets"/> function answering the names in <paramref name="providers"/> (compared
	/// case-sensitively) from their provider, and every other name from <paramref name="fallback"/>.
	/// </summary>
	public static Func<string, string?> Lookup(IReadOnlyDictionary<string, CommandSecretProvider> providers, Func<string, string?>? fallback = null)
	{
		ArgumentNullException.ThrowIfNull(providers);
		var copy = new Dictionary<string, CommandSecretProvider>(providers, StringComparer.Ordinal);
		return name => copy.TryGetValue(name, out var provider) ? provider.GetValue() : fallback?.Invoke(name);
	}

	private string Run()
	{
		var info = new ProcessStartInfo(_fileName)
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			RedirectStandardInput = true,
			UseShellExecute = false,
			CreateNoWindow = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8,
		};
		foreach (var argument in _arguments)
			info.ArgumentList.Add(argument);
		if (_workingDirectory is not null)
			info.WorkingDirectory = _workingDirectory;

		Process process;
		try
		{
			process = Process.Start(info) ?? throw new SecretProviderException($"secret command '{_fileName}' did not start");
		}
		catch (System.ComponentModel.Win32Exception e)
		{
			throw new SecretProviderException($"secret command '{_fileName}' did not start: {e.Message}");
		}

		using (process)
		{
			process.StandardInput.Close();
			var stdout = process.StandardOutput.ReadToEndAsync();
			var stderr = process.StandardError.ReadToEndAsync();
			if (!process.WaitForExit(_timeout))
			{
				try
				{
					process.Kill(entireProcessTree: true);
				}
				catch (InvalidOperationException) { }
				throw new SecretProviderException($"secret command '{_fileName}' did not finish within {_timeout.TotalSeconds:0} seconds");
			}
			var output = stdout.GetAwaiter().GetResult().Trim();
			if (process.ExitCode != 0)
			{
				var first = stderr.GetAwaiter().GetResult().Split('\n', 2)[0].Trim();
				if (first.Length > 200)
					first = first[..200] + "...";
				throw new SecretProviderException($"secret command '{_fileName}' exited with code {process.ExitCode}" + (first.Length > 0 ? $": {first}" : ""));
			}
			if (output.Length == 0)
				throw new SecretProviderException($"secret command '{_fileName}' printed nothing on standard output");
			return output;
		}
	}
}

/// <summary>A <see cref="CommandSecretProvider"/> could not produce a value. A run reports it as a failed run, naming the secret.</summary>
public sealed class SecretProviderException(string message) : InvalidOperationException(message);
