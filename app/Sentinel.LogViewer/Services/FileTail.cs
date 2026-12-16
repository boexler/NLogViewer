using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Sentinel.LogViewer.Core;
using Sentinel.LogViewer.Core.Sessions;
using Sentinel.LogViewer.Models;
using Sentinel.LogViewer.Parsers;

namespace Sentinel.LogViewer.Services;

/// <summary>What one reload found</summary>
/// <param name="Next">Where the next reload goes on</param>
/// <param name="Grown">The last entry of the reload before, when it got longer since then; null otherwise</param>
/// <param name="Added">The entries after it</param>
public sealed record FileTailRead(FileTail Next, LogEntry? Grown, IReadOnlyList<LogEntry> Added);

/// <summary>
/// How far a text file has been read into its tab. A reload reads again from the line of the last entry, because that entry may have been
/// cut off then, or may have got further lines since.
/// </summary>
/// <param name="Path">The full path of the file</param>
/// <param name="Format">The format the file was imported with</param>
/// <param name="Line">The 1-based number of the line that the last entry starts at</param>
/// <param name="Offset">The byte that this line starts at</param>
/// <param name="Anchor">The text of this line; a file that has another text there is not the file that was read</param>
/// <param name="Delivered">The message of the last entry that went to the tab; null while the file gave none</param>
public sealed record FileTail(string Path, TextFileFormat? Format, int Line, long Offset, string Anchor, string? Delivered)
{
	/// <summary>The zone whose times the entries are read in before they are added (see <see cref="TimeZoneChoices.FitToTab"/>); null to add them as read</summary>
	public string? TimeZoneId { get; init; }

	/// <summary>The length of the file at the last read; a file of the same length is not read again</summary>
	public long Length { get; init; } = -1;

	/// <summary>Where to go on after an import whose last entry is <paramref name="last"/>; null when the line of the entry is not in the file</summary>
	public static FileTail? Start(string path, TextFileFormat? format, LogEntry last)
	{
		if (!last.Properties.TryGetValue(PlainTextParser.FileLinePropertyName, out var value))
			return null;

		var line = Convert.ToInt32(value, CultureInfo.InvariantCulture);
		using var stream = Open(path);
		var (encoding, start) = Detect(stream);
		var found = Lines(stream, start, encoding).Skip(line - 1).Take(1).ToList();
		return found.Count == 0 ? null : new FileTail(System.IO.Path.GetFullPath(path), format, line, found[0].Offset, Whole(found[0].Text), last.Message);
	}

	/// <summary>
	/// Reads what the file got since the last read. A file that was truncated or replaced is read from the start.
	/// </summary>
	/// <exception cref="IOException">The file cannot be read; <see cref="FileNotFoundException"/> when it is gone</exception>
	public FileTailRead Read(PlainTextParser parser)
	{
		using var stream = Open(Path);
		var length = stream.Length;
		if (length == Length)
			return new FileTailRead(this, null, Array.Empty<LogEntry>());

		var (encoding, start) = Detect(stream);
		var (line, offset, delivered) = (Line, Math.Max(Offset, start), Delivered);
		// shortcut: everything from the last entry on is read into memory and parsed again; read in pieces when one entry gets huge
		var lines = Lines(stream, offset, encoding).ToList();
		if (lines.Count == 0 ? Anchor.Length > 0 : !lines[0].Text.StartsWith(Anchor, StringComparison.Ordinal))
		{
			(line, offset, delivered) = (1, start, null);
			lines = Lines(stream, offset, encoding).ToList();
		}

		var entries = Parse(parser, lines.Select(found => found.Text), line, stream, encoding, start);
		if (entries.Count == 0)
			return new FileTailRead(this with { Line = line, Offset = offset, Anchor = delivered == null ? string.Empty : Anchor, Delivered = delivered, Length = length }, null, entries);

		var last = entries[^1];
		var lastLine = Convert.ToInt32(last.Properties[PlainTextParser.FileLinePropertyName], CultureInfo.InvariantCulture);
		var anchor = lines[lastLine - line];
		var next = this with { Line = lastLine, Offset = anchor.Offset, Anchor = Whole(anchor.Text), Delivered = last.Message, Length = length };

		if (delivered == null)
			return new FileTailRead(next, null, entries);

		var grown = entries[0].Message == delivered ? null : entries[0];
		return new FileTailRead(next, grown, entries.Skip(1).ToList());
	}

	/// <summary>Parses the lines from the line <paramref name="line"/> of the file on, with the header line that names the columns</summary>
	private List<LogEntry> Parse(PlainTextParser parser, IEnumerable<string> lines, int line, Stream stream, Encoding encoding, long start)
	{
		var format = Format;
		var before = line - 1;
		if (line > 1 && format != null)
		{
			var header = format.HasHeaderLine ? Lines(stream, start, encoding).Select(found => found.Text).FirstOrDefault() : null;
			if (header != null)
				lines = lines.Prepend(header);

			format = format.StartingAt(header == null ? 0 : 1);
			before -= format.StartLineIndex;
		}

		var entries = parser.Parse(lines, format, File.GetLastWriteTime(Path), before);
		if (TimeZoneId == null)
			return entries;

		var zone = EntryTime.FindZone(TimeZoneId);
		return entries.Select(entry => entry.TimeStamp.Kind == DateTimeKind.Unspecified ? entry.WithTimeStamp(EntryTime.ToMoment(entry.TimeStamp, zone)) : entry).ToList();
	}

