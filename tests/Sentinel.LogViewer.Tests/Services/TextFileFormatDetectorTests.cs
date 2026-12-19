using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sentinel.LogViewer.Core;
using Sentinel.LogViewer.Models;
using Sentinel.LogViewer.Parsers;
using Sentinel.LogViewer.Services;
using Xunit;

namespace Sentinel.LogViewer.Tests.Services;

/// <summary>
/// Unit tests for <see cref="TextFileFormatDetector"/>
/// </summary>
public class TextFileFormatDetectorTests : IDisposable
{
	private readonly string _file = Path.Combine(Path.GetTempPath(), "nlv_detect_" + Guid.NewGuid().ToString("N") + ".log");

	public void Dispose()
	{
		File.Delete(_file);
	}

	private TextFileFormat? Detect(IEnumerable<string> lines)
	{
		File.WriteAllLines(_file, lines);
		return new TextFileFormatDetector().DetectFormat(_file);
	}

	[Fact]
	public void DetectFormat_MostSampledLinesAreContinuationLines_StillDetectsColumns()
	{
		var entry = new[]
		{
			"2026-01-01 07:54:10.110\tDEBUG\tMy.App.OptionsSetupService\t\"{",
			"  \"\"Enabled\"\": true,",
			"  \"\"ClientId\"\": \"\"abc\"\"",
			"}\""
		};

		var format = Detect(Enumerable.Repeat(entry, 10).SelectMany(lines => lines));

		Assert.NotNull(format);
		Assert.Equal("\t", format.Separator);
		Assert.True(format.QuotedFields);
		Assert.Equal(4, format.ColumnCount);
		Assert.Equal(0, format.ColumnMapping.TimestampColumn);
		Assert.Equal(1, format.ColumnMapping.LevelColumn);
		Assert.Equal(2, format.ColumnMapping.LoggerColumn);
		Assert.Equal(3, format.ColumnMapping.MessageColumn);
	}

	[Fact]
	public void DetectFormat_PipeSeparatedFile_DoesNotUseQuotedFields()
	{
		var format = Detect(Enumerable.Range(1, 10).Select(i =>
			$"2025-01-01 10:00:00.000 | INFO | My.Logger.Name | \"quoted\" message {i}"));

		Assert.NotNull(format);
		Assert.Equal(" | ", format.Separator);
		Assert.False(format.QuotedFields);
	}

	private static readonly string[] BracketEntries =
	{
		"[2025-01-31T10:15:00Z] [Start    ] [INFO] Service started",
		"[2025-01-31T10:15:01Z] [Load     ] [WARN] Config missing: using defaults.",
		"[2025-01-31T10:15:02Z] [Init     ] [INFO] [not a group] stays in the message",
		"    at Some.Stack.Frame()",
		"[2025-01-31T10:15:03Z] [Stop     ] [ERROR] Service stopped"
	};

	[Fact]
	public void DetectFormat_ColumnsInBrackets_MapsThemAndTakesTheRestAsMessage()
	{
		var format = Detect(Enumerable.Repeat(BracketEntries, 4).SelectMany(lines => lines));

		Assert.NotNull(format);
		Assert.Equal(TextLineSplitter.BracketsSeparator, format.Separator);
		Assert.Equal(4, format.ColumnCount);
		Assert.Equal(0, format.ColumnMapping.TimestampColumn);
		Assert.Equal(2, format.ColumnMapping.LevelColumn);
		Assert.Equal(3, format.ColumnMapping.MessageColumn);
	}

	[Fact]
	public void DetectedBracketFormat_ParsesTheEntriesWithTheirContinuationLines()
	{
		var format = Detect(Enumerable.Repeat(BracketEntries, 4).SelectMany(lines => lines));

		var entries = new PlainTextParser().Parse(File.ReadAllLines(_file), format);

		Assert.Equal(16, entries.Count);
		Assert.Equal(LogEntryLevel.Warn, entries[1].Level);
		Assert.Equal("Service started", entries[0].Message);
		Assert.StartsWith("[not a group] stays in the message", entries[2].Message);
		Assert.Contains("Some.Stack.Frame()", entries[2].Message);
	}

	[Fact]
	public void DetectFormat_OnlyTheTimestampInBrackets_DoesNotMapTheMessageColumnAsLevel()
	{
		// Every line has the same number of words, so that splitting at spaces fits as well as the brackets do.
		var format = Detect(Enumerable.Repeat("[2025-01-31 10:15:00] ERROR Disk is full", 10));

		Assert.NotNull(format);
		Assert.Equal(TextLineSplitter.BracketsSeparator, format.Separator);
		Assert.Equal(0, format.ColumnMapping.TimestampColumn);
		Assert.Equal(1, format.ColumnMapping.MessageColumn);
		Assert.Equal(-1, format.ColumnMapping.LevelColumn);
	}

	[Fact]
	public void DetectFormat_LinesThatMerelyStartWithABracket_AreNoBracketFormat()
	{
		var format = Detect(Enumerable.Range(1, 10).Select(i => $"[{i}] one;two;three;four {i}"));

		Assert.NotEqual(TextLineSplitter.BracketsSeparator, format?.Separator);
	}

	[Fact]
	public void DetectFormat_GermanTimestamp_MapsItAsTimestampNotLogger()
	{
		var format = Detect(Enumerable.Range(1, 10).Select(i =>
			$"27.11.2025 14:53:05;INFO;My.Logger.Name;Message text number {i}"));

		Assert.NotNull(format);
		Assert.Equal(0, format.ColumnMapping.TimestampColumn);
		Assert.Equal(2, format.ColumnMapping.LoggerColumn);
	}
}
