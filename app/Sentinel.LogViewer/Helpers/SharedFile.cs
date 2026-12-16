using System.Collections.Generic;
using System.IO;

namespace Sentinel.LogViewer.Helpers;

/// <summary>
/// Reads files that another process still writes to; <see cref="File.ReadLines(string)"/> and
/// <see cref="File.ReadAllText(string)"/> refuse to open those.
/// </summary>
public static class SharedFile
{
	public static string ReadAllText(string path)
	{
		using var reader = Open(path);
		return reader.ReadToEnd();
	}

	public static IEnumerable<string> ReadLines(string path)
	{
		using var reader = Open(path);
		while (reader.ReadLine() is { } line)
			yield return line;
	}

	// FileShare names what others may do meanwhile: the writer goes on writing, and may rename or delete the file.
	private static StreamReader Open(string path) =>
		new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
}
