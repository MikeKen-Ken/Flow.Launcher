using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Infrastructure.Logger;

namespace Flow.Launcher.Core.ImportExport;

internal static class ImportExportFileCopy
{
    private static readonly string ClassName = nameof(ImportExportFileCopy);
    private const int FallbackCopyBufferSize = 128 * 1024;
    private const int ParallelCopyThreshold = 16;

    private static readonly EnumerationOptions SafeRecursiveFileEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static void CopyDirectory(
        string source,
        string destination,
        bool overwrite = false,
        CancellationToken token = default)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        var fullSource = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var fullDestination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (string.Equals(fullSource, fullDestination, StringComparison.OrdinalIgnoreCase)
            || fullDestination.StartsWith(fullSource + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"Destination directory '{fullDestination}' cannot be the same as or inside source directory '{fullSource}'.");
        }

        Directory.CreateDirectory(fullDestination);
        var createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            fullDestination
        };

        // Preserve empty subdirectories as well so folder structure remains identical to source.
        foreach (var dir in Directory.EnumerateDirectories(fullSource, "*", SafeRecursiveFileEnumerationOptions))
        {
            token.ThrowIfCancellationRequested();
            var relativeDir = Path.GetRelativePath(fullSource, dir);
            var targetDir = Path.Combine(fullDestination, relativeDir);
            if (createdDirectories.Add(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }
        }

        var copyPlan = new List<(string SourceFile, string TargetFile)>();
        foreach (var file in Directory.EnumerateFiles(fullSource, "*", SafeRecursiveFileEnumerationOptions))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(fullSource, file);
            var target = Path.Combine(fullDestination, relative);
            var targetDirectory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(targetDirectory) && createdDirectories.Add(targetDirectory))
            {
                Directory.CreateDirectory(targetDirectory);
            }

            copyPlan.Add((file, target));
        }

        if (copyPlan.Count < ParallelCopyThreshold)
        {
            foreach (var (sourceFile, targetFile) in copyPlan)
            {
                token.ThrowIfCancellationRequested();
                CopyFile(sourceFile, targetFile, overwrite, token);
            }

            return;
        }

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            CancellationToken = token
        };

        try
        {
            Parallel.ForEach(copyPlan, parallelOptions, item =>
            {
                CopyFile(item.SourceFile, item.TargetFile, overwrite, token);
            });
        }
        catch (AggregateException ae) when (ae.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.InnerException).Throw();
        }
    }

    public static void ReplaceDirectory(
        string source,
        string destination,
        CancellationToken token = default)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        token.ThrowIfCancellationRequested();

        var normalizedDestination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var staged = $"{normalizedDestination}.new_{Guid.NewGuid():N}";
        string backup = null;
        var destinationMoved = false;

        try
        {
            // Stage the full copy first so failures/cancellations never touch the live destination.
            CopyDirectory(source, staged, overwrite: true, token);
            token.ThrowIfCancellationRequested();

            if (Directory.Exists(normalizedDestination))
            {
                backup = $"{normalizedDestination}.bak_{Guid.NewGuid():N}";
                Directory.Move(normalizedDestination, backup);
                destinationMoved = true;
            }

            Directory.Move(staged, normalizedDestination);
            staged = null;
        }
        catch
        {
            if (destinationMoved && backup != null && Directory.Exists(backup) && !Directory.Exists(normalizedDestination))
            {
                try
                {
                    Directory.Move(backup, normalizedDestination);
                }
                catch (Exception restoreEx)
                {
                    Log.Error(ClassName, $"Failed to restore backup directory '{backup}' to '{normalizedDestination}': {restoreEx.Message}");
                }
            }

            throw;
        }
        finally
        {
            if (staged != null)
            {
                TryDeleteDirectory(staged);
            }
        }

        if (backup != null)
        {
            TryDeleteDirectory(backup);
        }
    }

    private const long CancelableChunkedCopyThresholdBytes = 1024 * 1024; // 1 MB

    public static void CopyFile(string source, string destination, bool overwrite, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();

        if (token.CanBeCanceled && new FileInfo(source) is { Exists: true, Length: >= CancelableChunkedCopyThresholdBytes })
        {
            CopyFileWithSharedReadWrite(source, destination, overwrite, token);
            return;
        }

        try
        {
            File.Copy(source, destination, overwrite);
        }
        catch (IOException) when (overwrite || !File.Exists(destination))
        {
            // Fallback for active files opened by another handle with FileShare.Write:
            // File.Copy opens source with FILE_SHARE_READ only, whereas FileStream allows FileShare.ReadWrite.
            // If source holds an exclusive lock (FileShare.None), opening input throws IOException before creating destination.
            CopyFileWithSharedReadWrite(source, destination, overwrite, token);
        }
    }

    private static void CopyFileWithSharedReadWrite(string source, string destination, bool overwrite, CancellationToken token = default)
    {
        using var input = new FileStream(
            source,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite,
                BufferSize = 0,
                Options = FileOptions.SequentialScan
            });

        var outputCreated = false;
        try
        {
            using var output = OpenDestinationFileStream(destination, overwrite, input.Length);
            outputCreated = true;

            var buffer = ArrayPool<byte>.Shared.Rent(FallbackCopyBufferSize);
            try
            {
                int read;
                while ((read = input.Read(buffer, 0, FallbackCopyBufferSize)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch
        {
            if (outputCreated)
            {
                TryDeleteFile(destination);
            }

            throw;
        }
    }

    private static FileStream OpenDestinationFileStream(string destination, bool overwrite, long preallocationSize)
    {
        var mode = overwrite ? FileMode.Create : FileMode.CreateNew;
        if (preallocationSize > 0)
        {
            try
            {
                return new FileStream(
                    destination,
                    new FileStreamOptions
                    {
                        Mode = mode,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        BufferSize = 0,
                        Options = FileOptions.SequentialScan,
                        PreallocationSize = preallocationSize
                    });
            }
            catch (IOException) when (overwrite || !File.Exists(destination))
            {
                // Network shares, FAT, or virtual volumes may reject FileAllocationInfo preallocation.
            }
        }

        return new FileStream(
            destination,
            new FileStreamOptions
            {
                Mode = mode,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 0,
                Options = FileOptions.SequentialScan
            });
    }

    public static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, true);
        }
        catch (Exception e)
        {
            Log.Info(ClassName, $"Unable to delete directory {path}: {e.Message}");
        }
    }

    public static void TryDeleteFile(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception e)
        {
            Log.Info(ClassName, $"Unable to delete file {path}: {e.Message}");
        }
    }
}
