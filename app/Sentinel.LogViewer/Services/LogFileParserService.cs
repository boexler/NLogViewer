using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Sentinel.LogViewer.Core;
using Sentinel.LogViewer.Helpers;
using Sentinel.LogViewer.Models;
using Sentinel.LogViewer.Parsers;

namespace Sentinel.LogViewer.Services;

/// <summary>
/// Service for parsing log files
/// </summary>
public class LogFileParserService(
	Log4JEventParser xmlParser,
	PlainTextParser textParser,
	JsonLogParser jsonParser,
	TextFileFormatDetector formatDetector,
	TextFileFormatConfigService formatConfigService)
	: IDisposable
{
	private readonly Log4JEventParser _xmlParser = xmlParser ?? throw new ArgumentNullException(nameof(xmlParser));
	private readonly PlainTextParser _textParser = textParser ?? throw new ArgumentNullException(nameof(textParser));
	private readonly JsonLogParser _jsonParser = jsonParser ?? throw new ArgumentNullException(nameof(jsonParser));
	private readonly TextFileFormatDetector _formatDetector = formatDetector ?? throw new ArgumentNullException(nameof(formatDetector));
	private readonly TextFileFormatConfigService _formatConfigService = formatConfigService ?? throw new ArgumentNullException(nameof(formatConfigService));
	private bool _disposed;

	/// <summary>
	/// Parses a log file asynchronously with progress reporting
	/// </summary>
	/// <param name="filePath">Path to the log file</param>
	/// <param name="progress">Progress reporter for parsing status</param>
	/// <param name="textFormat">Format for text files; when null the saved or detected format is used</param>
	/// <returns>List of parsed log events</returns>
	public async Task<List<LogEntry>> ParseFileAsync(string filePath, IProgress<(int current, int total)>? progress = null,
		TextFileFormat? textFormat = null)
	{
		var extension = Path.GetExtension(filePath).ToLowerInvariant();
		var fileName = Path.GetFileName(filePath);

		return await Task.Run(() =>
		{
			try
			{
				switch (extension)
				{
					case ".xml":
						return ParseXmlFile(filePath, fileName, progress);
					case ".json":
						return ParseJsonFile(filePath, fileName, progress);
					case ".txt":
					case ".log":
					default:
						return ParseTextFile(filePath, textFormat ?? GetTextFileFormat(filePath), progress);
				}
			}
			catch (Exception ex)
			{
				throw new Exception($"Error parsing file {fileName}: {ex.Message}", ex);
			}
		});
	}

	/// <summary>
	/// Reads what a text file got since it was read last
	/// </summary>
	public Task<FileTailRead> ReloadAsync(FileTail tail) => Task.Run(() => tail.Read(_textParser));

	/// <summary>
	/// Parses an XML file with progress reporting
	/// </summary>
	private List<LogEntry> ParseXmlFile(string filePath, string fileName, IProgress<(int current, int total)>? progress)
	{
		var content = SharedFile.ReadAllText(filePath);
		var log4JEvents = ParseMultipleLog4JEvents(content, progress);
		
		var results = new List<LogEntry>();
		foreach (var log4JEvent in log4JEvents)
		{
			var logEvent = log4JEvent.ToLogEvent("File");
			results.Add(logEvent.Entry);
		}
		
		return results;
	}

	/// <summary>
	/// Parses multiple Log4J events from XML content with progress reporting.
	/// Extracts all log4j:event elements and parses each one separately.
	/// </summary>
	private List<Log4JEvent> ParseMultipleLog4JEvents(string xmlContent, IProgress<(int current, int total)>? progress)
	{
		var results = new List<Log4JEvent>();

		try
		{
			// Try to parse as a document with multiple events
			var doc = XDocument.Parse(xmlContent);
			var ns = XNamespace.Get("http://jakarta.apache.org/log4j/");
			
			// Find all event elements (could be in eventSet or standalone)
			var eventElements = doc.Descendants(ns + "event").ToList();
			var total = eventElements.Count;
			var current = 0;
			
			if (eventElements.Any())
			{
				// Parse each event element separately
				foreach (var eventElement in eventElements)
				{
					try
					{
						var eventXml = eventElement.ToString();
						var log4JEvent = _xmlParser.Parse(eventXml);
						results.Add(log4JEvent);
						current++;
						progress?.Report((current, total));
					}
					catch
					{
						// Skip invalid events
					}
				}
			}
			else
			{
				// Try parsing as a single event
				try
				{
					var log4JEvent = _xmlParser.Parse(xmlContent);
					results.Add(log4JEvent);
					progress?.Report((1, 1));
				}
				catch
				{
					// If parsing fails, return empty list
				}
			}
		}
		catch
		{
			// If document parsing fails, try parsing as a single event
			try
			{
				var log4JEvent = _xmlParser.Parse(xmlContent);
				results.Add(log4JEvent);
				progress?.Report((1, 1));
			}
			catch
			{
				// Return empty list on error
			}
		}

		return results;
	}

	/// <summary>
	/// Parses a JSON file with progress reporting
	/// </summary>
	private List<LogEntry> ParseJsonFile(string filePath, string fileName, IProgress<(int current, int total)>? progress)
	{
		var content = SharedFile.ReadAllText(filePath);
		var logEvents = _jsonParser.Parse(content);
		
		// Report progress if parser supports it
		if (logEvents.Count > 0)
		{
			progress?.Report((logEvents.Count, logEvents.Count));
		}
		
		return logEvents;
	}

	/// <summary>
	/// Gets the format configuration for a text file, detecting if necessary
	/// </summary>
	/// <param name="filePath">Path to the text file</param>
	/// <returns>Format configuration or null if detection fails</returns>
	public TextFileFormat? GetTextFileFormat(string filePath)
	{
		// Check for saved format configuration
		var savedFormat = _formatConfigService.GetFormatForFile(filePath);
		if (savedFormat != null)
			return savedFormat;

		// Try to detect format
		return _formatDetector.DetectFormat(filePath);
	}

	/// <summary>
	/// Saves a format configuration for a file pattern
	/// </summary>
	/// <param name="filePattern">File pattern</param>
	/// <param name="format">Format to save</param>
	public void SaveTextFileFormat(string filePattern, TextFileFormat format)
	{
		_formatConfigService.SaveFormatForPattern(filePattern, format);
	}

	/// <summary>
	/// Parses a text file line by line with progress reporting
	/// </summary>
	private List<LogEntry> ParseTextFile(string filePath, TextFileFormat? format, IProgress<(int current, int total)>? progress)
	{
		const int progressInterval = 1000;

		// Get total line count for progress calculation
		var totalLines = SharedFile.ReadLines(filePath).Count();

		// The parser needs the file as one sequence: entries may span any number of lines.
		// Take: a program that writes faster than we parse would otherwise keep the end out of reach.
		var lines = SharedFile.ReadLines(filePath).Take(totalLines).Select((line, index) =>
		{
			var currentLine = index + 1;
			if (currentLine % progressInterval == 0 || currentLine == totalLines)
				progress?.Report((currentLine, totalLines));
			return line;
		});

		// Dates without a year, as syslog writes them, belong to the year in which the file was written.
		return _textParser.Parse(lines, format, File.GetLastWriteTime(filePath));
	}

	public void Dispose()
	{
		if (!_disposed)
		{
			// Log4JEventParser doesn't implement IDisposable
			_textParser?.Dispose();
			_jsonParser?.Dispose();
			_disposed = true;
		}
	}
}