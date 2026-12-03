using System.Globalization;
using System.IO.Abstractions;
using System.Text;
using System.Xml;

namespace Nullean.Snapshots.Reporting;

/// <summary>A JUnit XML report: one test case per check, as Surefire writes them.</summary>
internal static class JUnitReport
{
	/// <summary>The report as XML text, with an <c>encoding="utf-8"</c> declaration. <see cref="Write"/> saves it without a byte order mark.</summary>
	public static string Render(string suite, IReadOnlyList<CheckResult> results)
	{
		var settings = new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) };
		using var stream = new MemoryStream();
		using (var writer = XmlWriter.Create(stream, settings))
		{
			writer.WriteStartDocument();
			writer.WriteStartElement("testsuite");
			writer.WriteAttributeString("name", suite);
			writer.WriteAttributeString("tests", results.Count.ToString(CultureInfo.InvariantCulture));
			writer.WriteAttributeString("failures", results.Count(r => r.Failed).ToString(CultureInfo.InvariantCulture));
			writer.WriteAttributeString("skipped", results.Count(r => r.Skipped).ToString(CultureInfo.InvariantCulture));
			writer.WriteAttributeString("time", Seconds(results.Sum(r => r.Elapsed.TotalSeconds)));
			foreach (var result in results)
			{
				writer.WriteStartElement("testcase");
				writer.WriteAttributeString("classname", result.ClassName);
				writer.WriteAttributeString("name", result.Name);
				writer.WriteAttributeString("time", Seconds(result.Elapsed.TotalSeconds));
				if (result.SkipReason is { } reason)
				{
					writer.WriteStartElement("skipped");
					writer.WriteAttributeString("message", reason);
					writer.WriteEndElement();
				}
				else
				{
					// The attempts that failed come after the verdict, as Surefire writes them: flakyFailure when it passed in the end.
					if (result.Failed)
						WriteProblem(writer, "failure", result.Problem ?? new CheckProblem("failed", "", ""));
					foreach (var attempt in result.EarlierAttempts)
						WriteProblem(writer, result.Passed ? "flakyFailure" : "rerunFailure", attempt);
				}
				writer.WriteEndElement();
			}
			writer.WriteEndElement();
			writer.WriteEndDocument();
		}
		return new UTF8Encoding(false).GetString(stream.ToArray());
	}

	/// <summary>Writes <paramref name="xml"/> to <paramref name="path"/> as UTF-8 without a byte order mark, creating the folder it is in.</summary>
	public static void Write(IFileSystem fileSystem, string path, string xml)
	{
		var folder = fileSystem.Path.GetDirectoryName(fileSystem.Path.GetFullPath(path));
		if (!string.IsNullOrEmpty(folder))
			_ = fileSystem.Directory.CreateDirectory(folder);
		fileSystem.File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes(xml));
	}

	private static void WriteProblem(XmlWriter writer, string element, CheckProblem problem)
	{
		writer.WriteStartElement(element);
		writer.WriteAttributeString("message", problem.Title);
		writer.WriteString(problem.Detail);
		writer.WriteEndElement();
	}

	private static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>The step summary of a GitHub Actions job: a file the job appends Markdown to.</summary>
internal static class StepSummaryFile
{
	/// <summary>Appends <paramref name="markdown"/> to <paramref name="path"/>, when there is one. A summary is for the reader of the CI page: failing to add to it never fails a run.</summary>
	public static void Append(IFileSystem fileSystem, string? path, string markdown)
	{
		if (path is not { Length: > 0 })
			return;
		try
		{
			fileSystem.File.AppendAllText(path, markdown);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			// Failing to add to the summary must not fail the run.
		}
	}
}
