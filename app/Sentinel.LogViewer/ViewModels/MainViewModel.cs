using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Sentinel.LogViewer.Helpers;
using Sentinel.LogViewer.Wpf;
using Sentinel.LogViewer.Wpf.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Sentinel.LogViewer.Core;
using Sentinel.LogViewer.Models;
using Sentinel.LogViewer.Services;
using Sentinel.LogViewer.Services.Updates;
using Sentinel.LogViewer;

namespace Sentinel.LogViewer.ViewModels;

/// <summary>
/// Main ViewModel for the application
/// </summary>
public partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
	private readonly LogReceiverService _udpReceiverService;
	private readonly LogFileParserService _fileParserService;
	private readonly ConfigurationService _configService;
	private readonly LocalizationService _localizationService;
	private readonly UpdateService _updateService;
	private string? _updateNotice;
	private bool _isListening;
	private bool _hasStarted;
	private bool _sourcesPanelOpen;
	private string _receiveStatusText = string.Empty;
	private ReceiveStatus _receiveStatus;
	private readonly System.Windows.Threading.DispatcherTimer _sourcesTimer = new() { Interval = TimeSpan.FromSeconds(1) };
	private string _lastLogTimestamp = string.Empty;
	private LogTabViewModel? _selectedTab;
	private string _currentLanguageFlag = "🇬🇧";
	private bool _isLoading;
	private string _loadingProgress = string.Empty;
	private TimeStampFormat _defaultTimeStampFormat;
	private TimeZoneInfo? _lastFileTimeZone;
	private Wpf.LevelDisplayMode _levelDisplay;
	private Wpf.RowHeightMode _rowHeight;
	private TabOrder _tabOrder;
	private TabLook _tabLook;
	private bool _arrangingTabs;
	private string _listFontFamilyName = string.Empty;
	private int _listFontSize = SettingsRules.DefaultListFontSize;
	private int _fontZoom;
	internal AvailableUpdate? NoticeUpdate { get; set; }
	private bool _minimizeToTray;
	private Core.LogEntryLevel? _trayNotifyLevel;
	private TimeSpan _trayNotifyInterval = TimeSpan.FromSeconds(SettingsRules.DefaultTrayNotifyInterval);

	private readonly CompositeDisposable _subscriptions = new();
	private readonly ApplicationTabService _applicationTabs;
	private readonly FilterPresetService _filterPresets;
	private IgnoreRule[] _ignoreRules = Array.Empty<IgnoreRule>();
	private bool _applyingFilterPreset;


	public MainViewModel(
		LogReceiverService udpReceiverService,
		LogFileParserService fileParserService,
		ConfigurationService configService,
		LocalizationService localizationService,
		UpdateService updateService,
		ApplicationTabService applicationTabService)
	{
		_udpReceiverService = udpReceiverService ?? throw new ArgumentNullException(nameof(udpReceiverService));
		_fileParserService = fileParserService ?? throw new ArgumentNullException(nameof(fileParserService));
		_configService = configService ?? throw new ArgumentNullException(nameof(configService));
		_localizationService = localizationService ?? throw new ArgumentNullException(nameof(localizationService));
		_updateService = updateService ?? throw new ArgumentNullException(nameof(updateService));
		_applicationTabs = applicationTabService ?? throw new ArgumentNullException(nameof(applicationTabService));
		_filterPresets = new FilterPresetService(_configService);
		RefreshFilterPresets();
		ReloadFileCommand = new RelayCommand<LogTabViewModel>(tab => _ = ReloadAsync(tab!, byHand: true), tab => tab?.CanReload == true);
		_reloadTimer.Tick += OnReloadTimer;
		_reloadTimer.Start();
		PropertyChangedEventManager.AddHandler(_localizationService, OnTextsChanged, System.Windows.Data.Binding.IndexerName);

		LogTabs = new ObservableCollection<LogTabViewModel>();
		LogTabs.CollectionChanged += OnLogTabsCollectionChanged;
		LoadRecentSessions();

		// Initialize commands
		StartListeningCommand = new AsyncRelayCommand(StartListeningAsync, () => !_isListening);
		ToggleReceivingCommand = new RelayCommand(() =>
		{
			if (_isListening)
				StopListening();
			else
				_ = StartListeningAsync();
		});
		ToggleSourcesPanelCommand = new RelayCommand(() => IsSourcesPanelOpen = !IsSourcesPanelOpen);
		IgnoreApplicationCommand = new RelayCommand<LogTabViewModel>(tab => ConfirmAndIgnore(tab, IgnoreScope.Application), tab => tab?.SenderKey != null);
		IgnoreApplicationFromSenderCommand = new RelayCommand<LogTabViewModel>(tab => ConfirmAndIgnore(tab, IgnoreScope.ApplicationFromSender), HasIpAddress);
		IgnoreSenderCommand = new RelayCommand<LogTabViewModel>(tab => ConfirmAndIgnore(tab, IgnoreScope.Sender), HasIpAddress);
		ManageSourcesCommand = new RelayCommand(() =>
		{
			IsSourcesPanelOpen = false;
			OpenSettings(SettingsViewModel.ReceivingId);
		});
		StopListeningCommand = new RelayCommand(StopListening, () => _isListening);
		OpenFileCommand = new RelayCommand(() => OpenFile(askColumnMapping: false));
		OpenFileWithMappingCommand = new RelayCommand(() => OpenFile(askColumnMapping: true));
		OpenSettingsCommand = new RelayCommand(() => OpenSettings());
		ManageFilterPresetsCommand = new RelayCommand(() => OpenSettings(SettingsViewModel.FilterPresetsId));
		SaveFilterPresetCommand = new RelayCommand(SaveFilterPreset, () => SelectedTab != null);
		ApplyFilterPresetCommand = new RelayCommand<FilterPreset>(ApplyFilterPreset, _ => SelectedTab != null);
		ExitCommand = new RelayCommand(() => System.Windows.Application.Current.Shutdown());
		AboutCommand = new RelayCommand(ShowAbout);
		ChangeLanguageCommand = new RelayCommand<string>(ChangeLanguage);
		ExportLogsCommand = new RelayCommand(() => ExportLogs(SelectedTab), () => SelectedTab != null);
		CloseTabCommand = new RelayCommand<LogTabViewModel>(CloseTab);
		PinTabCommand = new RelayCommand<LogTabViewModel>(tab => SetPinned(tab, true), tab => tab is { ShowPin: true });
		UnpinTabCommand = new RelayCommand<LogTabViewModel>(tab => SetPinned(tab, false), tab => tab is { IsPinned: true });
		CloseOtherTabsCommand = new RelayCommand<LogTabViewModel>(CloseOtherTabs, _ => LogTabs.Count > 1);
		SaveFilteredListCommand = new RelayCommand<LogTabViewModel>(SaveFilteredList);
		ChangeTimeZoneCommand = new RelayCommand<LogTabViewModel>(ChangeTimeZone);
		ResetSortCommand = new RelayCommand<LogTabViewModel>(tab =>
		{
			tab.SortDescending = false;
			tab.SortKey = null;
		}, tab => tab?.SortKey != null);
		CloseCurrentTabCommand = new RelayCommand(CloseCurrentTab, () => SelectedTab != null && LogTabs.Count > 0);
		CloseAllTabsCommand = new RelayCommand(CloseAllTabs, () => LogTabs.Count > 0);
		CloseTabsToTheRightCommand = new RelayCommand<LogTabViewModel>(CloseTabsToTheRight, tab => tab != null && LogTabs.IndexOf(tab) < LogTabs.Count - 1);
		SelectNextTabCommand = new RelayCommand(() => SelectTabRelative(1), () => LogTabs.Count > 1);
		SelectPreviousTabCommand = new RelayCommand(() => SelectTabRelative(-1), () => LogTabs.Count > 1);
		SkipUpdateCommand = new RelayCommand(SkipUpdate, () => NoticeUpdate != null);
		ShowShortcutsCommand = new RelayCommand(() => ShortcutsWindow.Show(System.Windows.Application.Current.MainWindow));
		ZoomInCommand = new RelayCommand(() => Zoom(1));
		ZoomOutCommand = new RelayCommand(() => Zoom(-1));
		ResetFontZoomCommand = new RelayCommand(() => Zoom(0));
		SaveFontZoomCommand = new RelayCommand(SaveFontZoom);
		SelectTabCommand = new RelayCommand<int>(SelectTab, number => LogTabs.Count > 0 && number is >= 1 and <= 9);
		ToggleTakeOverFiltersCommand = new RelayCommand<LogTabViewModel>(ToggleTakeOverFilters, tab => tab?.SenderKey != null);
		RemoveTakenOverFiltersCommand = new RelayCommand<LogTabViewModel>(RemoveTakenOverFilters);

		// Initialize current language flag
		UpdateLanguageFlag();

		// The sources of the receiver follow its changes; their numbers are read again while the panel is open
		_udpReceiverService.SourcesChanged += OnSourcesChanged;
		_sourcesTimer.Tick += (_, _) =>
		{
			foreach (var source in Sources)
				source.Refresh();
		};

		// Subscribe to log events
		// Buffer events for 250ms, filter empty batches, group by AppInfo.Id, and process each group as a batch
		_udpReceiverService.Log4JEventObservable
			.Where(logEvent => !IsIgnored(logEvent))
			.Buffer(TimeSpan.FromMilliseconds(250))
			.Where(list => list.Count > 0)
			.SelectMany(list => list.GroupBy(le => le.AppInfo.Id).Select(g => g.ToList()))
			.ObserveOn(new DispatcherSynchronizationContext(System.Windows.Application.Current.Dispatcher))
			.Subscribe(OnLogEvent);
		//_fileParserService.LogParsed += OnLogReceived;

		// Load configuration
		LoadConfiguration();
	}

	/// <summary>
	/// Processes a batch of log events grouped by AppInfo.Id
	/// </summary>
	/// <param name="logEvents">List of log events for a specific AppInfo.Id</param>
	private void OnLogEvent(IList<LogEvent> logEvents)
	{
		// We're already on the Dispatcher thread, no need to invoke
		if (logEvents == null || logEvents.Count == 0)
			return;

		// All events in this batch have the same AppInfo.Id (they were grouped)
		var firstEvent = logEvents[0];
		var appInfoId = firstEvent.AppInfo.Id;
		
		// A restarted application is another process, so the tab is chosen by what the settings say about restarts
		var route = _applicationTabs.Route(LogTabs, firstEvent.AppInfo, DateTime.UtcNow);
		foreach (var replaced in route.TabsToClose)
			CloseTab(replaced);

		var tab = route.Tab;
		if (tab == null)
		{
			tab = CreateLiveTab(firstEvent.AppInfo);
			AddTab(tab);
			SelectedTab = tab;
		}
		else if (tab.TargetName != appInfoId)
		{
			tab.TargetName = appInfoId;
			tab.Header = firstEvent.AppInfo.ToString();
		}
		
		// Add all log events from the batch to the tab (Cache replays to LogViewer when it subscribes)
		foreach (var logEvent in logEvents)
		{
			tab.AddLogEntry(logEvent.Entry);
		}
		LastLogTimestamp = DateTime.Now.ToString("HH:mm:ss");

		if (_trayNotifyLevel is { } level)
		{
			var alerts = logEvents.Where(logEvent => logEvent.Entry.Level >= level).ToList();
			if (alerts.Count > 0)
			{
				// The most important entry of the batch; the first of the highest level (the sort keeps the order of equal ones).
				var best = alerts.OrderByDescending(logEvent => logEvent.Entry.Level).First();
				// An application that sends no name (no log4japp) is shown by its sender, as its tab is.
				var appName = firstEvent.AppInfo.AppName?.Name;
				AlertsReceived?.Invoke(this, new TrayAlert(new WeakReference<LogTabViewModel>(tab), string.IsNullOrEmpty(appName) ? firstEvent.AppInfo.Sender : appName, best.Entry, alerts.Count));
			}
		}
	}

	/// <summary>How the level column of the log list shows the level</summary>
	public Wpf.LevelDisplayMode LevelDisplay
	{
		get => _levelDisplay;
		private set
		{
			if (_levelDisplay == value)
				return;

			_levelDisplay = value;
			OnPropertyChanged();
		}
	}

	/// <summary>How high the rows of the log list are</summary>
	public Wpf.RowHeightMode RowHeight
	{
		get => _rowHeight;
		private set
		{
			if (_rowHeight == value)
				return;

			_rowHeight = value;
			OnPropertyChanged();
		}
	}

	/// <summary>The font family of the log list; the font of the application when none is set</summary>
	public System.Windows.Media.FontFamily ListFontFamily =>
		string.IsNullOrEmpty(_listFontFamilyName) ? System.Windows.SystemFonts.MessageFontFamily : new System.Windows.Media.FontFamily(_listFontFamilyName);

	private int EffectiveFontSize => Math.Clamp(_listFontSize + _fontZoom, SettingsRules.MinListFontSize, SettingsRules.MaxListFontSize);

	/// <summary>The font size of the log list: the saved one and what the user zoomed in this session</summary>
	public double ListFontSize => EffectiveFontSize;

	/// <summary>Whether the size of this session differs from the saved one, which the status bar offers to save</summary>
	public bool IsFontZoomed => EffectiveFontSize != _listFontSize;

	public string FontZoomText => string.Format(CultureInfo.CurrentCulture, _localizationService.GetString("Zoom_FontSize", "Font size {0}"), EffectiveFontSize);

	/// <summary>Zooms the log list for this session</summary>
	public ICommand ZoomInCommand { get; }
	public ICommand ZoomOutCommand { get; }

	/// <summary>Goes back to the saved size</summary>
	public ICommand ResetFontZoomCommand { get; }

	/// <summary>Saves the size of this session as the font size of the settings</summary>
	public ICommand SaveFontZoomCommand { get; }

	/// <param name="step">1 or -1 to zoom, 0 to go back to the saved size</param>
	private void Zoom(int step)
	{
		_fontZoom = step == 0 ? 0 : Math.Clamp(_listFontSize + _fontZoom + step, SettingsRules.MinListFontSize, SettingsRules.MaxListFontSize) - _listFontSize;
		NotifyFont();
	}

	private void SaveFontZoom()
	{
		var config = _configService.LoadConfiguration();
		config.ListFontSize = EffectiveFontSize;
		_configService.SaveConfiguration(config);
		_listFontSize = config.ListFontSize;
		_fontZoom = 0;
		NotifyFont();
	}

	private void NotifyFont()
	{
		OnPropertyChanged(nameof(ListFontFamily));
		OnPropertyChanged(nameof(ListFontSize));
		OnPropertyChanged(nameof(IsFontZoomed));
		OnPropertyChanged(nameof(FontZoomText));
	}

	/// <summary>
	/// The format of the timestamp column that tabs show until the user picks another one for a tab
	/// </summary>
	public TimeStampFormat DefaultTimeStampFormat
	{
		get => _defaultTimeStampFormat;
		private set
		{
			if (_defaultTimeStampFormat == value)
				return;

			_defaultTimeStampFormat = value;
			OnPropertyChanged();
		}
	}

	public ObservableCollection<LogTabViewModel> LogTabs { get; }

	public LogTabViewModel? SelectedTab
	{
		get => _selectedTab;
		set
		{
			if (_selectedTab != value)
			{
				_selectedTab = value;
				OnPropertyChanged();
				// Update ExportLogsCommand CanExecute
				((RelayCommand)ExportLogsCommand).RaiseCanExecuteChanged();
				((RelayCommand)CloseCurrentTabCommand).RaiseCanExecuteChanged();
				((RelayCommand)CloseAllTabsCommand).RaiseCanExecuteChanged();
				((RelayCommand)SaveFilterPresetCommand).RaiseCanExecuteChanged();
				((RelayCommand<FilterPreset>)ApplyFilterPresetCommand).RaiseCanExecuteChanged();
			}
		}
	}

	private void OnLogTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
	{
		// A move lists the tab as new and as old, but it is the same tab: it keeps what the user set in it.
		var moved = e.Action == NotifyCollectionChangedAction.Move;
		if (e.NewItems != null && !moved)
		{
			// A new tab starts with the logger tree and the search fields the way the settings say, before its viewer exists. What the user changes in a tab
			// is saved as the setting, so that the next tab and the next start use it; tabs that are open keep what they have.
			var configuration = _configService.LoadConfiguration();
			foreach (var tab in e.NewItems.OfType<LogTabViewModel>())
			{
				tab.LoggerTreeOnLeft = configuration.LoggerTreeOnLeft;
				tab.LoggerTreeOpen = configuration.LoggerTreeOpen;
				tab.LoggerTreeWidth = configuration.LoggerTreeWidth;
				tab.SearchFields = SettingsRules.ParseSearchFields(configuration.SearchFields);
				tab.ColumnKeys = Wpf.LogColumns.Normalize(configuration.Columns);
				tab.PropertyChanged += OnTabViewSettingsChanged;
			}
		}

		if (e.OldItems != null && !moved)
		{
			foreach (var tab in e.OldItems.OfType<LogTabViewModel>())
				tab.PropertyChanged -= OnTabViewSettingsChanged;
		}

		((RelayCommand)CloseCurrentTabCommand).RaiseCanExecuteChanged();
		((RelayCommand)CloseAllTabsCommand).RaiseCanExecuteChanged();
		((RelayCommand<LogTabViewModel>)CloseOtherTabsCommand).RaiseCanExecuteChanged();
		((RelayCommand<LogTabViewModel>)CloseTabsToTheRightCommand).RaiseCanExecuteChanged();
		((RelayCommand)SelectNextTabCommand).RaiseCanExecuteChanged();
		((RelayCommand)SelectPreviousTabCommand).RaiseCanExecuteChanged();
	}

	/// <summary>
	/// Removes the selected tab; like the close button of a tab, it does not ask.
	/// </summary>
	private void CloseCurrentTab() => CloseTabAskingWhenPinned(SelectedTab);

	/// <summary>
	/// Asks the user a question of a command that closes tabs; the tests answer it themselves
	/// </summary>
	internal Func<string, string?, MessageBoxButton, MessageBoxResult> Ask { get; set; } = (message, caption, buttons) =>
		MessageDialogWindow.Show(System.Windows.Application.Current.MainWindow, message, caption, buttons, MessageBoxImage.Question);

	/// <summary>
	/// Closes a tab; a pinned tab only after the user confirms (the keyboard and the middle mouse button close it by accident easily)
	/// </summary>
	public void CloseTabAskingWhenPinned(LogTabViewModel? tab)
	{
		if (tab is { IsPinned: true })
		{
			var caption = _localizationService.GetString("Confirm_ClosePinned_Caption", "Close pinned tab");
			var message = _localizationService.GetString("Confirm_ClosePinned_Message", "This tab is pinned. Do you really want to close it?");
			if (Ask(message, caption, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
				return;
		}

		CloseTab(tab);
	}

	/// <summary>
	/// Removes a tab without asking (tab header close button and context menu).
	/// </summary>
	private void OnTabViewSettingsChanged(object? sender, PropertyChangedEventArgs e)
	{
		// A tab that comes from a session brings its own view; that is not a choice of the user for the next tab.
		if (sender is not LogTabViewModel tab || _restoringSession)
			return;

		var configuration = _configService.LoadConfiguration();
		switch (e.PropertyName)
		{
			case nameof(LogTabViewModel.LoggerTreeOnLeft):
				configuration.LoggerTreeOnLeft = tab.LoggerTreeOnLeft;
				break;
			case nameof(LogTabViewModel.LoggerTreeOpen):
				configuration.LoggerTreeOpen = tab.LoggerTreeOpen;
				break;
			case nameof(LogTabViewModel.LoggerTreeWidth):
				configuration.LoggerTreeWidth = Math.Clamp((int)Math.Round(tab.LoggerTreeWidth), SettingsRules.MinLoggerTreeWidth, SettingsRules.MaxLoggerTreeWidth);
				break;
			case nameof(LogTabViewModel.ColumnKeys):
				configuration.Columns = Wpf.LogColumns.Normalize(tab.ColumnKeys);
				break;
			case nameof(LogTabViewModel.SearchFields):
				if (_applyingFilterPreset)
					return;

				configuration.SearchFields = tab.SearchFields.ToString();
				break;
			default:
				return;
		}

		_configService.SaveConfiguration(configuration);
	}

	private LogTabViewModel CreateLiveTab(AppInfo appInfo)
	{
		var key = ApplicationTabService.KeyOf(appInfo);
		var tab = new LogTabViewModel
		{
			Header = appInfo.ToString(),
			TargetName = appInfo.Id,
			MaxCount = _configService.LoadConfiguration().MaxLogEntriesPerTab,
			SenderKey = key,
			ApplicationName = appInfo.AppName?.Name ?? string.Empty,
			Sender = appInfo.Sender,
			TakesOverFilters = _applicationTabs.TakesOverFilters(key),
			RestartBehavior = _applicationTabs.RestartBehaviorOf(key)
		};

		var filters = _applicationTabs.FiltersForNewTab(key);
		if (filters != null)
		{
			tab.FilterState = filters;
			tab.FiltersTakenOver = true;
		}

		tab.ColourIndex = TabColors.Choose(key, LogTabs.Where(open => open.SenderKey != null).Select(open => (open.SenderKey!, open.ColourIndex)));
		tab.Look = _tabLook;
		tab.PinOrder = _applicationTabs.PinOrderOf(key);
		tab.PropertyChanged += OnLiveTabPropertyChanged;
		return tab;
	}

	/// <summary>
	/// Keeps the filters of a tab for the next tab of its application
	/// </summary>
	private void OnLiveTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName != nameof(LogTabViewModel.FilterState) || sender is not LogTabViewModel { SenderKey: { } key } tab)
			return;

		_applicationTabs.RememberFilters(key, tab.FilterState);
		// The time range is not taken over, so it does not keep the notice of taken over filters.
		if (tab.FilterState?.WithoutTimeRange().IsEmpty != false)
			tab.FiltersTakenOver = false;
	}

	private void ToggleTakeOverFilters(LogTabViewModel? tab)
	{
		if (tab?.SenderKey is not { } key)
			return;

		var value = !tab.TakesOverFilters;
		_applicationTabs.SetTakesOverFilters(key, value);
		foreach (var other in LogTabs.Where(t => t.SenderKey == key))
			other.TakesOverFilters = value;

		if (value)
			_applicationTabs.RememberFilters(key, tab.FilterState);
	}

	/// <summary>
	/// Sets what happens when the application of the tab starts again
	/// </summary>
	public void SetRestartBehavior(LogTabViewModel tab, RestartBehavior behavior)
	{
		if (tab.SenderKey is not { } key)
			return;

		_applicationTabs.SetRestartBehavior(key, behavior);
		foreach (var other in LogTabs.Where(t => t.SenderKey == key))
			other.RestartBehavior = behavior;
	}

	private void RemoveTakenOverFilters(LogTabViewModel? tab)
	{
		if (tab == null)
			return;

		tab.FilterState = new LogViewerFilterState();
		tab.FiltersTakenOver = false;
	}

	private void CloseTab(LogTabViewModel? tab)
	{
		var index = tab == null ? -1 : LogTabs.IndexOf(tab);
		if (index < 0)
			return;

		var wasSelected = ReferenceEquals(tab, SelectedTab);
		LogTabs.RemoveAt(index);

		if (LogTabs.Count == 0)
			SelectedTab = null;
		else if (wasSelected)
			SelectedTab = LogTabs[Math.Min(index, LogTabs.Count - 1)];
	}

	/// <summary>
	/// Removes every tab except the given one after the user confirms.
	/// </summary>
	private void CloseOtherTabs(LogTabViewModel? tab)
	{
		if (tab == null || !LogTabs.Contains(tab) || LogTabs.Count < 2)
			return;

		var caption = _localizationService.GetString("Confirm_CloseOtherTabs_Caption", "Close all other tabs");
		var message = _localizationService.GetString(
			"Confirm_CloseOtherTabs_Message",
			"Do you really want to close all other tabs?");
		if (Ask(message, caption, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
			return;

		var others = LogTabs.Where(t => !ReferenceEquals(t, tab)).ToList();
		var withPinned = AskAboutPinned(others);
		if (withPinned == null)
			return;

		foreach (var other in others.Where(t => withPinned == true || !t.IsPinned))
			LogTabs.Remove(other);

		SelectedTab = tab;
	}

	/// <summary>
	/// Removes the tabs to the right of the given one after the user confirms.
	/// </summary>
	private void CloseTabsToTheRight(LogTabViewModel? tab)
	{
		var index = tab == null ? -1 : LogTabs.IndexOf(tab);
		if (index < 0 || index == LogTabs.Count - 1)
			return;

		var caption = _localizationService.GetString("Confirm_CloseTabsToTheRight_Caption", "Close tabs to the right");
		var message = _localizationService.GetString(
			"Confirm_CloseTabsToTheRight_Message",
			"Do you really want to close all tabs to the right of this one?");
		if (Ask(message, caption, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
			return;

		var rightOfIt = LogTabs.Skip(index + 1).ToList();
		var withPinned = AskAboutPinned(rightOfIt);
		if (withPinned == null)
			return;

		var closed = rightOfIt.Where(t => withPinned == true || !t.IsPinned).ToList();
		var selectedIsClosed = closed.Contains(SelectedTab!);
		foreach (var right in closed)
			LogTabs.Remove(right);

		if (selectedIsClosed)
			SelectedTab = tab;
	}

	/// <summary>
	/// Selects the next or the previous tab; after the last one it goes on with the first, as in a browser.
	/// </summary>
	private void SelectTabRelative(int step)
	{
		if (LogTabs.Count == 0)
			return;

		var index = SelectedTab == null ? 0 : LogTabs.IndexOf(SelectedTab);
		SelectedTab = LogTabs[(index + step + LogTabs.Count) % LogTabs.Count];
	}

	/// <summary>
	/// Selects the tab with the given number (1 is the first); 9 is always the last tab, as in a browser.
	/// </summary>
	private void SelectTab(int number)
	{
		if (LogTabs.Count == 0)
			return;

		SelectedTab = LogTabs[number == 9 ? LogTabs.Count - 1 : Math.Min(number, LogTabs.Count) - 1];
	}

	/// <summary>
	/// Opens the dialog for the time zones of the tab. The zone that is chosen for a file is the one that the next file without a zone in its
	/// times takes, until the app is closed; logs from the network never take it.
	/// </summary>
	private void ChangeTimeZone(LogTabViewModel? tab)
	{
		// The menu of the column header does not know its tab (the control is its own DataContext), and it is always the tab that is shown.
		tab ??= SelectedTab;
		if (tab == null)
			return;

		// The times of a live tab all have a zone, so its first entry is as good as any, and the search through a long list is saved.
		var sample = tab.IsLive
			? tab.LogEntries.FirstOrDefault()
			: tab.LogEntries.FirstOrDefault(entry => entry.TimeStamp.Kind == DateTimeKind.Unspecified) ?? tab.LogEntries.FirstOrDefault();
		var viewModel = new TimeZoneViewModel(tab.IsLive, tab.FileTimeZone, tab.DisplayTimeZone, sample, _localizationService);
		if (new TimeZoneWindow(viewModel).ShowDialog(System.Windows.Application.Current.MainWindow) != true)
			return;

		tab.DisplayTimeZone = viewModel.DisplayZone;
		if (!tab.IsLive)
		{
			tab.FileTimeZone = viewModel.FileZone;
			_lastFileTimeZone = viewModel.FileZone;
		}
	}

	/// <summary>
	/// Saves the entries the tab currently shows (filters applied).
	/// </summary>
	private void SaveFilteredList(LogTabViewModel? tab)
	{
		if (tab == null)
			return;

		if (ReferenceEquals(tab, SelectedTab))
		{
			ExportLogs(tab);
			return;
		}

		// The viewer of a tab exists once the tab has been shown, so select it before exporting.
		SelectedTab = tab;
		System.Windows.Application.Current.Dispatcher.InvokeAsync(() => ExportLogs(tab), DispatcherPriority.Loaded);
	}

	/// <summary>
	/// Clears all tabs after user confirms.
	/// </summary>
	private void CloseAllTabs()
	{
		var caption = _localizationService.GetString("Confirm_CloseAllTabs_Caption", "Close all tabs");
		var message = _localizationService.GetString(
			"Confirm_CloseAllTabs_Message",
			"Do you really want to close all tabs?");
		if (Ask(message, caption, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
			return;

		var withPinned = AskAboutPinned(LogTabs.ToList());
		if (withPinned == null)
			return;

		foreach (var tab in LogTabs.Where(t => withPinned == true || !t.IsPinned).ToList())
			LogTabs.Remove(tab);

		if (SelectedTab != null && !LogTabs.Contains(SelectedTab))
			SelectedTab = LogTabs.FirstOrDefault();
	}

	/// <summary>
	/// When some of the tabs that are about to be closed are pinned, asks whether to close them too
	/// </summary>
	/// <returns>True to close the pinned tabs as well, false to keep them, null when the user cancels</returns>
	private bool? AskAboutPinned(IEnumerable<LogTabViewModel> affected)
	{
		if (!affected.Any(tab => tab.IsPinned))
			return true;

		var caption = _localizationService.GetString("Confirm_ClosePinned_Caption", "Close pinned tab");
		var message = _localizationService.GetString("Confirm_ClosePinnedToo_Message", "Some of these tabs are pinned. Close the pinned tabs too?");
		return Ask(message, caption, MessageBoxButton.YesNoCancel) switch
		{
			MessageBoxResult.Yes => true,
			MessageBoxResult.No => false,
			_ => null
		};
	}

	/// <summary>
	/// Moves the given tab next to a target tab (e.g. after a header drag-and-drop).
	/// </summary>
	/// <param name="source">Tab being dragged.</param>
	/// <param name="target">Tab header that was dropped on.</param>
	/// <param name="insertBefore">
	/// When true, the source is inserted before the target; when false, after the target.
	/// </param>
	public void MoveTab(LogTabViewModel source, LogTabViewModel target, bool insertBefore)
	{
		if (source == null || target == null || ReferenceEquals(source, target))
			return;

		// Pinned tabs stand first and move only among themselves; a tab that is not pinned cannot be dropped between them.
		if (source.IsPinned != target.IsPinned)
			return;

		var oldIndex = LogTabs.IndexOf(source);
		var targetIndex = LogTabs.IndexOf(target);
		if (oldIndex < 0 || targetIndex < 0)
			return;

		var newIndex = insertBefore ? targetIndex : targetIndex + 1;
		if (oldIndex < newIndex)
			newIndex--;

		if (oldIndex == newIndex)
			return;

		newIndex = Math.Clamp(newIndex, 0, LogTabs.Count - 1);
		LogTabs.Move(oldIndex, newIndex);

		if (source.IsPinned)
		{
			// The new order of the pinned tabs is kept for their applications.
			var keys = LogTabs.Where(t => t.IsPinned && t.SenderKey != null).Select(t => t.SenderKey!).Distinct().ToList();
			_applicationTabs.SetPinOrder(keys);
			foreach (var pinned in LogTabs.Where(t => t.IsPinned && t.SenderKey != null))
				pinned.PinOrder = _applicationTabs.PinOrderOf(pinned.SenderKey!);
		}
		else if (_tabOrder != TabOrder.ByHand)
		{
			// Moving a tab by hand: from now on nothing is sorted and a new tab goes to the end.
			_tabOrder = TabOrder.ByHand;
			var configuration = _configService.LoadConfiguration();
			configuration.TabOrder = nameof(TabOrder.ByHand);
			_configService.SaveConfiguration(configuration);
		}
	}

	/// <summary>
	/// Adds a tab and puts it where it belongs: after the pinned tabs, and in its place when the tabs are sorted
	/// </summary>
	private void AddTab(LogTabViewModel tab)
	{
		LogTabs.Add(tab);
		ArrangeTabs();
	}

	/// <summary>
	/// Puts the tabs in the order of the setting, with the pinned tabs first
	/// </summary>
	private void ArrangeTabs()
	{
		if (_arrangingTabs)
			return;

		_arrangingTabs = true;
		try
		{
			var wanted = TabOrdering.Arrange(LogTabs.ToList(), _tabOrder);
			for (var i = 0; i < wanted.Count; i++)
			{
				var current = LogTabs.IndexOf(wanted[i]);
				if (current != i)
					LogTabs.Move(current, i);
			}
		}
		finally
		{
			_arrangingTabs = false;
		}
	}

	/// <summary>
	/// Pins or unpins the tabs of the application of a tab; every tab of the application follows, also the ones that open later
	/// </summary>
	private void SetPinned(LogTabViewModel? tab, bool pinned)
	{
		if (tab?.SenderKey is not { } key)
			return;

		var order = _applicationTabs.SetPinned(key, pinned);
		foreach (var other in LogTabs.Where(t => t.SenderKey == key))
			other.PinOrder = order;

		ArrangeTabs();
		((RelayCommand<LogTabViewModel>)PinTabCommand).RaiseCanExecuteChanged();
		((RelayCommand<LogTabViewModel>)UnpinTabCommand).RaiseCanExecuteChanged();
	}

	public bool IsListening
	{
		get => _isListening;
		private set
		{
			if (_isListening != value)
			{
				_isListening = value;
				OnPropertyChanged();
				((AsyncRelayCommand)StartListeningCommand).RaiseCanExecuteChanged();
				((RelayCommand)StopListeningCommand).RaiseCanExecuteChanged();
			}
		}
	}

	/// <summary>
	/// The sources that receive logs, for the panel of the status bar
	/// </summary>
	public ObservableCollection<ReceiveSourceViewModel> Sources { get; } = new();

	/// <summary>
	/// What the status bar says about receiving, e.g. "Receiving · 2 of 3 sources"
	/// </summary>
	public string ReceiveStatusText
	{
		get => _receiveStatusText;
		private set
		{
			if (_receiveStatusText != value)
			{
				_receiveStatusText = value;
				OnPropertyChanged();
			}
		}
	}

	public ReceiveStatus ReceiveStatus
	{
		get => _receiveStatus;
		private set
		{
			if (_receiveStatus != value)
			{
				_receiveStatus = value;
				OnPropertyChanged();
			}
		}
	}

	/// <summary>
	/// Whether the panel with the sources is open above the status bar
	/// </summary>
	public bool IsSourcesPanelOpen
	{
		get => _sourcesPanelOpen;
		set
		{
			if (_sourcesPanelOpen == value)
				return;

			_sourcesPanelOpen = value;
			if (value)
			{
				RefreshSources();
				_sourcesTimer.Start();
			}
			else
			{
				_sourcesTimer.Stop();
			}

			OnPropertyChanged();
		}
	}

	/// <summary>
	/// Drops the logs of the application of the tab, from any IP address, from now on and closes its tabs; the parameter is the <see cref="LogTabViewModel"/>
	/// </summary>
	public ICommand IgnoreApplicationCommand { get; }

	/// <summary>
	/// Drops the logs of the application of the tab from the IP address of the tab only, and closes that tab
	/// </summary>
	public ICommand IgnoreApplicationFromSenderCommand { get; }

	/// <summary>
	/// Drops the logs of every application from the IP address of the tab and closes the tabs that come from it
	/// </summary>
	public ICommand IgnoreSenderCommand { get; }

	private static bool HasIpAddress(LogTabViewModel? tab) =>
		tab?.SenderKey != null && System.Net.IPAddress.TryParse(IgnoreRule.IpOf(tab.Sender), out _);

	private bool IsIgnored(LogEvent logEvent)
	{
		foreach (var rule in _ignoreRules)
		{
			if (rule.Matches(logEvent.AppInfo.AppName?.Name, logEvent.AppInfo.Sender))
				return true;
		}

		return false;
	}

	private void ConfirmAndIgnore(LogTabViewModel? tab, IgnoreScope scope)
	{
		if (tab == null)
			return;

		var ip = IgnoreRule.IpOf(tab.Sender);
		var (key, text) = scope switch
		{
			IgnoreScope.Application => ("Ignore_ConfirmApplication", "Ignore the application “{0}” from any IP address? Its tabs are closed and its logs are dropped from now on."),
			IgnoreScope.ApplicationFromSender => ("Ignore_ConfirmApplicationFromSender", "Ignore the application “{0}” from the IP address {1}? Its tab is closed and its logs are dropped from now on."),
			_ => ("Ignore_ConfirmSender", "Ignore the IP address {1}? Its tabs are closed and its logs are dropped from now on.")
		};
		var message = string.Format(CultureInfo.CurrentCulture, _localizationService.GetString(key, text), tab.ApplicationName, ip);
		var owner = System.Windows.Application.Current.MainWindow;
		if (MessageDialogWindow.Show(owner, message, _localizationService.GetString("Ignore_ConfirmCaption", "Ignore sender"),
			    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
			Ignore(tab, scope);
	}

	/// <summary>
	/// Adds a rule for the tab, saves it, and closes the tabs that it matches
	/// </summary>
	public void Ignore(LogTabViewModel tab, IgnoreScope scope)
	{
		var ip = IgnoreRule.IpOf(tab.Sender);
		var rule = scope switch
		{
			IgnoreScope.Application => new IgnoreRule { Application = tab.ApplicationName },
			IgnoreScope.ApplicationFromSender => new IgnoreRule { Application = tab.ApplicationName, Ip = ip },
			_ => new IgnoreRule { Ip = ip }
		};
		var configuration = _configService.LoadConfiguration();
		if (!configuration.IgnoreRules.Any(existing => string.Equals(existing.Ip, rule.Ip, StringComparison.OrdinalIgnoreCase)
		                                              && string.Equals(existing.Application, rule.Application, StringComparison.OrdinalIgnoreCase)))
		{
			configuration.IgnoreRules.Add(rule);
			_configService.SaveConfiguration(configuration);
		}

		_ignoreRules = configuration.IgnoreRules.ToArray();
		foreach (var matching in LogTabs.Where(candidate => candidate.IsLive && rule.Matches(candidate.ApplicationName, candidate.Sender)).ToList())
			CloseTab(matching);
	}

	/// <summary>
	/// Starts all sources, or stops them when some receive
	/// </summary>
	public ICommand ToggleReceivingCommand { get; }

	public ICommand ToggleSourcesPanelCommand { get; }

	/// <summary>
	/// Opens the settings where the addresses are
	/// </summary>
	public ICommand ManageSourcesCommand { get; }

	private void OnSourcesChanged(object? sender, EventArgs e)
	{
		var dispatcher = System.Windows.Application.Current?.Dispatcher;
		if (dispatcher == null || dispatcher.CheckAccess())
			RefreshSources();
		else
			dispatcher.InvokeAsync(RefreshSources);
	}

	/// <summary>
	/// Makes the rows of the panel the sources of the receiver and works out what the status bar says
	/// </summary>
	private void RefreshSources()
	{
		var current = _udpReceiverService.Sources;
		for (var i = Sources.Count - 1; i >= 0; i--)
		{
			if (!current.Contains(Sources[i].Source))
				Sources.RemoveAt(i);
		}

		for (var i = 0; i < current.Count; i++)
		{
			var existing = Sources.FirstOrDefault(row => ReferenceEquals(row.Source, current[i]));
			if (existing == null)
			{
				Sources.Insert(i, new ReceiveSourceViewModel(current[i], _udpReceiverService, _localizationService));
				continue;
			}

			var index = Sources.IndexOf(existing);
			if (index != i)
				Sources.Move(index, i);

			existing.Refresh();
		}

		var listening = current.Count(source => source.State == ReceiveSourceState.Listening);
		IsListening = listening > 0;
		if (current.Count == 0)
		{
			ReceiveStatus = ReceiveStatus.Stopped;
			ReceiveStatusText = _localizationService.GetString("Receive_NoSources", "No sources");
		}
		else if (listening == 0)
		{
			if (current.Any(source => source.State == ReceiveSourceState.Failed))
			{
				ReceiveStatus = ReceiveStatus.Failed;
				ReceiveStatusText = _localizationService.GetString("Receive_Failed", "Could not start");
			}
			else if (_hasStarted)
			{
				ReceiveStatus = ReceiveStatus.Stopped;
				ReceiveStatusText = _localizationService.GetString("Receive_Stopped", "Stopped");
			}
			else
			{
				ReceiveStatus = ReceiveStatus.Ready;
				ReceiveStatusText = _localizationService.GetString("Receive_Ready", "Ready");
			}
		}
		else if (listening == current.Count)
		{
			ReceiveStatus = ReceiveStatus.Active;
			ReceiveStatusText = current.Count == 1
				? _localizationService.GetString("Receive_Active", "Listening")
				: string.Format(CultureInfo.CurrentCulture, _localizationService.GetString("Receive_ActiveMany", "Listening · {0} sources"), current.Count);
		}
		else
		{
			ReceiveStatus = ReceiveStatus.Partial;
			ReceiveStatusText = string.Format(CultureInfo.CurrentCulture,
				_localizationService.GetString("Receive_ActivePartial", "Listening · {0} of {1} sources"), listening, current.Count);
		}
	}

	/// <summary>
	/// The card at the bottom of the window for hints and errors
	/// </summary>
	public SnackbarViewModel Snackbar { get; } = new();

	public string LastLogTimestamp
	{
		get => _lastLogTimestamp;
		set
		{
			if (_lastLogTimestamp != value)
			{
				_lastLogTimestamp = value;
				OnPropertyChanged();
			}
		}
	}

	public ICommand StartListeningCommand { get; }
	public ICommand StopListeningCommand { get; }
	public ICommand OpenFileCommand { get; }
	public ICommand OpenFileWithMappingCommand { get; }
	public ICommand OpenSettingsCommand { get; }

	/// <summary>
	/// The saved filter presets, for the menu
	/// </summary>
	public ObservableCollection<FilterPreset> FilterPresets { get; } = new();

	public bool HasFilterPresets => FilterPresets.Count > 0;

	public ICommand ManageFilterPresetsCommand { get; }
	public ICommand SaveFilterPresetCommand { get; }

	/// <summary>
	/// Applies a preset to the selected tab; the parameter is the <see cref="FilterPreset"/>
	/// </summary>
	public ICommand ApplyFilterPresetCommand { get; }
	public ICommand ExitCommand { get; }
	public ICommand AboutCommand { get; }

	/// <summary>Whether minimizing the window moves it to the tray</summary>
	public bool MinimizeToTray => _minimizeToTray;

	/// <summary>The shortest time between two notifications in the tray</summary>
	public TimeSpan TrayNotifyInterval => _trayNotifyInterval;

	/// <summary>The title and the text of the notification for an alert, in the language of the user</summary>
	public (string Title, string Text) TrayNotificationOf(TrayAlert alert) => TrayNotificationText.Build(alert.AppName, alert.Entry, alert.Count,
		_localizationService.GetString("Tray_MoreEntries", "(+{0} more)"));

	/// <summary>Raised for the entries at or above the level of the tray setting in a batch of received entries; never when the setting is off</summary>
	public event EventHandler<TrayAlert>? AlertsReceived;

	/// <summary>Opens the window with the keyboard and mouse commands</summary>
	public ICommand ShowShortcutsCommand { get; }

	/// <summary>Skips the version that the status bar announces: it and older ones are not announced again</summary>
	public ICommand SkipUpdateCommand { get; }

	/// <summary>
	/// Status bar text announcing an available update, or null
	/// </summary>
	public string? UpdateNotice
	{
		get => _updateNotice;
		private set
		{
			if (_updateNotice != value)
			{
				_updateNotice = value;
				OnPropertyChanged();
			}
		}
	}
	public ICommand ChangeLanguageCommand { get; }
	public ICommand ExportLogsCommand { get; }
	public ICommand CloseTabCommand { get; }

	/// <summary>Pins the tabs of the application of a tab (the parameter): they stand first, and the pin is kept for the application</summary>
	public ICommand PinTabCommand { get; }

	/// <summary>Takes the pin off the tabs of the application of a tab</summary>
	public ICommand UnpinTabCommand { get; }

	/// <summary>Switches whether new tabs of the application of the tab take over its filters; the parameter is the tab</summary>
	public ICommand ToggleTakeOverFiltersCommand { get; }

	/// <summary>Removes the filters that the tab took over from an earlier tab; the parameter is the tab</summary>
	public ICommand RemoveTakenOverFiltersCommand { get; }
	public ICommand CloseOtherTabsCommand { get; }
	public ICommand SaveFilteredListCommand { get; }

	/// <summary>Opens the dialog for the time zones of a tab; the parameter is the tab</summary>
	public ICommand ChangeTimeZoneCommand { get; }

	/// <summary>Shows the entries of a tab in the order in which they came in; the parameter is the tab</summary>
	public ICommand ResetSortCommand { get; }
	public ICommand CloseCurrentTabCommand { get; }

	/// <summary>Closes the tabs to the right of the tab; the parameter is the tab</summary>
	public ICommand CloseTabsToTheRightCommand { get; }

	public ICommand SelectNextTabCommand { get; }
	public ICommand SelectPreviousTabCommand { get; }

	/// <summary>Selects a tab by its number, 1 to 9 (9 is the last tab); the parameter is the number</summary>
	public ICommand SelectTabCommand { get; }
	public ICommand CloseAllTabsCommand { get; }

	/// <summary>
	/// Gets the flag emoji for the current language
	/// </summary>
	public string CurrentLanguageFlag
	{
		get => _currentLanguageFlag;
		private set
		{
			if (_currentLanguageFlag != value)
			{
				_currentLanguageFlag = value;
				OnPropertyChanged();
			}
		}
	}

	/// <summary>
	/// Gets the list of available languages with flags
	/// </summary>
	public Dictionary<string, string> AvailableLanguages => Services.LocalizationService.AvailableLanguages;

	/// <summary>
	/// Gets or sets whether the application is currently loading a file
	/// </summary>
	public bool IsLoading
	{
		get => _isLoading;
		private set
		{
			if (_isLoading != value)
			{
				_isLoading = value;
				OnPropertyChanged();
			}
		}
	}

	/// <summary>
	/// Gets or sets the loading progress message
	/// </summary>
	public string LoadingProgress
	{
		get => _loadingProgress;
		private set
		{
			if (_loadingProgress != value)
			{
				_loadingProgress = value;
				OnPropertyChanged();
			}
		}
	}

	internal void LoadConfiguration()
	{
		var config = _configService.LoadConfiguration();
		DefaultTimeStampFormat = TimeStampFormats.Parse(config.TimeStampFormat);
		if (config.ListFontFamily.Length > 0 && !SettingsRules.IsInstalledFont(config.ListFontFamily))
		{
			Snackbar.ShowError(string.Format(CultureInfo.CurrentCulture,
				_localizationService.GetString("Message_FontMissing", "The font “{0}” is not installed. The default font is used instead."), config.ListFontFamily));
			config.ListFontFamily = string.Empty;
			_configService.SaveConfiguration(config);
		}

		_listFontFamilyName = config.ListFontFamily;
		LevelDisplay = SettingsRules.ParseLevelDisplay(config.LevelDisplay);
		RowHeight = SettingsRules.ParseRowHeight(config.RowHeight);
		_tabLook = TabOrdering.ParseLook(config.TabLook);
		foreach (var open in LogTabs)
			open.Look = _tabLook;

		// A sorted order is applied once when it is chosen; by hand nothing is sorted.
		var order = TabOrdering.Parse(config.TabOrder);
		if (order != _tabOrder)
		{
			_tabOrder = order;
			ArrangeTabs();
		}

		_listFontSize = config.ListFontSize;
		_fontZoom = 0;
		NotifyFont();
		_minimizeToTray = config.MinimizeToTray;
		_trayNotifyLevel = SettingsRules.ParseTrayNotifyLevel(config.TrayNotifyLevel);
		_trayNotifyInterval = TimeSpan.FromSeconds(config.TrayNotifyIntervalSeconds);
		_udpReceiverService.Configure(config.Ports);
		_ignoreRules = config.IgnoreRules.ToArray();

		if (config.CheckForUpdates && UpdateNotice == null)
			_ = CheckForUpdatesInBackgroundAsync(UpdateService.IncludesPrereleases(config));
            
		if (config.AutoStartListening)
		{
			Task.Run(async () =>
			{
				await Task.Delay(500); // Small delay to ensure UI is ready
				System.Windows.Application.Current.Dispatcher.Invoke(() => { _ = StartListeningAsync(); });
			});
		}
	}

	/// <summary>
	/// Starts all sources. A source that cannot be started (e.g. the port is in use) shows why in the panel; when none can be started,
	/// a message says so.
	/// </summary>
	private async Task StartListeningAsync()
	{
		try
		{
			_hasStarted = true;
			var config = _configService.LoadConfiguration();
			var result = await _udpReceiverService.StartListeningAsync(config.Ports);
			RefreshSources();

			if (!result.AnyStarted && !string.IsNullOrEmpty(result.ErrorMessage))
			{
				var caption = _localizationService.GetString("Error_StartingListenerCaption", "Error starting listener");
				MessageDialogWindow.Show(null, result.ErrorMessage, caption, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}
		catch (Exception ex)
		{
			RefreshSources();
			var caption = _localizationService.GetString("Error_StartingListenerCaption", "Error starting listener");
			MessageDialogWindow.Show(null, ex.Message, caption, MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private void StopListening()
	{
		try
		{
			_udpReceiverService.StopListening();
			RefreshSources();
		}
		catch (Exception ex)
		{
			Snackbar.ShowError(_localizationService.GetString("Error_StoppingListener", $"Error stopping listener: {ex.Message}"));
		}
	}

	private void OpenFile(bool askColumnMapping)
	{
		var dialog = new OpenFileDialog
		{
			Filter = "Log Files (*.xml;*.log;*.txt;*.json)|*.xml;*.log;*.txt;*.json|XML Files (*.xml)|*.xml|Text Files (*.txt;*.log)|*.txt;*.log|JSON Files (*.json)|*.json|All Files (*.*)|*.*",
			Title = _localizationService.GetString("Import_OpenTitle", "Open Log File"),
			Multiselect = true
		};

		if (dialog.ShowDialog() == true && dialog.FileNames.Length > 0)
			BeginImportPathsFromUi(dialog.FileNames, askColumnMapping);
	}

	/// <summary>
	/// Starts unified import for paths given by the open-file dialog or drag-drop (filters and asks destination).
	/// </summary>
	/// <param name="rawPaths">Paths to import</param>
	/// <param name="askColumnMapping">Whether to show the column mapping dialog for text files</param>
	public void BeginImportPathsFromUi(IEnumerable<string> rawPaths, bool askColumnMapping = false)
	{
		var filtered = (rawPaths ?? Enumerable.Empty<string>())
			.Where(IsSupportedImportPath)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();

		if (filtered.Count == 0)
		{
			Snackbar.Show(_localizationService.GetString("Import_NoSupportedFiles", "No supported log files were found."));
			return;
		}

		if (IsLoading)
			return;

		if (!TryResolveImportBatchContext(filtered, out var ctx) || ctx == null)
			return;

		ctx.AskColumnMapping = askColumnMapping;
		_ = RunImportBatchAsync(filtered, ctx);
	}

	/// <summary>
	/// Returns whether the path is a supported regular file for import (aligned with the open-file filter).
	/// </summary>
	private static bool IsSupportedImportPath(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
			return false;

		try
		{
			var attributes = File.GetAttributes(path);
			if ((attributes & FileAttributes.Directory) != 0 || (attributes & FileAttributes.Device) != 0)
				return false;
		}
		catch
		{
			return false;
		}

		var extension = Path.GetExtension(path);
		return extension.Equals(".xml", StringComparison.OrdinalIgnoreCase)
		       || extension.Equals(".log", StringComparison.OrdinalIgnoreCase)
		       || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
		       || extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
		       || extension.Length == 0;
	}

	/// <summary>
	/// Shows the destination dialog when needed and builds the batch context.
	/// </summary>
	private bool TryResolveImportBatchContext(IReadOnlyList<string> paths, out LogFileImportBatchContext? ctx)
	{
		ctx = null;
		if (paths.Count == 0)
			return false;

		if (LogTabs.Count == 0 && paths.Count == 1)
		{
			ctx = new LogFileImportBatchContext(LogFileImportBatchContext.DestinationMode.PerFileNewTab, null, null);
			return true;
		}

		var owner = System.Windows.Application.Current.MainWindow;
		var sharedHeader = paths.Count > 1
			? _localizationService.GetString("Import_TabMerged", "Merged import")
			: Path.GetFileName(paths[0]);

		if (LogTabs.Count == 0)
		{
			var dlgMinimal = new ImportDestinationWindow(LogTabs.ToList(), null, showExistingTabOption: false,
					showPerFileNewTabOption: paths.Count > 1)
			{
				Owner = owner
			};
			if (dlgMinimal.ShowDialog() != true)
				return false;

			ctx = dlgMinimal.SelectedMode == LogFileImportBatchContext.DestinationMode.SingleNewTab
				? new LogFileImportBatchContext(LogFileImportBatchContext.DestinationMode.SingleNewTab, null, sharedHeader)
				: new LogFileImportBatchContext(LogFileImportBatchContext.DestinationMode.PerFileNewTab, null, null);
			return true;
		}

		var dlgFull = new ImportDestinationWindow(LogTabs.ToList(), SelectedTab, showExistingTabOption: true,
				showPerFileNewTabOption: paths.Count > 1)
		{
			Owner = owner
		};
		if (dlgFull.ShowDialog() != true)
			return false;

		switch (dlgFull.SelectedMode)
		{
			case LogFileImportBatchContext.DestinationMode.ExistingTab:
				var tab = dlgFull.SelectedExistingTab;
				if (tab == null)
					return false;
				ctx = new LogFileImportBatchContext(LogFileImportBatchContext.DestinationMode.ExistingTab, tab, null);
				return true;
			case LogFileImportBatchContext.DestinationMode.SingleNewTab:
				ctx = new LogFileImportBatchContext(LogFileImportBatchContext.DestinationMode.SingleNewTab, null, sharedHeader);
				return true;
			default:
				ctx = new LogFileImportBatchContext(LogFileImportBatchContext.DestinationMode.PerFileNewTab, null, null);
				return true;
		}
	}

	/// <summary>
	/// Parses each file in order and applies logs according to <paramref name="ctx"/>.
	/// </summary>
	private async Task RunImportBatchAsync(IReadOnlyList<string> paths, LogFileImportBatchContext ctx)
	{
		IsLoading = true;
		LoadingProgress = _localizationService.GetString("Import_Starting", "Starting...");

		try
		{
			for (var i = 0; i < paths.Count; i++)
			{
				var path = paths[i];
				try
				{
					await ImportSinglePathAsync(path, ctx, i + 1, paths.Count).ConfigureAwait(true);
				}
			catch (Exception ex)
			{
				var pathName = Path.GetFileName(path);
				var tpl = _localizationService.GetString(
					"Import_FileError_Format",
					"Error importing {0}: {1}");
				Snackbar.ShowError(string.Format(System.Globalization.CultureInfo.CurrentCulture, tpl, pathName, ex.Message));
			}
			}
		}
		finally
		{
			IsLoading = false;
			LoadingProgress = string.Empty;
		}
	}

	/// <summary>
	/// Parses a single path in a batch, asking for the column mapping first when requested.
	/// </summary>
	private async Task ImportSinglePathAsync(string filePath, LogFileImportBatchContext ctx, int index, int total)
	{
		var format = ctx.AskColumnMapping && IsTextFile(filePath)
			? await AskColumnMappingAsync(filePath).ConfigureAwait(true)
			: null;

		await ImportParseFlowAsync(filePath, ctx, index, total, format).ConfigureAwait(true);
	}

	/// <summary>
	/// Whether the file is a text file, whose columns can be mapped
	/// </summary>
	private static bool IsTextFile(string filePath) => Path.GetExtension(filePath).ToLowerInvariant() is ".txt" or ".log" or "";

	/// <summary>
	/// Tells the user that a file gave no entries or could not be read. A single file gets a dialog with ways on: opening the file with
	/// another app and, for a text file, mapping its columns. With several files it stays a snackbar, so that there is not a dialog per file.
	/// </summary>
	/// <returns>Whether the user chose to map the columns</returns>
	private async Task<bool> ReportImportProblemAsync(string filePath, string message, bool isError, bool canMapColumns, int total)
	{
		return await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
		{
			if (total > 1)
			{
				if (isError)
					Snackbar.ShowError(message);
				else
					Snackbar.Show(message);

				return false;
			}

			var mapColumns = _localizationService.GetString("Import_Hint_MapColumns", "Map columns...");
			var openWith = _localizationService.GetString("Import_Hint_OpenWith", "Open with...");
			var close = _localizationService.GetString("Import_Hint_Close", "Close");
			var result = MessageDialogWindow.Show(System.Windows.Application.Current.MainWindow, message, null,
				canMapColumns ? MessageBoxButton.YesNoCancel : MessageBoxButton.YesNo,
				isError ? MessageBoxImage.Error : MessageBoxImage.Warning,
				yesText: canMapColumns ? mapColumns : openWith, noText: canMapColumns ? openWith : close, cancelText: close);
			if (canMapColumns && result == MessageBoxResult.Yes)
				return true;

			if (result == (canMapColumns ? MessageBoxResult.No : MessageBoxResult.Yes))
				OpenWithAnotherApp(filePath);

			return false;
		}).Task.ConfigureAwait(false);
	}

	private void OpenWithAnotherApp(string filePath)
	{
		try
		{
			ShellFiles.ChooseApp(filePath, new System.Windows.Interop.WindowInteropHelper(System.Windows.Application.Current.MainWindow).Handle);
		}
		catch (Exception ex)
		{
			var tpl = _localizationService.GetString("Import_FileError_Format", "Error importing {0}: {1}");
			Snackbar.ShowError(string.Format(CultureInfo.CurrentCulture, tpl, Path.GetFileName(filePath), ex.Message));
		}
	}

	/// <summary>
	/// Shows the column-mapping dialog, preset with the saved or detected format.
	/// </summary>
	/// <returns>The format chosen by the user, or null when the dialog was cancelled</returns>
	private async Task<TextFileFormat?> AskColumnMappingAsync(string filePath)
	{
		var dispatcher = System.Windows.Application.Current.Dispatcher;
		TextFileFormat? format = null;
		try
		{
			format = await Task.Run(() => _fileParserService.GetTextFileFormat(filePath)).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			await dispatcher.InvokeAsync(() =>
			{
				Snackbar.ShowError(_localizationService.GetString("Import_FormatDetectError", "Error detecting file format") + $": {ex.Message}");
			}).Task.ConfigureAwait(false);
		}

		// Nothing detected: start with a tab separator and let the user pick the right one.
		format ??= new TextFileFormat { Separator = "\t" };

		var sampleLines =
			await Task.Run(() => SharedFile.ReadLines(filePath).Take(20).ToList()).ConfigureAwait(false);

		return await dispatcher.InvokeAsync(() =>
		{
			var viewModel = new ColumnMappingViewModel(format, sampleLines, filePath, _localizationService);
			var mappingWindow = new ColumnMappingWindow(viewModel);
			var mainWindow = System.Windows.Application.Current.MainWindow;

			if (mappingWindow.ShowDialog(mainWindow) != true)
				return null;

			var userFormat = mappingWindow.FinalFormat;

			if (mappingWindow.SaveForPattern && !string.IsNullOrEmpty(mappingWindow.FilePattern))
				_fileParserService.SaveTextFileFormat(mappingWindow.FilePattern, userFormat);

			return userFormat;
		}).Task.ConfigureAwait(false);
	}

	/// <summary>
	/// Parses the file and applies the result to the batch target.
	/// </summary>
	/// <param name="textFormat">Format for text files; when null the saved or detected format is used</param>
	private async Task ImportParseFlowAsync(string filePath, LogFileImportBatchContext ctx, int index, int total,
		TextFileFormat? textFormat)
	{
		var dispatcher = System.Windows.Application.Current.Dispatcher;

		var progress = new Progress<(int current, int total)>(p =>
		{
			var percentage = p.total > 0 ? p.current * 100 / p.total : 0;
			dispatcher.Invoke(() => { LoadingProgress = FormatParseProgress(filePath, index, total, p.current, p.total, percentage); });
		});

		List<LogEntry> logEvents;
		try
		{
			logEvents = await _fileParserService.ParseFileAsync(filePath, progress, textFormat).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			var error = _localizationService.GetString("Import_ParseError", "Error parsing file") + $": {ex.Message}";
			await ReportImportProblemAsync(filePath, error, isError: true, canMapColumns: false, total).ConfigureAwait(false);
			return;
		}

		if (logEvents.Count == 0)
		{
			var tpl = _localizationService.GetString("Import_NoEntries_Format", "No entries found in {0}");
			var message = string.Format(System.Globalization.CultureInfo.CurrentCulture, tpl, Path.GetFileName(filePath));
			if (await ReportImportProblemAsync(filePath, message, isError: false, IsTextFile(filePath), total).ConfigureAwait(false) &&
			    await AskColumnMappingAsync(filePath).ConfigureAwait(false) is { } format)
				await ImportParseFlowAsync(filePath, ctx, index, total, format).ConfigureAwait(false);

			return;
		}

		// The zone of a file: the one saved with its mapping, otherwise the one that was chosen last; only for times without a zone.
		string? savedZoneId = null;
		FileTail? tail = null;
		var extension = Path.GetExtension(filePath).ToLowerInvariant();
		if (extension is not (".xml" or ".json"))
		{
			var format = textFormat ?? _fileParserService.GetTextFileFormat(filePath);
			if (logEvents.Any(entry => entry.TimeStamp.Kind == DateTimeKind.Unspecified))
				savedZoneId = format?.TimeZoneId;

			try
			{
				tail = FileTail.Start(filePath, format, logEvents[^1]);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// The file went away just now: its entries are shown, and there is nothing to read again.
			}
		}

		await dispatcher.InvokeAsync(() =>
		{
			ApplyParsedLogs(logEvents, filePath, ctx, savedZoneId, tail);
			LastLogTimestamp = DateTime.Now.ToString("HH:mm:ss");
		}).Task.ConfigureAwait(false);
	}

	/// <summary>
	/// The entries of a file that is added to a tab that exists, with the times of the file read in its own zone (see
	/// <see cref="TimeZoneChoices.FitToTab"/>); when the zone is not known, the user is asked once for the whole import
	/// </summary>
	private List<LogEntry> FitToTab(List<LogEntry> logEvents, string? savedZoneId, LogTabViewModel tab, string filePath, LogFileImportBatchContext ctx,
		out string? convertedFrom)
	{
		string? from = null;
		var fitted = TimeZoneChoices.FitToTab(logEvents, savedZoneId, tab.FileTimeZone, () => ctx.ReadLikeTab ??= AskToReadLikeTab(tab.FileTimeZone, filePath),
			zone => from = zone?.Id ?? EntryTime.LocalId);
		convertedFrom = from;
		return fitted;
	}

	private bool AskToReadLikeTab(TimeZoneInfo? tabZone, string filePath)
	{
		var zone = EntryTime.Label(tabZone);
		var message = string.Format(System.Globalization.CultureInfo.CurrentCulture,
			_localizationService.GetString("TimeZone_AskText", "This tab reads times without a zone as {0}. Read the times of the file {1} as {0} too? Choose No to read them as local time."),
			zone, Path.GetFileName(filePath));
		var caption = _localizationService.GetString("TimeZone_AskTitle", "Time zone of the new file");
		return MessageDialogWindow.Show(System.Windows.Application.Current.MainWindow, message, caption, MessageBoxButton.YesNo, MessageBoxImage.Question) !=
		       MessageBoxResult.No;
	}

	private string FormatParseProgress(string filePath, int fileIndex, int fileTotal, int current, int parsedTotal,
		int percentage)
	{
		var name = Path.GetFileName(filePath);
		var tpl = _localizationService.GetString(
			"Import_ParseProgress_Format",
			"File {0}/{1} — {2}: {3} / {4} ({5}%)");
		return string.Format(System.Globalization.CultureInfo.CurrentCulture, tpl, fileIndex, fileTotal, name,
			current, parsedTotal, percentage);
	}

	/// <summary>
	/// Appends parsed rows to the tab chosen for this import batch.
	/// </summary>
	private void ApplyParsedLogs(List<LogEntry> logEvents, string filePath, LogFileImportBatchContext ctx, string? savedZoneId = null,
		FileTail? tail = null)
	{
		if (logEvents == null || logEvents.Count == 0)
			return;

		LogTabViewModel tab;
		string? convertedFrom = null;
		var newTabZone = TimeZoneChoices.ForNewFile(logEvents, savedZoneId, _lastFileTimeZone);
		switch (ctx.Mode)
		{
			case LogFileImportBatchContext.DestinationMode.ExistingTab:
				tab = ctx.ExistingTargetTab
				      ?? throw new InvalidOperationException("Existing tab target is not set.");
				logEvents = FitToTab(logEvents, savedZoneId, tab, filePath, ctx, out convertedFrom);
				break;
			case LogFileImportBatchContext.DestinationMode.SingleNewTab:
				if (ctx.SharedNewTab == null)
				{
					ctx.SharedNewTab = new LogTabViewModel
					{
						Header = ctx.SharedTabHeaderWhenSingleNewTab ?? Path.GetFileName(filePath),
						TargetName = $"FileImport_{Guid.NewGuid()}",
						MaxCount = int.MaxValue,
						FileTimeZone = newTabZone
					};
					AddTab(ctx.SharedNewTab);
					SelectedTab = ctx.SharedNewTab;
				}
				else
				{
					logEvents = FitToTab(logEvents, savedZoneId, ctx.SharedNewTab, filePath, ctx, out convertedFrom);
				}

				tab = ctx.SharedNewTab;
				break;
			default:
				tab = new LogTabViewModel
				{
					Header = Path.GetFileName(filePath),
					TargetName = $"FileImport_{Guid.NewGuid()}",
					MaxCount = int.MaxValue,
					FileTimeZone = newTabZone
				};
				AddTab(tab);
				SelectedTab = tab;
				break;
		}

		tab.AddSourceFile(filePath);
		if (tail != null)
		{
			// The setting is for tabs that get their first file; a tab that has one keeps what was chosen for it.
			if (!tab.CanReload)
				tab.AutoReload = _configService.LoadConfiguration().ReloadFilesAutomatically;

			tab.Follow(tail with { TimeZoneId = convertedFrom });
		}

		const int batchSize = 500;
		for (var i = 0; i < logEvents.Count; i += batchSize)
		{
			var batch = logEvents.Skip(i).Take(batchSize).ToList();
			foreach (var logEvent in batch)
				tab.AddLogEntry(logEvent);

			if (i + batchSize < logEvents.Count)
			{
				var progress = (i + batchSize) * 100 / logEvents.Count;
				LoadingProgress = string.Format(System.Globalization.CultureInfo.CurrentCulture,
					_localizationService.GetString("Import_ApplyProgress_Format", "Adding to view: {0}%"), progress);
			}
		}

		LastLogTimestamp = DateTime.Now.ToString("HH:mm:ss");
	}

	private void OpenSettings(string? categoryId = null)
	{
		var provider = App.ServiceProvider ?? throw new InvalidOperationException("Service provider is not initialized.");
		using var scope = provider.CreateScope();
		var settingsWindow = scope.ServiceProvider.GetRequiredService<SettingsWindow>();
		if (categoryId != null)
			settingsWindow.ShowCategory(categoryId);

		settingsWindow.ShowDialog(System.Windows.Application.Current.MainWindow);

		// Settings are saved as they change, so the window has nothing to confirm.
		if (settingsWindow.HasChanges)
		{
			LoadConfiguration();
			RefreshFilterPresets();
		}
	}

	/// <summary>
	/// Reads the saved presets again, e.g. after they were changed in the settings
	/// </summary>
	public void RefreshFilterPresets()
	{
		FilterPresets.Clear();
		foreach (var preset in _filterPresets.GetAll())
			FilterPresets.Add(preset);

		OnPropertyChanged(nameof(HasFilterPresets));
	}

	/// <summary>
	/// Asks for a name and saves the filters of the selected tab as a preset
	/// </summary>
	private void SaveFilterPreset()
	{
		if (SelectedTab == null)
			return;

		var owner = System.Windows.Application.Current.MainWindow;
		var caption = _localizationService.GetString("FilterPreset_SaveTitle", "Save filter preset");
		var name = FilterPresetService.CleanName(TextPromptWindow.Show(owner,
			_localizationService.GetString("FilterPreset_SaveMessage", "Name of the preset:"), caption));
		if (name.Length == 0)
			return;

		if (_filterPresets.Exists(name))
		{
			var question = string.Format(CultureInfo.CurrentCulture,
				_localizationService.GetString("FilterPreset_Overwrite", "A preset named “{0}” exists. Replace it?"), name);
			if (MessageDialogWindow.Show(owner, question, caption, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
				return;
		}

		_filterPresets.Save(name, SelectedTab.FilterState ?? new LogViewerFilterState());
		RefreshFilterPresets();
	}

	/// <summary>
	/// Sets the filters of the selected tab to the ones of the preset. The format of the time stamp stays, and the fields of the preset
	/// are not saved as the default of new tabs: only a choice that the user makes in a tab does that.
	/// </summary>
	private void ApplyFilterPreset(FilterPreset? preset)
	{
		if (SelectedTab is not { } tab || preset == null)
			return;

		var filters = preset.Filters.Clone();
		filters.TimeStampFormat = tab.FilterState?.TimeStampFormat;
		filters.TimeFrom = tab.FilterState?.TimeFrom;
		filters.TimeTo = tab.FilterState?.TimeTo;

		_applyingFilterPreset = true;
		try
		{
			tab.FilterState = filters;
		}
		finally
		{
			_applyingFilterPreset = false;
		}

	}

	/// <summary>
	/// Opens the changelog when the application was updated since the last start, and remembers the version that runs now.
	/// Builds that are not releases (of a branch) neither open it nor count as the version that ran last.
	/// </summary>
	public void AnnounceUpdate()
	{
		var current = UpdateService.CurrentVersion;
		if (!WhatsNew.IsReleaseVersion(current))
			return;

		var configuration = _configService.LoadConfiguration();
		var previous = WhatsNew.PreviousVersionToShow(configuration, current);
		var currentText = current.ToString();
		if (configuration.LastSeenVersion != currentText)
		{
			configuration.LastSeenVersion = currentText;
			_configService.SaveConfiguration(configuration);
		}

		if (previous != null)
			ChangelogWindow.Show(System.Windows.Application.Current.MainWindow, previous);
	}

	private void ShowAbout()
	{
		var provider = App.ServiceProvider ?? throw new InvalidOperationException("Service provider is not initialized.");
		var aboutWindow = provider.GetRequiredService<AboutWindow>();
		aboutWindow.ShowDialog(System.Windows.Application.Current.MainWindow);

		// The version may have been skipped in the dialog.
		if (NoticeUpdate != null && UpdateService.IsSkipped(NoticeUpdate, _configService.LoadConfiguration().SkippedVersion))
			HideUpdateNotice();
	}

	private void SkipUpdate()
	{
		if (NoticeUpdate == null)
			return;

		var config = _configService.LoadConfiguration();
		config.SkippedVersion = NoticeUpdate.Version.ToString();
		_configService.SaveConfiguration(config);
		HideUpdateNotice();
	}

	private void HideUpdateNotice()
	{
		NoticeUpdate = null;
		UpdateNotice = null;
		((RelayCommand)SkipUpdateCommand).RaiseCanExecuteChanged();
	}

	/// <summary>
	/// Shows a status bar notice when GitHub has a newer release. Failures are ignored; the About dialog reports them.
	/// </summary>
	private async Task CheckForUpdatesInBackgroundAsync(bool includePrereleases)
	{
		try
		{
			var update = await _updateService.CheckForUpdateAsync(includePrereleases);
			if (update != null && !UpdateService.IsSkipped(update, _configService.LoadConfiguration().SkippedVersion))
			{
				NoticeUpdate = update;
				((RelayCommand)SkipUpdateCommand).RaiseCanExecuteChanged();
				UpdateNotice = UpdateNoticeText(update);
			}
		}
		catch (Exception)
		{
			// Offline or rate limited: no notice.
		}
	}

	private string UpdateNoticeText(AvailableUpdate update) => string.Format(CultureInfo.CurrentCulture,
		_localizationService.GetString("Status_UpdateAvailable", "Update to {0} available"), update.Version);

	/// <summary>
	/// The language was set: the texts that this view model keeps are made again, the bound ones are read again
	/// </summary>
	private void OnTextsChanged(object? sender, PropertyChangedEventArgs e)
	{
		UpdateLanguageFlag();
		OnPropertyChanged(nameof(FontZoomText));
		RefreshSources();
		if (NoticeUpdate != null)
			UpdateNotice = UpdateNoticeText(NoticeUpdate);
	}

	private void ChangeLanguage(string? languageCode)
	{
		if (string.IsNullOrEmpty(languageCode))
			return;

		try
		{
			_localizationService.SetLanguage(languageCode);
		}
		catch (Exception ex)
		{
			Snackbar.ShowError(string.Format(CultureInfo.CurrentCulture,
				_localizationService.GetString("Message_LanguageChangeError", "Could not change the language: {0}"), ex.Message));
		}
	}

	/// <summary>
	/// Exports filtered log entries from the currently selected tab to a file
	/// </summary>
	private void ExportLogs(LogTabViewModel? tab)
	{
		if (tab == null)
			return;

		// Generate default filename from tab header (remove whitespaces) + timestamp
		var headerWithoutSpaces = tab.Header?.Replace(" ", string.Empty) ?? "Logs";
		var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
		var defaultFileName = $"{headerWithoutSpaces}-{timestamp}.log";

		var dialog = new SaveFileDialog
		{
			Filter = "Log Files (*.log)|*.log|All Files (*.*)|*.*",
			Title = "Export Logs",
			DefaultExt = "log",
			FileName = defaultFileName
		};

		if (dialog.ShowDialog() == true)
		{
			var filePath = dialog.FileName;
			var logViewer = FindLogViewerInTab(tab);

			if (logViewer == null)
			{
				Snackbar.ShowError(_localizationService.GetString("Message_ViewerNotFound", "The log view of the tab could not be found."));
				return;
			}

			var exportParameter = new ExportParameter
			{
				FilePath = filePath,
				Format = ExportFormat.Log
			};

			// Execute the export command on the LogViewer
			if (logViewer.ExportCommand?.CanExecute(exportParameter) == true)
			{
				logViewer.ExportCommand.Execute(exportParameter);
				Snackbar.Show(string.Format(CultureInfo.CurrentCulture,
					_localizationService.GetString("Message_Exported", "Exported to {0}"), Path.GetFileName(filePath)));
			}
			else
			{
				Snackbar.ShowError(_localizationService.GetString("Message_ExportUnavailable", "Export is not available for this tab."));
			}
		}
	}

	/// <summary>
	/// Finds the LogViewer instance in the currently selected tab's visual tree
	/// </summary>
	/// <returns>The LogViewer instance if found, null otherwise</returns>
	private Wpf.LogViewer? FindLogViewerInTab(LogTabViewModel tab)
	{
		// Get the main window to access the TabControl
		var mainWindow = System.Windows.Application.Current.MainWindow;
		if (mainWindow == null)
			return null;

		// Find the TabControl in the main window
		var tabControl = FindVisualChild<TabControl>(mainWindow);
		if (tabControl == null)
			return null;

		// The TabControl uses TabContent attached property which caches content in a Border
		// Search for Border elements that might contain the tab content
		var borders = FindVisualChildren<Border>(tabControl);
		
		foreach (var border in borders)
		{
			// Check if this border contains a ContentControl (which is used by TabContent)
			var contentControl = FindVisualChild<ContentControl>(border);
			if (contentControl != null && contentControl.DataContext == tab)
			{
				// Found the content control for the selected tab, now find LogViewer
				var logViewer = FindVisualChild<Wpf.LogViewer>(contentControl);
				if (logViewer != null)
					return logViewer;
			}
		}

		// Fallback: Search directly in TabControl for LogViewer; only the selected tab's viewer is certain to be there
		return ReferenceEquals(tab, SelectedTab) ? FindVisualChild<Wpf.LogViewer>(tabControl) : null;
	}

	/// <summary>
	/// Recursively searches the visual tree for all child elements of the specified type
	/// </summary>
	/// <typeparam name="T">The type of child elements to find</typeparam>
	/// <param name="parent">The parent element to search in</param>
	/// <returns>An enumerable collection of found child elements</returns>
	private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
	{
		if (parent == null)
			yield break;

		for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
		{
			var child = VisualTreeHelper.GetChild(parent, i);

			if (child is T result)
				yield return result;

			foreach (var childOfType in FindVisualChildren<T>(child))
			{
				yield return childOfType;
			}
		}
	}

	/// <summary>
	/// Recursively searches the visual tree for a child element of the specified type
	/// </summary>
	/// <typeparam name="T">The type of child element to find</typeparam>
	/// <param name="parent">The parent element to search in</param>
	/// <returns>The found child element, or null if not found</returns>
	private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
	{
		if (parent == null)
			return null;

		for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
		{
			var child = VisualTreeHelper.GetChild(parent, i);

			if (child is T result)
				return result;

			var childOfType = FindVisualChild<T>(child);
			if (childOfType != null)
				return childOfType;
		}

		return null;
	}

	private void UpdateLanguageFlag()
	{
		CurrentLanguageFlag = _localizationService.CurrentLanguageFlag;
	}
	
	public event PropertyChangedEventHandler? PropertyChanged;

	protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
	{
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
	}

	public void Dispose()
	{
		LogTabs.CollectionChanged -= OnLogTabsCollectionChanged;
		_udpReceiverService.SourcesChanged -= OnSourcesChanged;
		_sourcesTimer.Stop();
		_reloadTimer.Stop();
		StopListening();
		//_udpReceiverService.LogReceived -= OnLogReceived;
		//_fileParserService.LogParsed -= OnLogReceived;
		_udpReceiverService?.Dispose();
		_fileParserService?.Dispose();
		_subscriptions.Dispose();
	}
}