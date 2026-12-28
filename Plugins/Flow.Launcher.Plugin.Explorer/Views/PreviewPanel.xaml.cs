using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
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
    internal const int PreviewDebounceMs = 50;
    internal const int MaxTextPreviewBytes = 64 * 1024;

    private static readonly UTF8Encoding Utf8NoThrow = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tiff", ".tif", ".ico", ".webp", ".svg"
    };

    private static readonly HashSet<string> TextPreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".json", ".jsonc", ".yaml", ".yml", ".xml", ".xaml",
        ".csproj", ".sln", ".props", ".targets", ".config", ".ini", ".toml", ".csv", ".tsv", ".log",
        ".cs", ".fs", ".vb", ".cpp", ".c", ".h", ".hpp", ".py", ".js", ".jsx", ".ts", ".tsx",
        ".mjs", ".cjs", ".html", ".htm", ".css", ".scss", ".less", ".sql", ".sh", ".bash", ".zsh",
        ".ps1", ".psm1", ".bat", ".cmd", ".rs", ".go", ".java", ".kt", ".kts", ".swift", ".rb",
        ".php", ".lua", ".r", ".env", ".gitignore", ".gitattributes", ".editorconfig", ".dockerfile", ".makefile"
    };

    private static readonly HashSet<string> TextPreviewFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "README", "LICENSE", "CHANGELOG", "Dockerfile", "Makefile"
    };

    [ThreadStatic]
    private static PreviewPanel? _hostPanel;

    private ExplorerPreviewMetadata? _boundMetadata;

    public string FilePath { get; private set; } = string.Empty;
    public string FileName { get; private set; } = string.Empty;

    [ObservableProperty]
    private string _fileSize = string.Empty;

    [ObservableProperty]
    private string _createdAt = "";

    [ObservableProperty]
    private string _lastModifiedAt = "";

    [ObservableProperty]
    private ImageSource? _previewImage;

    [ObservableProperty]
    private bool _isMediaPreview;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextPreviewVisibility))]
    [NotifyPropertyChangedFor(nameof(MediaPreviewVisibility))]
    private string _textPreview = string.Empty;

    private CancellationTokenSource? _cts;
    private ResultType _type;
    private bool _needsReload;
    private Settings Settings { get; set; }

    public Visibility TextPreviewVisibility => string.IsNullOrEmpty(TextPreview)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public Visibility MediaPreviewVisibility => string.IsNullOrEmpty(TextPreview)
        ? Visibility.Visible
        : Visibility.Collapsed;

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
        _fileSize = GetLoadingText();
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
        IsMediaPreview = IsMediaFile(metadata.FilePath, metadata.Type);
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
        TextPreview = string.Empty;
        _needsReload = true;
    }

    internal void ScrollPreview(int pageDelta)
    {
        if (PreviewScrollViewer is null || PreviewScrollViewer.Visibility != Visibility.Visible || pageDelta == 0)
            return;

        var step = PreviewScrollViewer.ViewportHeight > 0
            ? PreviewScrollViewer.ViewportHeight * 0.85
            : 120.0;
        var target = PreviewScrollViewer.VerticalOffset + (pageDelta * step);
        var clamped = Math.Clamp(target, 0, PreviewScrollViewer.ScrollableHeight);
        PreviewScrollViewer.ScrollToVerticalOffset(clamped);
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(FilePath))
        {
            Main.Context?.API?.CopyToClipboard(FilePath, directCopy: false, showDefaultNotification: true);
        }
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
            FileSize = GetLoadingText();
            CreatedAt = string.Empty;
            LastModifiedAt = string.Empty;
            PreviewImage = null;
            TextPreview = string.Empty;
            PreviewScrollViewer?.ScrollToHome();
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

        _ = LoadDebouncedPreviewAsync(settings, filePath, type, showFileSize, showCreated, showModified, dateFormat, timeFormat, showAge, token);
    }

    private async Task LoadDebouncedPreviewAsync(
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
            await Task.Delay(PreviewDebounceMs, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
                return;

            var metadataTask = LoadMetadataAsync(settings, filePath, type, showFileSize, showCreated, showModified, dateFormat, timeFormat, showAge, token);
            var imageTask = LoadImageAsync(filePath, token);
            var textTask = type == ResultType.File && IsTextPreviewFile(filePath)
                ? LoadTextPreviewAsync(filePath, token)
                : Task.CompletedTask;

            await Task.WhenAll(metadataTask, imageTask, textTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on rapid selection change or unbind
        }
    }

    internal static string GetLoadingText()
    {
        if (Application.Current?.TryFindResource("plugin_explorer_preview_loading") is string resourceText
            && !string.IsNullOrWhiteSpace(resourceText))
        {
            return resourceText;
        }

        return CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? "读取中…"
            : "Loading...";
    }

    internal static bool IsMediaFile(string filePath, ResultType type)
    {
        if (type != ResultType.File || string.IsNullOrEmpty(filePath))
            return false;

        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && MediaExtensions.Contains(ext);
    }

    internal static bool IsTextPreviewFile(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return false;

        var ext = Path.GetExtension(filePath);
        if (!string.IsNullOrEmpty(ext) && TextPreviewExtensions.Contains(ext))
            return true;

        var fileName = Path.GetFileName(filePath);
        return !string.IsNullOrEmpty(fileName) && TextPreviewFileNames.Contains(fileName);
    }

    internal static async Task<string?> ReadTextPreviewSnippetAsync(string filePath, CancellationToken token)
    {
        if (string.IsNullOrEmpty(filePath) || !IsTextPreviewFile(filePath))
            return null;

        byte[]? buffer = null;
        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            buffer = ArrayPool<byte>.Shared.Rent(MaxTextPreviewBytes + 1);
            var totalRead = 0;
            while (totalRead < MaxTextPreviewBytes + 1)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(totalRead, MaxTextPreviewBytes + 1 - totalRead),
                    token).ConfigureAwait(false);
                if (read == 0)
                    break;
                totalRead += read;
            }

            if (totalRead == 0)
                return null;

            var isTruncated = totalRead > MaxTextPreviewBytes;
            var contentBytes = isTruncated ? MaxTextPreviewBytes : totalRead;

            // Bail on binary files containing NUL bytes
            if (Array.IndexOf(buffer, (byte)0, 0, contentBytes) >= 0)
                return null;

            var offset = 0;
            if (contentBytes >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            {
                offset = 3;
            }

            // Trim incomplete trailing UTF-8 sequence when truncated at 64KB boundary
            if (isTruncated && contentBytes > offset)
            {
                var end = contentBytes;
                var back = 0;
                while (end > offset && back < 3 && (buffer[end - 1] & 0b1100_0000) == 0b1000_0000)
                {
                    end--;
                    back++;
                }

                if (end > offset && (buffer[end - 1] & 0b1100_0000) == 0b1100_0000)
                {
                    var lead = buffer[end - 1];
                    var expectedLen = (lead & 0b1110_0000) == 0b1100_0000 ? 2
                        : (lead & 0b1111_0000) == 0b1110_0000 ? 3
                        : (lead & 0b1111_1000) == 0b1111_0000 ? 4
                        : 1;
                    if (contentBytes - (end - 1) < expectedLen)
                    {
                        contentBytes = end - 1;
                    }
                }
            }

            var text = Utf8NoThrow.GetString(buffer, offset, contentBytes - offset);
            return isTruncated ? $"{text}\n…" : text;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException or IOException)
        {
            Main.Context?.API?.LogDebug(ClassName, $"Failed to read text preview for {filePath}: {e.Message}");
            return null;
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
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

                if (type == ResultType.File)
                {
                    if (showFileSize || showCreated || showModified)
                    {
                        try
                        {
                            var fileInfo = new FileInfo(filePath);
                            if (!fileInfo.Exists)
                            {
                                var unknown = Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
                                if (showFileSize) fileSize = unknown;
                                if (showCreated) createdAt = unknown;
                                if (showModified) lastModifiedAt = unknown;
                            }
                            else
                            {
                                if (showFileSize)
                                    fileSize = ResultManager.ToReadableSize(fileInfo.Length, 2);
                                if (showCreated)
                                    createdAt = FormatTimestamp(fileInfo.CreationTime, dateFormat, timeFormat, showAge);
                                if (showModified)
                                    lastModifiedAt = FormatTimestamp(fileInfo.LastWriteTime, dateFormat, timeFormat, showAge);
                            }
                        }
                        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException or IOException)
                        {
                            Main.Context?.API?.LogDebug(ClassName, $"Failed to stat file {filePath}: {e.Message}");
                            var unknown = Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
                            if (showFileSize) fileSize = unknown;
                            if (showCreated) createdAt = unknown;
                            if (showModified) lastModifiedAt = unknown;
                        }
                    }
                }
                else
                {
                    if (showFileSize)
                    {
                        fileSize = GetFastFolderSize(settings, filePath);
                    }

                    if (!token.IsCancellationRequested && (showCreated || showModified))
                    {
                        try
                        {
                            var dirInfo = new DirectoryInfo(filePath);
                            if (!dirInfo.Exists)
                            {
                                var unknown = Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
                                if (showCreated) createdAt = unknown;
                                if (showModified) lastModifiedAt = unknown;
                            }
                            else
                            {
                                if (showCreated)
                                    createdAt = FormatTimestamp(dirInfo.CreationTime, dateFormat, timeFormat, showAge);
                                if (showModified)
                                    lastModifiedAt = FormatTimestamp(dirInfo.LastWriteTime, dateFormat, timeFormat, showAge);
                            }
                        }
                        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException or IOException)
                        {
                            Main.Context?.API?.LogDebug(ClassName, $"Failed to stat folder {filePath}: {e.Message}");
                            var unknown = Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
                            if (showCreated) createdAt = unknown;
                            if (showModified) lastModifiedAt = unknown;
                        }
                    }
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
            Main.Context?.API?.LogException(ClassName, $"Failed to load metadata for {filePath}", e);
        }
    }

    private async Task LoadTextPreviewAsync(string filePath, CancellationToken token)
    {
        try
        {
            var snippet = await ReadTextPreviewSnippetAsync(filePath, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || string.IsNullOrEmpty(snippet))
                return;

            await RunOnDispatcherAsync(() =>
            {
                TextPreview = snippet;
                PreviewScrollViewer?.ScrollToHome();
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation when panel unloads
        }
        catch (Exception e)
        {
            Main.Context?.API?.LogDebug(ClassName, $"Failed to load text preview for {filePath}: {e.Message}");
        }
    }

    private async Task LoadImageAsync(string filePath, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested)
                return;

            var api = Main.Context?.API;
            if (api is null)
                return;

            var image = await api.LoadImageAsync(filePath, true, true, token).ConfigureAwait(false);
            if (image is null && !token.IsCancellationRequested)
            {
                image = await api.LoadImageAsync(filePath, true).ConfigureAwait(false);
            }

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
            Main.Context?.API?.LogDebug(ClassName, $"Failed to load preview image for {filePath}: {e.Message}");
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
