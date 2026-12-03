using System.Runtime.CompilerServices;

namespace Nullean.Snapshots.Http.Tests;

internal static class TestProcessSetup
{
	// CI points GITHUB_STEP_SUMMARY at a real file and sets GITHUB_ACTIONS. 'snap http run' reads both through the variables a
	// test gives it, never the process's, but the real environment must not leak into a run that reads it by mistake.
	[ModuleInitializer]
	internal static void ClearCiVariables()
	{
		Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", null);
		Environment.SetEnvironmentVariable("GITHUB_ACTIONS", null);
		Environment.SetEnvironmentVariable("GITHUB_WORKSPACE", null);
	}
}
