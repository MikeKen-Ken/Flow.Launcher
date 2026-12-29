using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;

namespace Flow.Launcher.ViewModel;

public partial class SelectFileManagerViewModel : BaseModel
{
    private readonly Settings _settings;

    private int selectedCustomExplorerIndex;

    internal static TimeSpan ValidationTimeout { get; set; } = TimeSpan.FromSeconds(2);
    internal Func<string, string, MessageBoxResult> ConfirmInvalidPath { get; set; }

    public int SelectedCustomExplorerIndex
    {
        get => selectedCustomExplorerIndex;
        set
        {
            // When one custom file manager is selected and removed, the index will become -1, so we need to ignore this change
            if (value < 0) return;
            if (selectedCustomExplorerIndex != value)
            {
                selectedCustomExplorerIndex = value;
                OnPropertyChanged(nameof(CustomExplorer));
            }
        }
    }

    public ObservableCollection<CustomExplorerViewModel> CustomExplorers { get; }

    public CustomExplorerViewModel CustomExplorer =>
        SelectedCustomExplorerIndex >= 0 && SelectedCustomExplorerIndex < CustomExplorers.Count
            ? CustomExplorers[SelectedCustomExplorerIndex]
            : null;

    public SelectFileManagerViewModel(Settings settings)
    {
        _settings = settings;
        CustomExplorers = new ObservableCollection<CustomExplorerViewModel>(_settings.CustomExplorerList.Select(x => x.Copy()));
        SelectedCustomExplorerIndex = _settings.CustomExplorerIndex;
    }

    public bool SaveSettings()
    {
        var explorer = CustomExplorer;
        if (explorer != null && !IsFileManagerValid(explorer.Path) && !ConfirmSaveWithInvalidPath(explorer.Name, explorer.Path))
        {
            return false;
        }

        ApplySettings();
        return true;
    }

    public async Task<bool> SaveSettingsAsync(CancellationToken cancellationToken = default)
    {
        var explorer = CustomExplorer;
        if (explorer != null)
        {
            var path = explorer.Path;
            var name = explorer.Name;
            bool isValid;
            Task<bool> validationTask = null;

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(ValidationTimeout);
                var token = timeoutCts.Token;
                validationTask = Task.Run(() => IsFileManagerValid(path, token), token);
                isValid = await validationTask.WaitAsync(token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (validationTask != null)
                {
                    _ = validationTask.ContinueWith(
                        static t => { _ = t.Exception; },
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }

                isValid = false;
            }

            if (!isValid && !ConfirmSaveWithInvalidPath(name, path))
            {
                return false;
            }
        }

        ApplySettings();
        return true;
    }

    private bool ConfirmSaveWithInvalidPath(string name, string path)
    {
        var confirm = ConfirmInvalidPath ?? ((explorerName, explorerPath) =>
            App.API?.ShowMsgBox(
                Localize.fileManagerPathNotFound(explorerName, explorerPath),
                Localize.fileManagerPathError(),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) ?? MessageBoxResult.No);

        return confirm(name, path) != MessageBoxResult.No;
    }

    private void ApplySettings()
    {
        _settings.CustomExplorerList = CustomExplorers.ToList();
        _settings.CustomExplorerIndex = SelectedCustomExplorerIndex;
    }

    internal static bool IsFileManagerValid(string path) => IsFileManagerValid(path, CancellationToken.None);

    internal static bool IsFileManagerValid(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var trimmedPath = path.Trim().Trim('"');
        if (string.IsNullOrEmpty(trimmedPath))
            return false;

        if (string.Equals(trimmedPath, "explorer", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmedPath, "explorer.exe", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            if (Path.IsPathRooted(trimmedPath))
            {
                return File.Exists(trimmedPath);
            }

            if (trimmedPath.Contains(Path.DirectorySeparatorChar) || trimmedPath.Contains(Path.AltDirectorySeparatorChar))
            {
                return File.Exists(Path.GetFullPath(trimmedPath));
            }

            return ResolveExecutableInPath(trimmedPath, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static bool ResolveExecutableInPath(string command, CancellationToken cancellationToken)
    {
        if (command.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;

        var candidates = BuildExecutableCandidates(command);
        foreach (var directory in EnumerateSearchDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var candidateName in candidates)
            {
                try
                {
                    var fullPath = Path.Combine(directory, candidateName);
                    if (File.Exists(fullPath))
                        return true;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or UnauthorizedAccessException or IOException)
                {
                    // Skip malformed or inaccessible PATH entries
                }
            }
        }

        return false;
    }

    private static List<string> BuildExecutableCandidates(string command)
    {
        var pathExtRaw = Environment.GetEnvironmentVariable("PATHEXT");
        var pathExts = string.IsNullOrWhiteSpace(pathExtRaw)
            ? [".COM", ".EXE", ".BAT", ".CMD"]
            : pathExtRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var candidates = new List<string>(pathExts.Length + 1);
        var hasExtension = Path.HasExtension(command);
        if (hasExtension)
        {
            candidates.Add(command);
        }

        var hasExecutableExtension = hasExtension &&
            pathExts.Any(ext => command.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

        if (!hasExecutableExtension)
        {
            foreach (var ext in pathExts)
            {
                var normalizedExt = ext.StartsWith('.') ? ext : $".{ext}";
                candidates.Add($"{command}{normalizedExt}");
            }
        }

        if (!hasExtension)
        {
            candidates.Add(command);
        }

        return candidates;
    }

    private static IEnumerable<string> EnumerateSearchDirectories()
    {
        var currentDir = Environment.CurrentDirectory;
        if (!string.IsNullOrWhiteSpace(currentDir))
            yield return currentDir;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            yield break;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(currentDir))
            seen.Add(currentDir);

        foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = entry.Trim('"');
            if (!string.IsNullOrWhiteSpace(cleaned) && seen.Add(cleaned))
            {
                yield return cleaned;
            }
        }
    }

    [RelayCommand]
    private void Add()
    {
        CustomExplorers.Add(new()
        {
            Name = Localize.defaultBrowser_new_profile()
        });
        SelectedCustomExplorerIndex = CustomExplorers.Count - 1;
    }

    [RelayCommand]
    private void Delete()
    {
        var currentIndex = SelectedCustomExplorerIndex;
        if (currentIndex >= 0 && currentIndex < CustomExplorers.Count)
        {
            CustomExplorers.RemoveAt(currentIndex);
            SelectedCustomExplorerIndex = currentIndex > 0 ? currentIndex - 1 : 0;
        }
    }
}
