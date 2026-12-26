using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Flow.Launcher.Plugin.Explorer.Search;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Flow.Launcher.Plugin.Explorer.Views;

#nullable enable

internal sealed record ExplorerPreviewMetadata(Settings Settings, string FilePath, ResultType Type);

internal sealed class ExplorerPreviewDescriptor : IHostedPreviewDescriptor
{
    internal ExplorerPreviewMetadata Metadata { get; }

    public ExplorerPreviewDescriptor(Settings settings, string filePath, ResultType type)
    {
        Metadata = new ExplorerPreviewMetadata(settings, filePath, type);
    }

    public UserControl BindHostedPreview() => PreviewPanel.AcquireHostAndBind(Metadata);

    public void UnbindHostedPreview(UserControl control)
    {
        if (control is PreviewPanel panel)
        {
            panel.Unbind();
        }
    }
}

[INotifyPropertyChanged]
public partial class PreviewPanel : UserControl
{
    private static readonly string ClassName = nameof(PreviewPanel);

    [ThreadStatic]
    private static PreviewPanel? _hostPanel;

    private ExplorerPreviewMetadata? _boundMetadata;

    public string FilePath { get; private set; } = string.Empty;
    public string FileName { get; private set; } = string.Empty;

    [ObservableProperty]
    private string _fileSize = Localize.plugin_explorer_plugin_tooltip_more_info_unknown();

    [ObservableProperty]
    private string _createdAt = "";

    [ObservableProperty]
    private string _lastModifiedAt = "";

    [ObservableProperty]
    private ImageSource? _previewImage;

    private CancellationTokenSource? _cts;
    private ResultType _type;
    private bool _needsReload;
    private Settings Settings { get; set; }

    public Visibility FileSizeVisibility => Settings.ShowFileSizeInPreviewPanel
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility CreatedAtVisibility => Settings.ShowCreatedDateInPreviewPanel
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility LastModifiedAtVisibility => Settings.ShowModifiedDateInPreviewPanel
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility FileInfoVisibility =>
        Settings.ShowFileSizeInPreviewPanel ||
        Settings.ShowCreatedDateInPreviewPanel ||
        Settings.ShowModifiedDateInPreviewPanel
        ? Visibility.Visible
        : Visibility.Collapsed;

    private PreviewPanel(Settings settings)
    {
        Settings = settings;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public PreviewPanel(Settings settings, string filePath, ResultType type)
        : this(settings)
    {
        Bind(new ExplorerPreviewMetadata(settings, filePath, type));
    }

    internal static PreviewPanel AcquireHostAndBind(ExplorerPreviewMetadata metadata)
    {
        var host = _hostPanel;
        if (host is null
            || !host.Dispatcher.CheckAccess()
            || host.Dispatcher.HasShutdownStarted
            || host.Dispatcher.HasShutdownFinished)
        {
            host = new PreviewPanel(metadata.Settings);
            _hostPanel = host;
        }

        host.Bind(metadata);
        return host;
    }

    internal static void ResetHostForTests()
    {
        _hostPanel?.Unbind();
        _hostPanel = null;
    }

    internal void Bind(ExplorerPreviewMetadata metadata)
    {
        _boundMetadata = metadata;
        Settings = metadata.Settings;
        _type = metadata.Type;
        FilePath = metadata.FilePath;
        FileName = Path.GetFileName(metadata.FilePath);
        _needsReload = false;

        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(FileSizeVisibility));
        OnPropertyChanged(nameof(CreatedAtVisibility));
        OnPropertyChanged(nameof(LastModifiedAtVisibility));
        OnPropertyChanged(nameof(FileInfoVisibility));

        StartLoading(resetMetadata: true);
    }

    internal void Unbind()
    {
        DisposeCts();
        PreviewImage = null;
        _needsReload = true;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_needsReload || _boundMetadata is null)
            return;

