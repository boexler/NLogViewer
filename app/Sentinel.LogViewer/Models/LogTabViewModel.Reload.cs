using System.Globalization;
using Sentinel.LogViewer.Parsers;
using Sentinel.LogViewer.Services;

namespace Sentinel.LogViewer.Models
{
    /// <summary>
    /// New lines of the text files of a tab: how far they were read, and what a reload adds
    /// </summary>
    public partial class LogTabViewModel
    {
        private bool _autoReload;
        private bool _fileMissing;
        private int _reloadCount;
        private bool _hasNewLines;
        private bool _awaitsUser;

        /// <summary>How far the text files of the tab have been read, one per file</summary>
        public List<FileTail> Tails { get; } = new();

        /// <summary>Whether the tab has text files that can be read again</summary>
        public bool CanReload => Tails.Count > 0;

        /// <summary>Whether new lines of the files are added without being asked for; not while the tab waits for the user</summary>
        public bool AutoReload
        {
            get => _autoReload && !_awaitsUser;
            set
            {
                if (AutoReload == value)
                    return;

                if (value)
                    AwaitsUser = false;
                _autoReload = value;
                OnPropertyChanged();
            }
        }

        /// <summary>What was chosen for <see cref="AutoReload"/>, which holds again once the user has asked for the files</summary>
        public bool AutoReloadChosen => _autoReload;

        /// <summary>Whether a file got new lines that wait to be loaded, in a tab that does not load them by itself</summary>
        public bool HasNewLines
        {
            get => _hasNewLines;
            set
            {
                if (_hasNewLines == value)
                    return;

                _hasNewLines = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanLoadNew));
            }
        }

        /// <summary>
        /// Whether the files are not even looked at before the user asks: a session that was picked names them, and it can come from somebody else
        /// </summary>
        public bool AwaitsUser
        {
            get => _awaitsUser;
            set
            {
                if (_awaitsUser == value)
                    return;

                _awaitsUser = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanLoadNew));
                OnPropertyChanged(nameof(AutoReload));
            }
        }

        /// <summary>Whether loading by hand may bring entries</summary>
        public bool CanLoadNew => HasNewLines || AwaitsUser;

        /// <summary>Whether one of the files was not there at the last reload</summary>
        public bool FileMissing
        {
            get => _fileMissing;
            set
            {
                if (_fileMissing == value)
                    return;

                _fileMissing = value;
                OnPropertyChanged();
            }
        }

        /// <summary>Counts the reloads that brought new lines; the arrow of the tab turns once for each</summary>
        public int ReloadCount
        {
            get => _reloadCount;
            set
            {
                _reloadCount = value;
                OnPropertyChanged();
            }
        }

        /// <summary>Takes up how far a file has been read, in place of what was known about the same file</summary>
        public void Follow(FileTail tail)
        {
            Tails.RemoveAll(known => string.Equals(known.Path, tail.Path, StringComparison.OrdinalIgnoreCase));
            Tails.Add(tail);
            OnPropertyChanged(nameof(CanReload));
            // What waited in this file has just been read; the next look finds what waits in another one.
            HasNewLines = false;
        }

        /// <summary>
        /// Adds what a reload read. An entry that got longer takes the place of the one in the tab and keeps its bookmark.
        /// </summary>
        /// <param name="before">Where the reload started from</param>
        public void ApplyReload(FileTail before, FileTailRead read)
        {
            if (read.Grown is { } grown)
            {
                var index = IndexOfDelivered(before);
                if (index < 0)
                {
                    AddLogEntry(grown);
                }
                else
                {
                    var old = LogEntries[index];
                    if (Bookmarks.Entries.Contains(old))
                        Bookmarks.Entries.Add(grown);
                    if (Bookmarks.Comments.TryGetValue(old, out var comment))
                        Bookmarks.Comments[grown] = comment;

                    // Not replaced: the viewer counts everything anew then, which opens the logger tree. One added and one removed it takes one by one.
                    LogEntries.Insert(index, grown);
                    LogEntries.RemoveAt(index + 1);
                    Bookmarks.Entries.Remove(old);
                    Bookmarks.Comments.Remove(old);
                }
            }

            foreach (var entry in read.Added)
                AddLogEntry(entry);
        }

        // By line and message, not by instance: the entries of a session that was opened are new objects.
        private int IndexOfDelivered(FileTail tail)
        {
            var line = tail.Line.ToString(CultureInfo.InvariantCulture);
            for (var i = LogEntries.Count - 1; i >= 0; i--)
            {
                if (LogEntries[i].Message == tail.Delivered
                    && LogEntries[i].Properties.TryGetValue(PlainTextParser.FileLinePropertyName, out var value)
                    && Convert.ToString(value, CultureInfo.InvariantCulture) == line)
                    return i;
            }

            return -1;
        }
    }
}