	public SessionFileTail ToSaved() => new()
	{
		Path = Path,
		Format = Format == null ? null : JsonSerializer.Serialize(Format),
		Line = Line,
		Offset = Offset,
		Anchor = Anchor,
		Delivered = Delivered,
		TimeZoneId = TimeZoneId
	};

	/// <returns>Null for values that no import writes: a session can come from somebody else</returns>
	public static FileTail? FromSaved(SessionFileTail saved)
	{
		if (string.IsNullOrWhiteSpace(saved.Path) || saved.Path.Contains('\0') || saved.Line < 1 || saved.Offset < 0 || saved.Anchor == null)
			return null;

		TextFileFormat? format = null;
		if (saved.Format != null)
		{
			try
			{
				format = JsonSerializer.Deserialize<TextFileFormat>(saved.Format);
			}
			catch (JsonException)
			{
				return null;
			}

			// A huge number of timestamp columns is counted through, and quoted fields without a separator never end: both hang the parser.
			if (format?.Separator == null || format.QuotedFields && format.Separator.Length == 0
			    || format.ColumnMapping == null || format.ColumnMapping.TimestampColumnCount > 100)
				return null;
		}

		return new FileTail(System.IO.Path.GetFullPath(saved.Path), format, saved.Line, saved.Offset, saved.Anchor, saved.Delivered) { TimeZoneId = saved.TimeZoneId };
	}

	// A character that the writer has not finished yet must not count as part of the line.
	private static string Whole(string line) => line.TrimEnd('\uFFFD');

	private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

	/// <summary>The encoding by the byte order mark, as <see cref="StreamReader"/> takes it, and the byte that the text starts at</summary>
	private static (Encoding Encoding, long Start) Detect(Stream stream)
	{
		Span<byte> mark = stackalloc byte[3];
		stream.Position = 0;
		var read = stream.ReadAtLeast(mark, mark.Length, throwOnEndOfStream: false);
		if (read >= 3 && mark[0] == 0xEF && mark[1] == 0xBB && mark[2] == 0xBF)
			return (Encoding.UTF8, 3);
		if (read >= 2 && mark[0] == 0xFF && mark[1] == 0xFE)
			return (Encoding.Unicode, 2);
		if (read >= 2 && mark[0] == 0xFE && mark[1] == 0xFF)
			return (Encoding.BigEndianUnicode, 2);

		return (Encoding.UTF8, 0);
	}

	/// <summary>
	/// The lines from the byte <paramref name="from"/> on, each with the byte it starts at. A line is what <see cref="StreamReader.ReadLine"/>
	/// takes for one, so the line numbers are those of the import.
	/// </summary>
	private static IEnumerable<(long Offset, string Text)> Lines(Stream stream, long from, Encoding encoding)
	{
		if (from >= stream.Length)
			yield break;

		var width = encoding is UnicodeEncoding ? 2 : 1;
		var bigEndian = encoding.CodePage == Encoding.BigEndianUnicode.CodePage;
		// Read in blocks, because one call for each byte makes a big file slow. The size is even, so a unit of two bytes is never split.
		var block = new byte[64 * 1024];
		var line = new MemoryStream();
		stream.Position = from;
		var position = from;
		var lineStart = from;
		var afterReturn = false;
		int read;
		do
		{
			read = stream.ReadAtLeast(block, block.Length, throwOnEndOfStream: false);
			// Half a unit at the end is not written completely yet.
			var count = read - read % width;
			var kept = 0;
			for (var i = 0; i < count; i += width)
			{
				if (width == 1)
				{
					// Jumps to the next end of a line, many bytes at a time.
					var skipped = block.AsSpan(i, count - i).IndexOfAny((byte)'\r', (byte)'\n');
					if (skipped != 0)
						afterReturn = false;
					if (skipped < 0)
						break;

					i += skipped;
				}

				var character = width == 1 ? block[i] : bigEndian ? block[i] << 8 | block[i + 1] : block[i + 1] << 8 | block[i];
				if (character is not ('\r' or '\n'))
				{
					afterReturn = false;
					continue;
				}

				// The \n of \r\n adds no line: the line has ended at the \r already.
				if (character == '\r' || !afterReturn)
				{
					line.Write(block, kept, i - kept);
					yield return (lineStart, encoding.GetString(line.GetBuffer(), 0, (int)line.Length));
					line.SetLength(0);
				}

				afterReturn = character == '\r';
				kept = i + width;
				lineStart = position + kept;
			}

			line.Write(block, kept, count - kept);
			position += count;
		} while (read == block.Length);

		if (line.Length > 0)
			yield return (lineStart, encoding.GetString(line.GetBuffer(), 0, (int)line.Length));
	}
}