        _needsReload = false;
        StartLoading(resetMetadata: false);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Unbind();
    }

    private void StartLoading(bool resetMetadata)
    {
        DisposeCts();
        if (resetMetadata)
        {
            FileSize = Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
            CreatedAt = string.Empty;
            LastModifiedAt = string.Empty;
            PreviewImage = null;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        // Snapshot mutable state before dispatching background work to avoid cross-thread races.
        var settings = Settings;
        var filePath = FilePath;
        var type = _type;
        var showFileSize = settings.ShowFileSizeInPreviewPanel;
        var showCreated = settings.ShowCreatedDateInPreviewPanel;
        var showModified = settings.ShowModifiedDateInPreviewPanel;
        var dateFormat = settings.PreviewPanelDateFormat;
        var timeFormat = settings.PreviewPanelTimeFormat;
        var showAge = settings.ShowFileAgeInPreviewPanel;

        _ = LoadMetadataAsync(settings, filePath, type, showFileSize, showCreated, showModified, dateFormat, timeFormat, showAge, token);
        _ = LoadImageAsync(filePath, token);
    }

    private void DisposeCts()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed
        }
        finally
        {
            cts.Dispose();
        }
    }

    private Task RunOnDispatcherAsync(Action action, CancellationToken token)
    {
        if (Dispatcher.CheckAccess())
        {
            if (!token.IsCancellationRequested)
                action();
            return Task.CompletedTask;
        }

        return Dispatcher.InvokeAsync(() =>
        {
            if (!token.IsCancellationRequested)
                action();
        }, DispatcherPriority.Normal).Task;
    }

    private async Task LoadMetadataAsync(
        Settings settings,
        string filePath,
        ResultType type,
        bool showFileSize,
        bool showCreated,
        bool showModified,
        string dateFormat,
        string timeFormat,
        bool showAge,
        CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested)
                return;

            string? fileSize = null;
            string? createdAt = null;
            string? lastModifiedAt = null;

            await Task.Run(() =>
            {
                if (token.IsCancellationRequested)
                    return;

                if (showFileSize)
                {
                    fileSize = type == ResultType.File
                        ? GetFileSize(filePath)
                        : GetFastFolderSize(settings, filePath);
                }

                if (token.IsCancellationRequested)
                    return;

                if (showCreated)
                {
                    createdAt = type == ResultType.File
                        ? GetFileCreatedAt(filePath, dateFormat, timeFormat, showAge)
                        : GetFolderCreatedAt(filePath, dateFormat, timeFormat, showAge);
                }

                if (token.IsCancellationRequested)
                    return;

                if (showModified)
                {
                    lastModifiedAt = type == ResultType.File
                        ? GetFileLastModifiedAt(filePath, dateFormat, timeFormat, showAge)
                        : GetFolderLastModifiedAt(filePath, dateFormat, timeFormat, showAge);
                }
            }, token).ConfigureAwait(false);

            if (token.IsCancellationRequested)
                return;

            await RunOnDispatcherAsync(() =>
            {
                if (fileSize is not null)
                    FileSize = fileSize;
                if (createdAt is not null)
                    CreatedAt = createdAt;
                if (lastModifiedAt is not null)
                    LastModifiedAt = lastModifiedAt;
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation when panel unloads
        }
        catch (Exception e)
        {
            Main.Context.API.LogException(ClassName, $"Failed to load metadata for {filePath}", e);
        }
    }

    private async Task LoadImageAsync(string filePath, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested)
                return;

            var image = await Main.Context.API.LoadImageAsync(filePath, true).ConfigureAwait(false);
            if (token.IsCancellationRequested || image is null)
                return;

            await RunOnDispatcherAsync(() => PreviewImage = image, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation when panel unloads
        }
        catch (Exception e)
        {
            Main.Context.API.LogDebug(ClassName, $"Failed to load preview image for {filePath}: {e.Message}");
        }
    }

    internal static string GetFastFolderSize(Settings settings, string folderPath)
    {
        if (settings.EverythingManagerInstance.TryGetFolderSize(folderPath, out var indexedBytes))
        {
            return ResultManager.ToReadableSize((long)Math.Min(indexedBytes, long.MaxValue), 2);
        }

        return GetTopLevelFolderItemCount(folderPath);
    }

    internal static string GetTopLevelFolderItemCount(string folderPath)
    {
        try
        {
            const int maxScan = 1001;
            var count = Directory.EnumerateFileSystemEntries(folderPath).Take(maxScan).Count();
            return count >= maxScan
                ? Localize.plugin_explorer_folder_item_count_more(maxScan - 1)
                : Localize.plugin_explorer_folder_item_count(count);
        }
        catch (FileNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"Folder not found: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (DirectoryNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"Folder not found: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (UnauthorizedAccessException)
        {
            Main.Context.API.LogDebug(ClassName, $"Access denied to folder: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (Exception e)
        {
            Main.Context.API.LogException(ClassName, $"Failed to count items in folder {folderPath}", e);
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
    }

    public static string GetFileSize(string filePath)
    {
        try
        {
            var fileInfo = new FileInfo(filePath);
            return ResultManager.ToReadableSize(fileInfo.Length, 2);
        }
        catch (FileNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"File not found: {filePath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (DirectoryNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"File not found: {filePath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (UnauthorizedAccessException)
        {
            Main.Context.API.LogDebug(ClassName, $"Access denied to file: {filePath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (Exception e)
        {
            Main.Context.API.LogException(ClassName, $"Failed to get file size for {filePath}", e);
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
    }

    internal static string FormatTimestamp(DateTime date, string previewPanelDateFormat, string previewPanelTimeFormat, bool showFileAgeInPreviewPanel)
    {
        var formattedDate = date.ToString(
            $"{previewPanelDateFormat} {previewPanelTimeFormat}",
            CultureInfo.CurrentCulture
        );

        return showFileAgeInPreviewPanel
            ? $"{GetFileAge(date)} - {formattedDate}"
            : formattedDate;
    }

    public static string GetFileCreatedAt(string filePath, string previewPanelDateFormat, string previewPanelTimeFormat, bool showFileAgeInPreviewPanel)
    {
        try
        {
            var createdDate = File.GetCreationTime(filePath);
            return FormatTimestamp(createdDate, previewPanelDateFormat, previewPanelTimeFormat, showFileAgeInPreviewPanel);
        }
        catch (FileNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"File not found: {filePath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (DirectoryNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"File not found: {filePath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (UnauthorizedAccessException)
        {
            Main.Context.API.LogDebug(ClassName, $"Access denied to file: {filePath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (Exception e)
        {
            Main.Context.API.LogException(ClassName, $"Failed to get file created date for {filePath}", e);
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
    }

    public static string GetFileLastModifiedAt(string filePath, string previewPanelDateFormat, string previewPanelTimeFormat, bool showFileAgeInPreviewPanel)
    {
        try
        {
            var lastModifiedDate = File.GetLastWriteTime(filePath);
            return FormatTimestamp(lastModifiedDate, previewPanelDateFormat, previewPanelTimeFormat, showFileAgeInPreviewPanel);
        }
        catch (FileNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"File not found: {filePath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (DirectoryNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"File not found: {filePath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (UnauthorizedAccessException)
        {
            Main.Context.API.LogDebug(ClassName, $"Access denied to file: {filePath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (Exception e)
        {
            Main.Context.API.LogException(ClassName, $"Failed to get file modified date for {filePath}", e);
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
    }

    public static string GetFolderSize(string folderPath)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        try
        {
            // Use parallel enumeration for better performance
            var directoryInfo = new DirectoryInfo(folderPath);
            var enumerationOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            long size = directoryInfo.EnumerateFiles("*", enumerationOptions)
                .AsParallel()
                .WithCancellation(timeoutCts.Token)
                .Sum(file => file.Length);

            return ResultManager.ToReadableSize(size, 2);
        }
        catch (FileNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"Folder not found: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (DirectoryNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"Folder not found: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (UnauthorizedAccessException)
        {
            Main.Context.API.LogDebug(ClassName, $"Access denied to folder: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (OperationCanceledException)
        {
            Main.Context.API.LogDebug(ClassName, $"Operation timed out while calculating folder size for {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        // For parallel operations, AggregateException may be thrown if any of the tasks fail
        catch (AggregateException ae)
        {
            switch (ae.InnerException)
            {
                case FileNotFoundException:
                case DirectoryNotFoundException:
                    Main.Context.API.LogDebug(ClassName, $"Folder not found: {folderPath}");
                    return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
                case UnauthorizedAccessException:
                    Main.Context.API.LogDebug(ClassName, $"Access denied to folder: {folderPath}");
                    return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
                case OperationCanceledException:
                    Main.Context.API.LogDebug(ClassName, $"Operation timed out while calculating folder size for {folderPath}");
                    return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
                default:
                    Main.Context.API.LogException(ClassName, $"Failed to get folder size for {folderPath}", ae);
                    return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
            }
        }
        catch (Exception e)
        {
            Main.Context.API.LogException(ClassName, $"Failed to get folder size for {folderPath}", e);
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
    }

    public static string GetFolderCreatedAt(string folderPath, string previewPanelDateFormat, string previewPanelTimeFormat, bool showFileAgeInPreviewPanel)
    {
        try
        {
            var createdDate = Directory.GetCreationTime(folderPath);
            return FormatTimestamp(createdDate, previewPanelDateFormat, previewPanelTimeFormat, showFileAgeInPreviewPanel);
        }
        catch (FileNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"Folder not found: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (DirectoryNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"Folder not found: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (UnauthorizedAccessException)
        {
            Main.Context.API.LogDebug(ClassName, $"Access denied to folder: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (Exception e)
        {
            Main.Context.API.LogException(ClassName, $"Failed to get folder created date for {folderPath}", e);
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
    }

    public static string GetFolderLastModifiedAt(string folderPath, string previewPanelDateFormat, string previewPanelTimeFormat, bool showFileAgeInPreviewPanel)
    {
        try
        {
            var lastModifiedDate = Directory.GetLastWriteTime(folderPath);
            return FormatTimestamp(lastModifiedDate, previewPanelDateFormat, previewPanelTimeFormat, showFileAgeInPreviewPanel);
        }
        catch (FileNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"Folder not found: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (DirectoryNotFoundException)
        {
            Main.Context.API.LogDebug(ClassName, $"Folder not found: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (UnauthorizedAccessException)
        {
            Main.Context.API.LogDebug(ClassName, $"Access denied to folder: {folderPath}");
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
        catch (Exception e)
        {
            Main.Context.API.LogException(ClassName, $"Failed to get folder modified date for {folderPath}", e);
            return Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        }
    }

    private static string GetFileAge(DateTime fileDateTime)
    {
        var now = DateTime.Now;
        var difference = now - fileDateTime;

        if (difference.TotalDays < 1)
            return Localize.Today();
        if (difference.TotalDays < 30)
            return Localize.DaysAgo((int)difference.TotalDays);

        var monthsDiff = (now.Year - fileDateTime.Year) * 12 + now.Month - fileDateTime.Month;
        if (monthsDiff == 1)
            return Localize.OneMonthAgo();
        if (monthsDiff < 12)
            return Localize.MonthsAgo(monthsDiff);

        var yearsDiff = now.Year - fileDateTime.Year;
        if (now.Month < fileDateTime.Month || (now.Month == fileDateTime.Month && now.Day < fileDateTime.Day))
            yearsDiff--; 

        return yearsDiff == 1 ? Localize.OneYearAgo(): Localize.YearsAgo(yearsDiff);
    }
}
