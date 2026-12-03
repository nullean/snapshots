namespace Nullean.Snapshots.Reporting;

/// <summary>How one check of a run ended.</summary>
internal enum CheckStatus
{
	/// <summary>It ran and passed.</summary>
	Passed,

	/// <summary>It ran, or tried to, and did not pass.</summary>
	Failed,

	/// <summary>It did not run: it was not selected, does not apply, or is a known fault.</summary>
	Skipped,
}

/// <summary>A labelled fact shown with a failure: the page it stopped on, the screenshot, and so on.</summary>
/// <param name="Label">What the fact is, such as <c>Page</c>.</param>
/// <param name="Value">The fact.</param>
/// <param name="Code">Show the value as code in the step summary.</param>
/// <param name="InAnnotation">Add the fact to the annotation's message as well as to the summary.</param>
internal sealed record CheckFact(string Label, string Value, bool Code = false, bool InAnnotation = false);

/// <summary>What went wrong in one attempt of a check, in the words each report needs.</summary>
/// <param name="Title">The JUnit <c>message</c>: the step or request that failed, or what kind of failure it is.</param>
/// <param name="Detail">The text of the JUnit failure element.</param>
/// <param name="Message">The error in plain text, as the annotation and the step summary show it.</param>
internal sealed record CheckProblem(string Title, string Detail, string Message)
{
	/// <summary>The step or request that failed. Annotations start with it and the step summary names it with the file and line.</summary>
	public string? Command { get; init; }

	/// <summary>The line of <see cref="CheckResult.File"/> the failure is at.</summary>
	public int? Line { get; init; }

	/// <summary>Facts shown with the failure, in order. The rerun command follows them.</summary>
	public IReadOnlyList<CheckFact> Facts { get; init; } = [];
}

/// <summary>A problem that does not fail the check, such as a known fault: a warning annotation at the file and line.</summary>
/// <param name="Title">The annotation's title.</param>
/// <param name="Message">What it says.</param>
/// <param name="File">The file it is at, as a display path; none when unknown.</param>
/// <param name="Line">The line in <paramref name="File"/>.</param>
internal sealed record CheckWarning(string Title, string Message, string? File = null, int? Line = null);

/// <summary>
/// One check of a run in the words of a report, whatever ran it: a journey, a request, a process. The id is a class name and a
/// name, kept apart because a name may hold a <c>/</c> that is not a separator.
/// </summary>
/// <param name="ClassName">The JUnit <c>classname</c>: the group the check belongs to, such as a folder.</param>
/// <param name="Name">The JUnit <c>name</c>.</param>
/// <param name="Status">How it ended.</param>
/// <param name="Elapsed">How long it took.</param>
internal sealed record CheckResult(string ClassName, string Name, CheckStatus Status, TimeSpan Elapsed)
{
	/// <summary>What the check is called in the summary, in titles and in a rerun command. The class name and the name by default.</summary>
	public string Id { get; init; } = ClassName.Length == 0 ? Name : ClassName + "/" + Name;

	/// <summary>The file the check is about, as shown in a summary and, when relative or inside the workspace, in an annotation.</summary>
	public string? File { get; init; }

	/// <summary>
	/// The path annotations attach to, when it is not <see cref="File"/>: a full path, which becomes relative to the workspace.
	/// A tool that shows paths relative to its own root has no use for them in an annotation, which GitHub resolves from the repository.
	/// </summary>
	public string? AnnotationPath { get; init; }

	/// <summary>Why it failed. A failed check without one has nothing to say beyond that it failed.</summary>
	public CheckProblem? Problem { get; init; }

	/// <summary>The attempts that failed before this one, oldest first.</summary>
	public IReadOnlyList<CheckProblem> EarlierAttempts { get; init; } = [];

	/// <summary>Why it was skipped.</summary>
	public string? SkipReason { get; init; }

	/// <summary>Warnings that do not change the result.</summary>
	public IReadOnlyList<CheckWarning> Warnings { get; init; } = [];

	/// <summary>It ran and passed.</summary>
	public bool Passed => Status == CheckStatus.Passed;

	/// <summary>It ran, or tried to, and did not pass.</summary>
	public bool Failed => Status == CheckStatus.Failed;

	/// <summary>It did not run.</summary>
	public bool Skipped => Status == CheckStatus.Skipped;

	/// <summary>How many times it ran.</summary>
	public int Attempts => EarlierAttempts.Count + 1;

	/// <summary>It passed, but only after an earlier attempt failed.</summary>
	public bool Flaky => Passed && EarlierAttempts.Count > 0;
}

/// <summary>What a report calls the things it lists.</summary>
/// <param name="Heading">The summary's heading and the title of the overflow warning, such as <c>Journeys</c>.</param>
/// <param name="Noun">One of them, as a title: <c>Journey</c>.</param>
/// <param name="Plural">Many of them, in a sentence: <c>journeys</c>.</param>
internal sealed record ReportSpec(string Heading, string Noun, string Plural)
{
	/// <summary>The command that reruns one check, with <c>{id}</c> standing for it. No rerun line when unset.</summary>
	public string? Rerun { get; init; }

	/// <summary>The rerun command of <paramref name="result"/>.</summary>
	public string? RerunOf(CheckResult result) => Rerun?.Replace("{id}", result.Id, StringComparison.Ordinal);
}
