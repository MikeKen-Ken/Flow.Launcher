#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using CommunityToolkit.Mvvm.Input;
using Flow.Launcher.Plugin.Explorer.Helper;
using Flow.Launcher.Plugin.Explorer.Search;
using Flow.Launcher.Plugin.Explorer.Search.Everything;
using Flow.Launcher.Plugin.Explorer.Search.Everything.Exceptions;
using Flow.Launcher.Plugin.Explorer.Search.QuickAccessLinks;
using Flow.Launcher.Plugin.Explorer.Views;

namespace Flow.Launcher.Plugin.Explorer.ViewModels
{
    public partial class SettingsViewModel : BaseModel
    {
        public Settings Settings { get; set; }

        internal PluginInitContext Context { get; set; }

        public IReadOnlyList<EnumBindingModel<Settings.IndexSearchEngineOption>> IndexSearchEngines { get; set; }
        public IReadOnlyList<EnumBindingModel<Settings.ContentIndexSearchEngineOption>> ContentIndexSearchEngines { get; set; }
        public IReadOnlyList<EnumBindingModel<Settings.PathEnumerationEngineOption>> PathEnumerationEngines { get; set; }

        public SettingsViewModel(PluginInitContext context, Settings settings)
        {
            Context = context;
            Settings = settings;
            InitializeEngineSelection();
            InitializeActionKeywordModels();
        }

        public void Save()
        {
            Context.API.SaveSettingJsonStorage<Settings>();
        }

        #region Engine Selection

        private EnumBindingModel<Settings.IndexSearchEngineOption> _selectedIndexSearchEngine;
        private EnumBindingModel<Settings.ContentIndexSearchEngineOption> _selectedContentSearchEngine;
        private EnumBindingModel<Settings.PathEnumerationEngineOption> _selectedPathEnumerationEngine;

        public EnumBindingModel<Settings.IndexSearchEngineOption> SelectedIndexSearchEngine
        {
            get => _selectedIndexSearchEngine;
            set
            {
                _selectedIndexSearchEngine = value;
                Settings.IndexSearchEngine = value.Value;
                OnPropertyChanged();
            }
        }

        public EnumBindingModel<Settings.ContentIndexSearchEngineOption> SelectedContentSearchEngine
        {
            get => _selectedContentSearchEngine;
            set
            {
                _selectedContentSearchEngine = value;
                Settings.ContentSearchEngine = value.Value;
                OnPropertyChanged();
            }
        }

        public EnumBindingModel<Settings.PathEnumerationEngineOption> SelectedPathEnumerationEngine
        {
            get => _selectedPathEnumerationEngine;
            set
            {
                _selectedPathEnumerationEngine = value;
                Settings.PathEnumerationEngine = value.Value;
                OnPropertyChanged();
            }
        }

        [MemberNotNull(nameof(IndexSearchEngines),
            nameof(ContentIndexSearchEngines),
            nameof(PathEnumerationEngines),
            nameof(_selectedIndexSearchEngine),
            nameof(_selectedContentSearchEngine),
            nameof(_selectedPathEnumerationEngine))]
        private void InitializeEngineSelection()
        {
            IndexSearchEngines = EnumBindingModel<Settings.IndexSearchEngineOption>.CreateList();
            ContentIndexSearchEngines = EnumBindingModel<Settings.ContentIndexSearchEngineOption>.CreateList();
            PathEnumerationEngines = EnumBindingModel<Settings.PathEnumerationEngineOption>.CreateList();

            _selectedIndexSearchEngine = IndexSearchEngines.First(x => x.Value == Settings.IndexSearchEngine);
            _selectedContentSearchEngine = ContentIndexSearchEngines.First(x => x.Value == Settings.ContentSearchEngine);
            _selectedPathEnumerationEngine = PathEnumerationEngines.First(x => x.Value == Settings.PathEnumerationEngine);
        }

        #endregion

        #region Native Context Menu

        public bool ShowWindowsContextMenu
        {
            get => Settings.ShowInlinedWindowsContextMenu;
            set
            {
                Settings.ShowInlinedWindowsContextMenu = value;
                OnPropertyChanged();
            }
        }

        public string WindowsContextMenuIncludedItems
        {
            get => Settings.WindowsContextMenuIncludedItems;
            set
            {
                Settings.WindowsContextMenuIncludedItems = value;
                OnPropertyChanged();
            }
        }

