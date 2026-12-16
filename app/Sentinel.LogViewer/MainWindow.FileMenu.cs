using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Sentinel.LogViewer.Helpers;
using Sentinel.LogViewer.Models;

namespace Sentinel.LogViewer
{
    /// <summary>
    /// The entries of the menu of a tab for the files that the tab was filled from
    /// </summary>
    public partial class MainWindow
    {
        private const string FileEntry = "FileEntry";

        // Made anew each time the menu opens: files come to a tab, and they can be gone from the disk.
        private void TabContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is not ContextMenu { DataContext: LogTabViewModel tab } menu)
                return;

            foreach (var old in menu.Items.OfType<FrameworkElement>().Where(item => Equals(item.Tag, FileEntry)).ToList())
                menu.Items.Remove(old);

            if (tab.SourceFiles.Count == 0)
                return;

            var marker = menu.Items.OfType<FrameworkElement>().Single(item => Equals(item.Tag, "FileEntries"));
            var position = menu.Items.IndexOf(marker) + 1;
            menu.Items.Insert(position, new Separator { Tag = FileEntry });
            menu.Items.Insert(position + 1, FileMenuItem(Text("Tab_ShowInExplorer", "Show in Explorer"), tab.SourceFiles,
                (item, path) => item.Click += (_, _) => TryFileAction(path, () => ShellFiles.ShowInExplorer(path))));
            menu.Items.Insert(position + 2, FileMenuItem(Text("Tab_OpenWith", "Open with"), tab.SourceFiles, AddApps));
        }

        // A network path is not looked up: asking alone signs in to the server, and a session of somebody else can name any server.
        // shortcut: File.Exists still waits for a mapped drive that is down; check in the background when users keep logs on such drives
        private static bool MayExist(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) || File.Exists(path);

        /// <summary>One file: the entry itself acts on it; several files: the entry lists them first</summary>
        private static MenuItem FileMenuItem(string text, IReadOnlyList<string> files, Action<MenuItem, string> setUp)
        {
            var item = new MenuItem { Header = text, Tag = FileEntry };
            if (files.Count == 1)
            {
                item.ToolTip = files[0];
                item.IsEnabled = MayExist(files[0]);
                setUp(item, files[0]);
                return item;
            }

            foreach (var path in files)
            {
                // A text block: an underscore in a file name is no access key.
                var child = new MenuItem { Header = new TextBlock { Text = Path.GetFileName(path) }, ToolTip = path, IsEnabled = MayExist(path) };
                setUp(child, path);
                item.Items.Add(child);
            }

            return item;
        }

        private void AddApps(MenuItem item, string path)
        {
            var choose = new MenuItem { Header = Text("Tab_ChooseApp", "Choose another app") };
            choose.Click += (_, _) => TryFileAction(path, () => ShellFiles.ChooseApp(path, new WindowInteropHelper(this).Handle));
            item.Items.Add(choose);

            // The apps are asked for when the submenu opens, so the menu of a tab does not wait for them.
            var filled = false;
            item.SubmenuOpened += (_, _) =>
            {
                if (filled)
                    return;

                filled = true;
                TryFileAction(path, () =>
                {
                    var apps = ShellFiles.AppsFor(path);
                    foreach (var (app, index) in apps.Select((app, index) => (app, index)))
                    {
                        var entry = new MenuItem { Header = new TextBlock { Text = app.Name } };
                        if (app.Icon != null)
                            entry.Icon = new Image { Source = app.Icon, Width = 16, Height = 16 };

                        entry.Click += (_, _) => TryFileAction(path, app.Open);
                        item.Items.Insert(index, entry);
                    }

                    if (apps.Count > 0)
                        item.Items.Insert(apps.Count, new Separator());
                });
            };
        }

        private void TryFileAction(string path, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _viewModel.Snackbar.ShowError(string.Format(CultureInfo.CurrentCulture,
                    Text("Message_OpenFileFailed_Format", "Could not open {0}: {1}"), Path.GetFileName(path), ex.Message));
            }
        }

        private static string Text(string key, string defaultValue) => ResourceExtension.Localization()?.GetString(key, defaultValue) ?? defaultValue;
    }
}
