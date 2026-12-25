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

[INotifyPropertyChanged]
public partial class PreviewPanel : UserControl
{
    private static readonly string ClassName = nameof(PreviewPanel);

    [ThreadStatic]
    private static PreviewPanel? _recycledPanel;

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

    internal static PreviewPanel Acquire(Settings settings, string filePath, ResultType type)
    {
        var recycled = _recycledPanel;
        if (recycled is not null
            && recycled.Dispatcher.CheckAccess()
            && recycled.Parent is null
            && VisualTreeHelper.GetParent(recycled) is null)
        {
            _recycledPanel = null;
            recycled.Bind(settings, filePath, type);
            return recycled;
        }

        return new PreviewPanel(settings, filePath, type);
    }

    public PreviewPanel(Settings settings, string filePath, ResultType type)
    {
        Settings = settings;
        InitializeComponent();
        Unloaded += OnUnloaded;
        Bind(settings, filePath, type);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DisposeCts();
        PreviewImage = null;

        if (_recycledPanel is null && Parent is null && VisualTreeHelper.GetParent(this) is null)
        {
            _recycledPanel = this;
        }
    }

    internal void Bind(Settings settings, string filePath, ResultType type)
    {
        DisposeCts();
        Settings = settings;
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        FileSize = Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
        CreatedAt = string.Empty;
        LastModifiedAt = string.Empty;
        PreviewImage = null;

        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(FileSizeVisibility));
        OnPropertyChanged(nameof(CreatedAtVisibility));
        OnPropertyChanged(nameof(LastModifiedAtVisibility));
        OnPropertyChanged(nameof(FileInfoVisibility));

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = LoadMetadataAsync(type, token);
        _ = LoadImageAsync(token);
    }

    internal static void ClearRecycledPanel() => _recycledPanel = null;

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
        }, DispatcherPriority.Normal, token).Task;
    }

    private async Task LoadMetadataAsync(ResultType type, CancellationToken token)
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

                if (Settings.ShowFileSizeInPreviewPanel)
                {
                    fileSize = type == ResultType.File
                        ? GetFileSize(FilePath)
                        : GetFastFolderSize(Settings, FilePath);
                }

                if (token.IsCancellationRequested)
                    return;

                if (Settings.ShowCreatedDateInPreviewPanel)
                {
                    createdAt = type == ResultType.File
                        ? GetFileCreatedAt(FilePath, Settings.PreviewPanelDateFormat, Settings.PreviewPanelTimeFormat, Settings.ShowFileAgeInPreviewPanel)
                        : GetFolderCreatedAt(FilePath, Settings.PreviewPanelDateFormat, Settings.PreviewPanelTimeFormat, Settings.ShowFileAgeInPreviewPanel);
                }

                if (token.IsCancellationRequested)
                    return;

                if (Settings.ShowModifiedDateInPreviewPanel)
                {
                    lastModifiedAt = type == ResultType.File
                        ? GetFileLastModifiedAt(FilePath, Settings.PreviewPanelDateFormat, Settings.PreviewPanelTimeFormat, Settings.ShowFileAgeInPreviewPanel)
                        : GetFolderLastModifiedAt(FilePath, Settings.PreviewPanelDateFormat, Settings.PreviewPanelTimeFormat, Settings.ShowFileAgeInPreviewPanel);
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
            Main.Context.API.LogException(ClassName, $"Failed to load metadata for {FilePath}", e);
        }
    }

    private async Task LoadImageAsync(CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested)
                return;

            var image = await Main.Context.API.LoadImageAsync(FilePath, true).ConfigureAwait(false);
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
            Main.Context.API.LogDebug(ClassName, $"Failed to load preview image for {FilePath}: {e.Message}");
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
