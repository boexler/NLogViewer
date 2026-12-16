using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text;
using Sentinel.LogViewer.Core;
using Sentinel.LogViewer.Models;
using Sentinel.LogViewer.Parsers;
using Sentinel.LogViewer.Services;
using Xunit;

namespace Sentinel.LogViewer.Tests.Services;

/// <summary>
/// Tests for reading the new lines of a file that was imported
/// </summary>
public class FileTailTests : IDisposable
{
	private readonly string _file = Path.Combine(Path.GetTempPath(), "nlv_tail_" + Guid.NewGuid().ToString("N") + ".log");
	private readonly PlainTextParser _parser = new();

	public void Dispose() => File.Delete(_file);

	/// <summary>A tab as an import of the file leaves it</summary>
	private LogTabViewModel Import(TextFileFormat? format = null)
	{
		var tab = new LogTabViewModel { MaxCount = int.MaxValue };
		foreach (var entry in _parser.Parse(File.ReadLines(_file), format))
			tab.AddLogEntry(entry);
		tab.AddSourceFile(_file);
		tab.Follow(FileTail.Start(_file, format, tab.LogEntries[^1])!);
		return tab;
	}

	private FileTailRead Reload(LogTabViewModel tab)
	{
		var before = tab.Tails[0];
		var read = before.Read(_parser);
		tab.Tails[0] = read.Next;
		tab.ApplyReload(before, read);
		return read;
	}

	private static string[] Messages(LogTabViewModel tab) =>
		tab.LogEntries.Select(entry => entry.Message[(entry.Message.LastIndexOf("INFO ", StringComparison.Ordinal) + 5)..].ReplaceLineEndings("|")).ToArray();

	private static object? Line(LogEntry entry) => entry.Properties[PlainTextParser.FileLinePropertyName];

	[Fact]
	public void ALineThatWasCutOff_AndLinesThatFollowTheLastEntry_CompleteItInsteadOfBeingAddedAgain()
	{
		File.WriteAllText(_file, "2026-01-01 10:00:00 INFO one\r\n2026-01-01 10:00:01 INFO tw", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
		var tab = Import();
		tab.Bookmarks.Entries.Add(tab.LogEntries[1]);

		Assert.Empty(Reload(tab).Added);
		Assert.Equal(new[] { "one", "tw" }, Messages(tab));

		File.AppendAllText(_file, "o\r\n   at Somewhere()\r\n2026-01-01 10:00:02 INFO three\r\n");
		// Replacing the entry would make the viewer count everything anew and open its logger tree.
		var changes = new List<NotifyCollectionChangedAction>();
		tab.LogEntries.CollectionChanged += (_, e) => changes.Add(e.Action);
		Reload(tab);
		Assert.DoesNotContain(NotifyCollectionChangedAction.Replace, changes);

		Assert.Equal(new[] { "one", "two|   at Somewhere()", "three" }, Messages(tab));
		Assert.Equal(new object[] { 1, 2, 4 }, tab.LogEntries.Select(Line));
		Assert.Equal(tab.LogEntries[1], Assert.Single(tab.Bookmarks.Entries));

		File.AppendAllText(_file, "2026-01-01 10:00:03 INFO four\r\n");
		var read = Reload(tab);
		Assert.Null(read.Grown);
		Assert.Single(read.Added);
		Assert.Equal(4, tab.LogCount);
	}

	[Fact]
	public void TheLastEntry_IsFoundBehindLinesThatCrossTheBlocksTheFileIsReadIn()
	{
		// The \r of the first line is the last byte of the first block of 64 KB, its \n the first one of the next.
		const string start = "2026-01-01 10:00:00 INFO ";
		var first = start + new string('a', 64 * 1024 - 1 - start.Length);
		File.WriteAllText(_file, first + "\r\n2026-01-01 10:00:01 INFO " + new string('b', 200_000) + "\r\n2026-01-01 10:00:02 INFO last\r\n");
		var tab = Import();
		tab.HasNewLines = true;
		tab.Follow(tab.Tails[0]);
		Assert.False(tab.HasNewLines);

		var read = Reload(tab);

		Assert.Null(read.Grown);
		Assert.Empty(read.Added);
		Assert.Equal((3, new FileInfo(_file).Length - "2026-01-01 10:00:02 INFO last\r\n".Length), (tab.Tails[0].Line, tab.Tails[0].Offset));
	}

	[Fact]
	public void ASession_CannotMakeATabReadAFileThatItsTooltipDoesNotShow()
	{
		File.WriteAllText(_file, "2026-01-01 10:00:00 INFO one\n");
		var imported = Import();
		var saved = SessionTabs.Capture(new[] { imported }, imported).Tabs[0];
		saved.Files[0] = _file + ".shown";

		Assert.False(SessionTabs.ToTab(saved).CanReload);
	}

	[Fact]
	public void AFileThatIsTruncatedOrReplaced_IsReadFromItsStart_AndTheEntriesStay()
	{
		File.WriteAllText(_file, "2026-01-01 10:00:00 INFO one\n2026-01-01 10:00:01 INFO two\n");
		var tab = Import();
		Reload(tab);

		File.WriteAllText(_file, "2026-01-02 09:00:00 INFO new\n");
		Reload(tab);
		Assert.Equal(new[] { "one", "two", "new" }, Messages(tab));
		Assert.Equal(1, Line(tab.LogEntries[2]));

		// Longer than what was read, with another line where the last entry was.
		File.WriteAllText(_file, "2026-01-03 09:00:00 INFO other\n2026-01-03 09:00:01 INFO file\n");
		Reload(tab);
		Assert.Equal(new[] { "one", "two", "new", "other", "file" }, Messages(tab));
	}

	[Fact]
	public void NewLines_AreReadWithTheFormatAndTheHeaderOfTheFile_AlsoAfterASessionWasOpened()
	{
		var format = new TextFileFormat
		{
			Separator = ";", HasHeaderLine = true, StartLineIndex = 1,
			ColumnMapping = new ColumnMapping { TimestampColumn = 0, LevelColumn = 1, MessageColumn = 3 }
		};
		File.WriteAllText(_file, "time;level;user;message\n2026-01-01 10:00:00;INFO;anna;one\n", Encoding.Unicode);
		var imported = Import(format);
		imported.AutoReload = true;
		var tab = SessionTabs.ToTab(SessionTabs.Capture(new[] { imported }, imported).Tabs[0]);
		Assert.True(tab.AutoReload);

		File.AppendAllText(_file, "2026-01-01 10:00:01;ERROR;ben;two\n", Encoding.Unicode);
		Reload(tab);

		var added = tab.LogEntries[1];
		Assert.Equal((LogEntryLevel.Error, "two", "ben", 3), (added.Level, added.Message, added.Properties["user"], Line(added)));
		Assert.Equal(2, tab.LogCount);
	}
}