        public string WindowsContextMenuExcludedItems
        {
            get => Settings.WindowsContextMenuExcludedItems;
            set
            {
                Settings.WindowsContextMenuExcludedItems = value;
                OnPropertyChanged();
            }
        }

        #endregion

        #region Preview Panel

        public bool ShowFileSizeInPreviewPanel
        {
            get => Settings.ShowFileSizeInPreviewPanel;
            set
            {
                Settings.ShowFileSizeInPreviewPanel = value;
                OnPropertyChanged();
            }
        }

        public bool ShowCreatedDateInPreviewPanel
        {
            get => Settings.ShowCreatedDateInPreviewPanel;
            set
            {
                Settings.ShowCreatedDateInPreviewPanel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowPreviewPanelDateTimeChoices));
                OnPropertyChanged(nameof(PreviewPanelDateTimeChoicesVisibility));
            }
        }

        public bool ShowModifiedDateInPreviewPanel
        {
            get => Settings.ShowModifiedDateInPreviewPanel;
            set
            {
                Settings.ShowModifiedDateInPreviewPanel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowPreviewPanelDateTimeChoices));
                OnPropertyChanged(nameof(PreviewPanelDateTimeChoicesVisibility));
            }
        }

        public bool ShowFileAgeInPreviewPanel
        {
            get => Settings.ShowFileAgeInPreviewPanel;
            set
            {
                Settings.ShowFileAgeInPreviewPanel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowPreviewPanelDateTimeChoices));
                OnPropertyChanged(nameof(PreviewPanelDateTimeChoicesVisibility));
            }
        }

        public string PreviewPanelDateFormat
        {
            get => Settings.PreviewPanelDateFormat;
            set
            {
                Settings.PreviewPanelDateFormat = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PreviewPanelDateFormatDemo));
            }
        }

        public string PreviewPanelTimeFormat
        {
            get => Settings.PreviewPanelTimeFormat;
            set
            {
                Settings.PreviewPanelTimeFormat = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PreviewPanelTimeFormatDemo));
            }
        }

        public string PreviewPanelDateFormatDemo => DateTime.Now.ToString(PreviewPanelDateFormat, CultureInfo.CurrentCulture);
        public string PreviewPanelTimeFormatDemo => DateTime.Now.ToString(PreviewPanelTimeFormat, CultureInfo.CurrentCulture);

        public bool ShowPreviewPanelDateTimeChoices => ShowCreatedDateInPreviewPanel || ShowModifiedDateInPreviewPanel;

        public Visibility PreviewPanelDateTimeChoicesVisibility => ShowCreatedDateInPreviewPanel || ShowModifiedDateInPreviewPanel ? Visibility.Visible : Visibility.Collapsed;


        public List<string> TimeFormatList { get; } = new()
        {
            "h:mm",
            "hh:mm",
            "H:mm",
            "HH:mm",
            "tt h:mm",
            "tt hh:mm",
            "h:mm tt",
            "hh:mm tt",
            "hh:mm:ss tt",
            "HH:mm:ss"
        };


        public List<string> DateFormatList { get; } = new()
        {
            "dd/MM/yyyy",
            "dd/MM/yyyy ddd",
            "dd/MM/yyyy, dddd",
            "dd-MM-yyyy",
            "dd-MM-yyyy ddd",
            "dd-MM-yyyy, dddd",
            "dd.MM.yyyy",
            "dd.MM.yyyy ddd",
            "dd.MM.yyyy, dddd",
            "MM/dd/yyyy",
            "MM/dd/yyyy ddd",
            "MM/dd/yyyy, dddd",
            "yyyy-MM-dd",
            "yyyy-MM-dd ddd",
            "yyyy-MM-dd, dddd",
            "dd/MMM/yyyy",
            "dd/MMM/yyyy ddd",
            "dd/MMM/yyyy, dddd",
            "dd-MMM-yyyy",
            "dd-MMM-yyyy ddd",
            "dd-MMM-yyyy, dddd",
            "dd.MMM.yyyy",
            "dd.MMM.yyyy ddd",
            "dd.MMM.yyyy, dddd",
            "MMM/dd/yyyy",
            "MMM/dd/yyyy ddd",
            "MMM/dd/yyyy, dddd",
            "yyyy-MMM-dd",
            "yyyy-MMM-dd ddd",
            "yyyy-MMM-dd, dddd",
        };

        #endregion

        #region ActionKeyword

        [MemberNotNull(nameof(ActionKeywordsModels))]
        private void InitializeActionKeywordModels()
        {
            ActionKeywordsModels = new List<ActionKeywordModel>
            {
                new(Settings.ActionKeyword.SearchActionKeyword,
                    "plugin_explorer_actionkeywordview_search"),
                new(Settings.ActionKeyword.FileContentSearchActionKeyword,
                    "plugin_explorer_actionkeywordview_filecontentsearch"),
                new(Settings.ActionKeyword.PathSearchActionKeyword,
                    "plugin_explorer_actionkeywordview_pathsearch"),
                new(Settings.ActionKeyword.IndexSearchActionKeyword,
                    "plugin_explorer_actionkeywordview_indexsearch"),
                new(Settings.ActionKeyword.QuickAccessActionKeyword,
                    "plugin_explorer_actionkeywordview_quickaccess"),
                new(Settings.ActionKeyword.FolderSearchActionKeyword,
                    "plugin_explorer_actionkeywordview_foldersearch"),
                new(Settings.ActionKeyword.FileSearchActionKeyword,
                    "plugin_explorer_actionkeywordview_filesearch")
            };
        }

        public IReadOnlyList<ActionKeywordModel> ActionKeywordsModels { get; set; }

        public ActionKeywordModel? SelectedActionKeyword { get; set; }

        [RelayCommand]
        private void EditActionKeyword(object obj)
        {
            if (SelectedActionKeyword is not { } actionKeyword)
            {
                ShowUnselectedMessage();
                return;
            }

            var actionKeywordWindow = new ActionKeywordSetting(actionKeyword);

            if (!(actionKeywordWindow.ShowDialog() ?? false))
            {
                return;
            }

            switch (actionKeyword.Enabled, actionKeywordWindow.KeywordEnabled)
            {
                case (true, false):
                    Context.API.RemoveActionKeyword(Context.CurrentPluginMetadata.ID, actionKeyword.Keyword);
                    break;
                case (true, true):
                    // same keyword will have dialog result false
                    Context.API.RemoveActionKeyword(Context.CurrentPluginMetadata.ID, actionKeyword.Keyword);
                    Context.API.AddActionKeyword(Context.CurrentPluginMetadata.ID, actionKeywordWindow.ActionKeyword);
                    break;
                case (false, true):
                    Context.API.AddActionKeyword(Context.CurrentPluginMetadata.ID, actionKeywordWindow.ActionKeyword);
                    break;
                case (false, false):
                    // Keyword was disabled and remains disabled, but the keyword text was changed.
                    // No action keyword registration changes needed; the model will be updated below.
                    break;
            }

            (actionKeyword.Keyword, actionKeyword.Enabled) = (actionKeywordWindow.ActionKeyword, actionKeywordWindow.KeywordEnabled);

        }

        #endregion

        #region AccessLinks

        public AccessLink? SelectedQuickAccessLink { get; set; }
        public AccessLink? SelectedIndexSearchExcludedPath { get; set; }

        public void AppendLink(string containerName, AccessLink link)
        {
            var container = containerName switch
            {
                "QuickAccessLink" => Settings.QuickAccessLinks,
                "IndexSearchExcludedPaths" => Settings.IndexSearchExcludedSubdirectoryPaths,
                _ => throw new ArgumentException($"Unknown container name: {containerName}")
            };
            container.Add(link);
        }

        [RelayCommand]
        private void EditIndexSearchExcludePaths()
        {
            var selectedLink = SelectedIndexSearchExcludedPath;
            var collection = Settings.IndexSearchExcludedSubdirectoryPaths;

            if (selectedLink is null)
            {
                ShowUnselectedMessage();
                return;
            }

            var path = PromptUserSelectPath(selectedLink.Type,
                selectedLink.Type == ResultType.Folder
                    ? selectedLink.Path
                    : Path.GetDirectoryName(selectedLink.Path));

            if (path is null)
                return;

            collection.Remove(selectedLink);
            collection.Add(new AccessLink
            {
                Path = path, Type = selectedLink.Type, Name = path.GetPathName()
            });
            Save();
        }

        [RelayCommand]
        private void AddIndexSearchExcludePaths()
        {
            var container = Settings.IndexSearchExcludedSubdirectoryPaths;

            if (container is null) return;
            
            var folderBrowserDialog = new FolderBrowserDialog();

            if (folderBrowserDialog.ShowDialog() != DialogResult.OK)
                return;

            var newAccessLink = new AccessLink
            {
                Name = folderBrowserDialog.SelectedPath.GetPathName(),
                Path = folderBrowserDialog.SelectedPath
            };

            container.Add(newAccessLink);
            Save();
        }

        [RelayCommand]
        private void EditQuickAccessLink()
        {
            var selectedLink = SelectedQuickAccessLink;
            var collection = Settings.QuickAccessLinks;

            if (selectedLink is null)
            {
                ShowUnselectedMessage();
                return;
            }

            var quickAccessLinkSettings = new QuickAccessLinkSettings(collection, SelectedQuickAccessLink);
            if (quickAccessLinkSettings.ShowDialog() == true)
            {
                Save();
            }
        }
        
        [RelayCommand]
        private void AddQuickAccessLink()
        {
            var quickAccessLinkSettings = new QuickAccessLinkSettings(Settings.QuickAccessLinks);
            if (quickAccessLinkSettings.ShowDialog() == true)
            {
                Save();
            }
        }

        [RelayCommand]
        private void RemoveLink(object commandParameter)
        {
            if (commandParameter is not string container) return;

            switch (container)
            {
                case "QuickAccessLink":
                    if (SelectedQuickAccessLink == null) return;
                    if (Context.API.ShowMsgBox(
                            Localize.plugin_explorer_delete_quick_access_link(),
                            Localize.plugin_explorer_delete(),
                            MessageBoxButton.OKCancel,
                            MessageBoxImage.Warning)
                        == MessageBoxResult.Cancel)
                        return;
                    Settings.QuickAccessLinks.Remove(SelectedQuickAccessLink);
                    break;
                case "IndexSearchExcludedPaths":
                    if (SelectedIndexSearchExcludedPath == null) return;
                    if (Context.API.ShowMsgBox(
                            Localize.plugin_explorer_delete_index_search_excluded_path(),
                            Localize.plugin_explorer_delete(),
                            MessageBoxButton.OKCancel,
                            MessageBoxImage.Warning)
                        == MessageBoxResult.Cancel)
                        return;
                    Settings.IndexSearchExcludedSubdirectoryPaths.Remove(SelectedIndexSearchExcludedPath);
                    break;
            }
            Save();
        }
        
        private void ShowUnselectedMessage()
        {
            var warning = Localize.plugin_explorer_make_selection_warning();
            Context.API.ShowMsgBox(warning);
        }

        #endregion

        private static string? PromptUserSelectPath(ResultType type, string? initialDirectory = null)
        {
            string? path = null;

            if (type is ResultType.Folder)
            {
                var folderBrowserDialog = new FolderBrowserDialog();

                if (initialDirectory is not null)
                    folderBrowserDialog.InitialDirectory = initialDirectory;

                if (folderBrowserDialog.ShowDialog() != DialogResult.OK)
                    return path;

                path = folderBrowserDialog.SelectedPath;
            }
            else if (type is ResultType.File)
            {
                var openFileDialog = new OpenFileDialog();
                if (initialDirectory is not null)
                    openFileDialog.InitialDirectory = initialDirectory;

                if (openFileDialog.ShowDialog() != DialogResult.OK)
                    return path;

                path = openFileDialog.FileName;
            }
            return path;
        }

        internal static void OpenWindowsIndexingOptions()
        {
            var psi = new ProcessStartInfo
            {
                FileName = "control.exe",
                UseShellExecute = true,
                Arguments = Constants.WindowsIndexingOptions
            };

            _ = Task.Run(() =>
            {
                try
                {
                    using var _ = Process.Start(psi);
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    // ERROR_CANCELLED: the user dismissed the UAC prompt.
                }
                catch (Exception ex)
                {
                    Main.Context?.API?.LogError(nameof(SettingsViewModel), $"Failed to open Windows Indexing Options: {ex}");
                }
            });
        }

        [RelayCommand]
        private void OpenFileEditorPath()
        {
            var path = PromptUserSelectPath(ResultType.File, Settings.EditorPath != null ? Path.GetDirectoryName(Settings.EditorPath) : null);
            if (path is null)
                return;

            FileEditorPath = path;
        }

        [RelayCommand]
        private void OpenFolderEditorPath()
        {
            var path = PromptUserSelectPath(ResultType.File, Settings.FolderEditorPath != null ? Path.GetDirectoryName(Settings.FolderEditorPath) : null);
            if (path is null)
                return;

            FolderEditorPath = path;
        }

        [RelayCommand]
        private void OpenShellPath()
        {
            var path = PromptUserSelectPath(ResultType.File, Settings.ShellPath != null ? Path.GetDirectoryName(Settings.ShellPath) : null);
            if (path is null)
                return;

            ShellPath = path;
        }

        public string FileEditorPath
        {
            get => Settings.EditorPath;
            set
            {
                Settings.EditorPath = value;
                OnPropertyChanged();
            }
        }

        public string FolderEditorPath
        {
            get => Settings.FolderEditorPath;
            set
            {
                Settings.FolderEditorPath = value;
                OnPropertyChanged();
            }
        }

        public string ShellPath
        {
            get => Settings.ShellPath;
            set
            {
                Settings.ShellPath = value;
                OnPropertyChanged();
            }
        }

        public string ExcludedFileTypes
        {
            get => Settings.ExcludedFileTypes;
            set
            {
                // remove spaces and dots from the string before saving
                string sanitized = string.IsNullOrEmpty(value) ? "" : value.Replace(" ", "").Replace(".", "");
                Settings.ExcludedFileTypes = sanitized;
                OnPropertyChanged();
            }
        }

        public int MaxResultLowerLimit { get; } = 1;
        public int MaxResultUpperLimit { get; } = 100000;

        public int MaxResult
        {
            get => Settings.MaxResult;
            set
            {
                Settings.MaxResult = Math.Clamp(value, MaxResultLowerLimit, MaxResultUpperLimit);
                OnPropertyChanged();
            }
        }

        #region Everything FastSortWarning

        private Visibility _fastSortWarningVisibility = Visibility.Collapsed;
        private string _sortOptionWarningMessage = string.Empty;
        private int _fastSortRefreshStarted;
        private int _fastSortRefreshVersion;

        private string _everythingVersionDisplay = string.Empty;
        private int _versionRefreshStarted;
        private int _versionRefreshVersion;
        private readonly SemaphoreSlim _reloadApiLock = new(1, 1);
        private int _reloadApiVersion;

        public List<EverythingSortOptionLocalized> AllEverythingSortOptions { get; } = EverythingSortOptionLocalized.GetValues();

        public EverythingSortOption SelectedEverythingSortOption
        {
            get => Settings.SortOption;
            set
            {
                if (value == Settings.SortOption)
                    return;
                Settings.SortOption = value;
                OnPropertyChanged();
                RefreshFastSortWarning();
            }
        }

        public Visibility FastSortWarningVisibility
        {
            get
            {
                EnsureFastSortWarningRefreshStarted();
                return _fastSortWarningVisibility;
            }
        }

        public string SortOptionWarningMessage
        {
            get
            {
                EnsureFastSortWarningRefreshStarted();
                return _sortOptionWarningMessage;
            }
        }

        public string EverythingInstalledPath
        {
            get => Settings.EverythingInstalledPath;
            set
            {
                Settings.EverythingInstalledPath = value;
                OnPropertyChanged();
                RefreshEverythingVersion();
            }
        }

        public bool EnableEverything15Support
        {
            get => Settings.EnableEverything15Support;
            set
            {
                if (Settings.EnableEverything15Support == value)
                    return;

                Settings.EnableEverything15Support = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Everything15RestartRequired));
                ScheduleReloadApiAndRefresh();
            }
        }

        public bool Everything15RestartRequired => false;

        public string Everything15InstanceName
        {
            get => Settings.Everything15InstanceName;
            set
            {
                var instanceName = value?.Trim() ?? string.Empty;

                if (Settings.Everything15InstanceName == instanceName)
                    return;

                Settings.Everything15InstanceName = instanceName;
                OnPropertyChanged();

                if (EnableEverything15Support)
                {
                    OnPropertyChanged(nameof(Everything15RestartRequired));
                    ScheduleReloadApiAndRefresh(debounce: true);
                }
            }
        }

        private void ScheduleReloadApiAndRefresh(bool debounce = false)
        {
            var version = Interlocked.Increment(ref _reloadApiVersion);
            _ = Task.Run(async () =>
            {
                if (debounce)
                {
                    await Task.Delay(150).ConfigureAwait(false);
                    if (Volatile.Read(ref _reloadApiVersion) != version)
                        return;
                }

                await _reloadApiLock.WaitAsync().ConfigureAwait(false);
                var executed = false;
                try
                {
                    if (Volatile.Read(ref _reloadApiVersion) != version)
                        return;

                    Settings.EverythingManagerInstance.ReloadApi();
                    executed = true;
                }
                catch (Exception ex)
                {
                    try
                    {
                        Context?.API?.LogException(nameof(SettingsViewModel), "Failed to reload Everything API", ex);
                    }
                    catch
                    {
                        // Ignore logging errors in background reload tasks.
                    }
                }
                finally
                {
                    _reloadApiLock.Release();
                }

                if (executed && Volatile.Read(ref _reloadApiVersion) == version)
                {
                    RefreshFastSortWarning();
                }
            });
        }

        public string EverythingVersionDisplay
        {
            get
            {
                if (Interlocked.CompareExchange(ref _versionRefreshStarted, 1, 0) == 0)
                {
                    RefreshEverythingVersion();
                }

                return _everythingVersionDisplay;
            }
        }

        private void EnsureFastSortWarningRefreshStarted()
        {
            if (Interlocked.CompareExchange(ref _fastSortRefreshStarted, 1, 0) == 0)
            {
                RefreshFastSortWarning();
            }
        }

        private void RefreshFastSortWarning()
        {
            Interlocked.Exchange(ref _fastSortRefreshStarted, 1);
            var version = Interlocked.Increment(ref _fastSortRefreshVersion);
            var sortOption = Settings.SortOption;
            var enable15 = Settings.EnableEverything15Support;

            _ = Task.Run(() =>
            {
                Visibility visibility;
                string message;
                try
                {
                    var isFastSort = Settings.EverythingManagerInstance.IsFastSortOption(sortOption);
                    visibility = isFastSort ? Visibility.Collapsed : Visibility.Visible;
                    message = isFastSort
                        ? string.Empty
                        : Localize.flowlauncher_plugin_everything_nonfastsort_warning();
                }
                catch (IPCErrorException)
                {
                    // this error occurs if the Everything service is not running, in this instance show the warning and
                    // update the message to let user know in the settings panel.
                    visibility = Visibility.Visible;
                    message = enable15
                        ? Localize.flowlauncher_plugin_everything_15_sort_warning()
                        : Localize.flowlauncher_plugin_everything_is_not_running();
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    visibility = Visibility.Collapsed;
                    message = Localize.flowlauncher_plugin_everything_sdk_issue();
                }
                catch (Exception)
                {
                    visibility = Visibility.Collapsed;
                    message = string.Empty;
                }

                if (Volatile.Read(ref _fastSortRefreshVersion) != version)
                    return;

                var visibilityChanged = _fastSortWarningVisibility != visibility;
                var messageChanged = !string.Equals(_sortOptionWarningMessage, message, StringComparison.Ordinal);

                _fastSortWarningVisibility = visibility;
                _sortOptionWarningMessage = message;

                if (visibilityChanged)
                    RaisePropertyChangedOnUi(nameof(FastSortWarningVisibility));
                if (messageChanged)
                    RaisePropertyChangedOnUi(nameof(SortOptionWarningMessage));
            });
        }

        private void RefreshEverythingVersion()
        {
            Interlocked.Exchange(ref _versionRefreshStarted, 1);
            var version = Interlocked.Increment(ref _versionRefreshVersion);

            _ = Task.Run(() =>
            {
                string display;
                try
                {
                    var path = Settings.EverythingUpdateServiceInstance.GetInstalledBinaryPath();
                    var installedVersion = EverythingUpdateService.GetInstalledVersion(path);
                    display = string.IsNullOrEmpty(installedVersion)
                        ? Localize.flowlauncher_plugin_everything_not_found()
                        : installedVersion;
                }
                catch (Exception)
                {
                    display = Localize.flowlauncher_plugin_everything_not_found();
                }

                if (Volatile.Read(ref _versionRefreshVersion) != version)
                    return;

                if (!string.Equals(_everythingVersionDisplay, display, StringComparison.Ordinal))
                {
                    _everythingVersionDisplay = display;
                    RaisePropertyChangedOnUi(nameof(EverythingVersionDisplay));
                }
            });
        }

        private void RaisePropertyChangedOnUi(string propertyName)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    _ = dispatcher.BeginInvoke(() => OnPropertyChanged(propertyName));
                }
                return;
            }

            OnPropertyChanged(propertyName);
        }

        private string _everythingUpdateStatusMessage = string.Empty;

        public string EverythingUpdateStatusMessage
        {
            get => _everythingUpdateStatusMessage;
            set
            {
                if (_everythingUpdateStatusMessage == value) return;
                _everythingUpdateStatusMessage = value;
                OnPropertyChanged();
            }
        }

        private bool _isEverythingUpdateBusy;

        public bool IsEverythingUpdateBusy
        {
            get => _isEverythingUpdateBusy;
            set
            {
                if (_isEverythingUpdateBusy == value) return;
                _isEverythingUpdateBusy = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsEverythingUpdateIdle));
            }
        }

        public bool IsEverythingUpdateIdle => !IsEverythingUpdateBusy;

        public bool AutoCheckEverythingUpdates
        {
            get => Settings.AutoCheckEverythingUpdates;
            set
            {
                if (Settings.AutoCheckEverythingUpdates == value) return;
                Settings.AutoCheckEverythingUpdates = value;
                OnPropertyChanged();
            }
        }

        public bool AutoUpgradeEverything
        {
            get => Settings.AutoUpgradeEverything;
            set
            {
                if (Settings.AutoUpgradeEverything == value) return;
                Settings.AutoUpgradeEverything = value;
                OnPropertyChanged();
            }
        }

        public IReadOnlyList<int> EverythingUpdateIntervalOptions { get; } = [6, 12, 24, 72, 168];

        public int EverythingUpdateCheckIntervalHours
        {
            get => Settings.EverythingUpdateCheckIntervalHours;
            set
            {
                var clamped = Math.Clamp(value, 1, 720);
                if (Settings.EverythingUpdateCheckIntervalHours == clamped) return;
                Settings.EverythingUpdateCheckIntervalHours = clamped;
                OnPropertyChanged();
            }
        }

        [RelayCommand]
        private async Task CheckEverythingUpdateAsync()
        {
            if (IsEverythingUpdateBusy) return;
            IsEverythingUpdateBusy = true;
            EverythingUpdateStatusMessage = Localize.flowlauncher_plugin_everything_checking_updates();
            try
            {
                var result = await Settings.EverythingUpdateServiceInstance.CheckForUpdateAsync();
                RefreshEverythingVersion();
                if (!result.IsSuccess)
                {
                    EverythingUpdateStatusMessage = result.ErrorMessage;
                }
                else if (result.IsUpdateAvailable)
                {
                    EverythingUpdateStatusMessage = Localize.flowlauncher_plugin_everything_update_available(result.AvailableVersion);
                }
                else
                {
                    EverythingUpdateStatusMessage = Localize.flowlauncher_plugin_everything_up_to_date(result.InstalledVersion);
                }
            }
            finally
            {
                IsEverythingUpdateBusy = false;
            }
        }

        [RelayCommand]
        private async Task UpgradeEverythingAsync()
        {
            if (IsEverythingUpdateBusy) return;
            IsEverythingUpdateBusy = true;
            EverythingUpdateStatusMessage = Localize.flowlauncher_plugin_everything_upgrading();
            try
            {
                var result = await Settings.EverythingUpdateServiceInstance.UpgradeAsync();
                OnPropertyChanged(nameof(EverythingInstalledPath));
                OnPropertyChanged(nameof(EnableEverything15Support));
                RefreshEverythingVersion();
                RefreshFastSortWarning();

                EverythingUpdateStatusMessage = result.Success
                    ? Localize.flowlauncher_plugin_everything_upgrade_success(result.InstalledVersion)
                    : result.ErrorMessage;
            }
            finally
            {
                IsEverythingUpdateBusy = false;
            }
        }

        #endregion
    }
}
