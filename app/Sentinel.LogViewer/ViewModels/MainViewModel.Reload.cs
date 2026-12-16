using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using Sentinel.LogViewer.Models;

namespace Sentinel.LogViewer.ViewModels;

/// <summary>
/// New lines of the text files of the tabs
/// </summary>
public partial class MainViewModel
{
	// shortcut: the files are asked for their length every second; a FileSystemWatcher misses programs that keep their log open
	private readonly DispatcherTimer _reloadTimer = new() { Interval = TimeSpan.FromSeconds(1) };

	/// <summary>The tabs whose files are being read, so a slow drive is not asked again before it has answered</summary>
	private readonly HashSet<LogTabViewModel> _reloading = new();

	/// <summary>Adds the new lines of the files of a tab now</summary>
	public ICommand ReloadFileCommand { get; }

	private void OnReloadTimer(object? sender, EventArgs e)
	{
		if (IsLoading)
			return;

		foreach (var tab in LogTabs.Where(tab => tab.CanReload && !tab.AwaitsUser).ToList())
			_ = ReloadAsync(tab);
	}

	/// <summary>
	/// Adds the new lines of the files of a tab. A tab that does not reload by itself is only told that there are some, unless it is asked for.
	/// </summary>
	/// <param name="byHand">The user asked for it: the lines are added, and a file that cannot be read is reported</param>
	internal async Task ReloadAsync(LogTabViewModel tab, bool byHand = false)
	{
		while (!_reloading.Add(tab))
		{
			if (!byHand)
				return;

			// A click must not get lost because the files are being looked at just now.
			await Task.Delay(50).ConfigureAwait(true);
		}

		try
		{
			if (byHand)
				tab.AwaitsUser = false;

			var load = byHand || tab.AutoReload;
			if (!load && tab.HasNewLines)
			{
				// Reading again would only find the same, and more each time the file grows.
				var paths = tab.Tails.Select(tail => tail.Path).ToList();
				tab.FileMissing = await Task.Run(() => !paths.All(File.Exists)).ConfigureAwait(true);
				return;
			}

			var missing = false;
			var failed = false;
			var grew = false;
			var waiting = false;
			foreach (var tail in tab.Tails.ToList())
			{
				try
				{
					var read = await _fileParserService.ReloadAsync(tail).ConfigureAwait(true);
					// An import of the same file may have taken its place meanwhile.
					var index = tab.Tails.FindIndex(known => ReferenceEquals(known, tail));
					if (index < 0)
						continue;

					var brings = read.Grown != null || read.Added.Count > 0;
					if (brings && !load)
					{
						// The place in the file stays, so these lines are read again when they are asked for.
						waiting = true;
						continue;
					}

					tab.Tails[index] = read.Next;
					tab.ApplyReload(tail, read);
					grew |= brings;
				}
				catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
				{
					missing = true;
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					// The next time tries again; only a click says why it did not work.
					failed = true;
					if (byHand)
						Snackbar.ShowError(string.Format(CultureInfo.CurrentCulture,
							_localizationService.GetString("Message_OpenFileFailed_Format", "{0} could not be opened: {1}"), Path.GetFileName(tail.Path), ex.Message));
				}
			}

			tab.FileMissing = missing;
			// A file that could not be read keeps what was known about it.
			tab.HasNewLines = load ? failed && tab.HasNewLines : waiting;
			if (grew)
			{
				tab.ReloadCount++;
				LastLogTimestamp = DateTime.Now.ToString("HH:mm:ss");
			}
		}
		finally
		{
			_reloading.Remove(tab);
		}
	}
}
