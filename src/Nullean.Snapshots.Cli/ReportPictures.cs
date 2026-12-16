using Nullean.Snapshots.Images;
using Nullean.Snapshots.Reporting;

namespace Nullean.Snapshots.Cli;

/// <summary>
/// The pictures of one report. Each is decoded and encoded again, so metadata chunks (<c>tEXt</c>, <c>iTXt</c>, <c>eXIf</c>) and
/// anything appended after the image end do not travel, and each counts against the limits of <see cref="ReportLimits"/>. A picture
/// that is refused is said in <c>notes</c>, never fatal.
/// </summary>
internal sealed class ReportPictures
{
	private long _used;

	public void Add(string role, byte[] png, List<ChangeImage> pictures, List<string> notes)
	{
		if (png.Length > 4 * ReportLimits.MaxImageBytes)
		{
			notes.Add($"The {role} picture is {png.Length / 1024:N0} KiB, too large to re-encode, so it is not shown.");
			return;
		}

		byte[] clean;
		try
		{
			clean = Png.Encode(Png.Decode(png));
		}
		catch (Exception e) when (e is FormatException or InvalidDataException or IOException)
		{
			notes.Add($"The {role} picture is not a PNG this tool can read ({e.Message}), so it is not shown.");
			return;
		}

		if (clean.Length > ReportLimits.MaxImageBytes)
		{
			notes.Add($"The {role} picture is {clean.Length / 1024:N0} KiB, over the {ReportLimits.MaxImageBytes / 1024:N0} KiB limit, so it is not shown.");
			return;
		}

		if (_used + clean.Length > ReportLimits.MaxTotalImageBytes)
		{
			notes.Add($"The {role} picture is left out: this report already holds {ReportLimits.MaxTotalImageBytes / (1024 * 1024)} MiB of pictures.");
			return;
		}

		_used += clean.Length;
		pictures.Add(new ChangeImage(role, clean));
	}
}
