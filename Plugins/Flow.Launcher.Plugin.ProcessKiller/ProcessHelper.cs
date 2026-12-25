using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;

namespace Flow.Launcher.Plugin.ProcessKiller
{
    internal class ProcessHelper
    {
        private static readonly string ClassName = nameof(ProcessHelper);
        private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMilliseconds(500);
        private const long StartTimeToleranceTicks = TimeSpan.TicksPerSecond;

        private readonly HashSet<string> _systemProcessList = new(StringComparer.OrdinalIgnoreCase)
        {
            "conhost",
            "svchost",
            "idle",
            "system",
            "rundll32",
            "csrss",
            "lsass",
            "lsm",
            "smss",
            "wininit",
            "winlogon",
            "services",
            "spoolsv",
            "explorer"
        };

        private const string FlowLauncherProcessName = "Flow.Launcher";

        private readonly TimeSpan _cacheTtl;
        private readonly Lock _cacheLock = new();
        private long _processCacheTick;
        private List<ProcessSnapshot> _cachedProcesses;
        private long _windowTitleCacheTick;
        private Dictionary<int, string> _cachedWindowTitles;
        private readonly Func<List<ProcessSnapshot>> _processCollector;
        private readonly Func<Dictionary<int, string>> _windowTitleCollector;

        public ProcessHelper()
            : this(DefaultCacheTtl, null, null)
        {
        }

        internal ProcessHelper(
            TimeSpan cacheTtl,
            Func<List<ProcessSnapshot>> processCollector = null,
            Func<Dictionary<int, string>> windowTitleCollector = null)
        {
            _cacheTtl = cacheTtl;
            _processCollector = processCollector ?? CollectMatchingProcesses;
            _windowTitleCollector = windowTitleCollector ?? CollectProcessesWithNonEmptyWindowTitle;
        }

        internal void InvalidateCache()
        {
            lock (_cacheLock)
            {
                _cachedProcesses = null;
                _processCacheTick = 0;
                _cachedWindowTitles = null;
                _windowTitleCacheTick = 0;
            }
        }

        private bool IsSystemProcessOrFlowLauncher(Process p) =>
            _systemProcessList.Contains(p.ProcessName) ||
            string.Equals(p.ProcessName, FlowLauncherProcessName, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Get title based on process name and id
        /// </summary>
        public static string GetProcessNameIdTitle(ProcessSnapshot p)
        {
            var sb = new StringBuilder();
            sb.Append(p.Name);
            sb.Append(" - ");
            sb.Append(p.Id);
            return sb.ToString();
        }

        /// <summary>
        /// Returns a snapshot for every running non-system process (short-TTL cached to avoid
        /// repeated Win32 enumeration on every keystroke).
        /// </summary>
        public List<ProcessSnapshot> GetMatchingProcesses()
        {
            var ttlMs = (long)_cacheTtl.TotalMilliseconds;
            if (ttlMs > 0)
            {
                lock (_cacheLock)
                {
                    if (_cachedProcesses != null && Environment.TickCount64 - _processCacheTick < ttlMs)
                    {
                        return [.. _cachedProcesses];
                    }
                }
            }

            var fresh = _processCollector();
            if (ttlMs > 0)
            {
                lock (_cacheLock)
                {
                    _cachedProcesses = fresh;
                    _processCacheTick = Environment.TickCount64;
                }
            }

            return [.. fresh];
        }

        private List<ProcessSnapshot> CollectMatchingProcesses()
        {
            var processlist = new List<ProcessSnapshot>();

            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (IsSystemProcessOrFlowLauncher(p))
                        continue;

                    TryGetProcessMetadata(p, out var filename, out var startTimeUtcTicks);
                    processlist.Add(new ProcessSnapshot(p.Id, p.ProcessName, filename, startTimeUtcTicks));
                }
            }

            return processlist;
        }

        /// <summary>
        /// Returns a cached dictionary of process IDs and their visible window titles.
        /// </summary>
        public Dictionary<int, string> GetProcessesWithNonEmptyWindowTitleCached()
        {
            var ttlMs = (long)_cacheTtl.TotalMilliseconds;
            if (ttlMs > 0)
            {
                lock (_cacheLock)
                {
                    if (_cachedWindowTitles != null && Environment.TickCount64 - _windowTitleCacheTick < ttlMs)
                    {
                        return new Dictionary<int, string>(_cachedWindowTitles);
                    }
                }
            }

            var fresh = _windowTitleCollector();
            if (ttlMs > 0)
            {
                lock (_cacheLock)
                {
                    _cachedWindowTitles = fresh;
                    _windowTitleCacheTick = Environment.TickCount64;
                }
            }

            return new Dictionary<int, string>(fresh);
        }

        /// <summary>
        /// Returns a dictionary of process IDs and their window titles for processes that have a visible main window with a non-empty title.
        /// </summary>
        public static Dictionary<int, string> GetProcessesWithNonEmptyWindowTitle() =>
            CollectProcessesWithNonEmptyWindowTitle();

        private static unsafe Dictionary<int, string> CollectProcessesWithNonEmptyWindowTitle()
        {
            // Collect visible top-level windows directly on the calling thread to avoid
            // Parallel.ForEach / ConcurrentDictionary overhead for ~tens of desktop windows.
            var processDict = new Dictionary<int, string>();
            PInvoke.EnumWindows((hWnd, _) =>
            {
                if (!PInvoke.IsWindowVisible(hWnd))
                    return true;

                var windowTitle = GetWindowTitle(hWnd);
                if (string.IsNullOrWhiteSpace(windowTitle))
                    return true;

                uint processId = 0;
                var result = PInvoke.GetWindowThreadProcessId(hWnd, &processId);
                if (result != 0u && processId != 0u)
                {
                    processDict.TryAdd((int)processId, windowTitle);
                }

                return true;
            }, IntPtr.Zero);

            return processDict;
        }

        private static unsafe string GetWindowTitle(HWND hwnd)
        {
            var capacity = PInvoke.GetWindowTextLength(hwnd) + 1;
            int length;
            Span<char> buffer = capacity < 1024 ? stackalloc char[capacity] : new char[capacity];
            fixed (char* pBuffer = buffer)
            {
                // If the window has no title bar or text, if the title bar is empty,
                // or if the window or control handle is invalid, the return value is zero.
                length = PInvoke.GetWindowText(hwnd, pBuffer, capacity);
            }

            return buffer[..length].ToString();
        }

        /// <summary>
        /// Returns all non-system processes whose file path matches the given processPath
        /// </summary>
        public List<ProcessSnapshot> GetSimilarProcesses(string processPath)
        {
            if (string.IsNullOrWhiteSpace(processPath))
            {
                return [];
            }

            var similarProcesses = new List<ProcessSnapshot>();
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (IsSystemProcessOrFlowLauncher(p))
                        continue;

                    TryGetProcessMetadata(p, out var filename, out var startTimeUtcTicks);
                    if (!string.IsNullOrEmpty(filename) &&
                        string.Equals(filename, processPath, StringComparison.OrdinalIgnoreCase))
                    {
                        similarProcesses.Add(new ProcessSnapshot(p.Id, p.ProcessName, filename, startTimeUtcTicks));
                    }
                }
            }

            return similarProcesses;
        }

        internal static bool MatchesExpectedProcess(
            string liveProcessName,
            long? liveStartTimeUtcTicks,
            string expectedProcessName,
            long? expectedStartTimeUtcTicks)
        {
            if (!string.IsNullOrEmpty(expectedProcessName)
                && !string.Equals(liveProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (expectedStartTimeUtcTicks.HasValue
                && liveStartTimeUtcTicks.HasValue
                && Math.Abs(liveStartTimeUtcTicks.Value - expectedStartTimeUtcTicks.Value) > StartTimeToleranceTicks)
            {
                return false;
            }

            return true;
        }

        public static bool TryKill(int processId, string processName, out string error) =>
            TryKill(processId, processName, expectedStartTimeUtcTicks: null, out error);

        public static bool TryKill(
            int processId,
            string processName,
            long? expectedStartTimeUtcTicks,
            out string error)
        {
            error = null;
            try
            {
                using var process = Process.GetProcessById(processId);
                if (process.HasExited)
                {
                    return true;
                }

                // Guard against PID reuse between snapshot capture and Kill().
                var liveStartTimeUtcTicks = TryGetProcessStartTimeUtcTicks(process);
                if (!MatchesExpectedProcess(process.ProcessName, liveStartTimeUtcTicks, processName, expectedStartTimeUtcTicks))
                {
                    Main.Context?.API?.LogWarn(
                        ClassName,
                        $"Skipped killing PID {processId}: expected '{processName}' but found '{process.ProcessName}' (PID reused).");
                    return true;
                }

                process.Kill();
                process.WaitForExit(50);
                return true;
            }
            catch (ArgumentException)
            {
                // Process has already exited.
                return true;
            }
            catch (InvalidOperationException)
            {
                // Process has already exited.
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                Main.Context?.API?.LogException(ClassName, $"Failed to kill process {processName} ({processId})", e);
                return false;
            }
        }

        private static long? TryGetProcessStartTimeUtcTicks(Process p)
        {
            try
            {
                return p.StartTime.ToUniversalTime().Ticks;
            }
            catch
            {
                return null;
            }
        }

        private static void TryGetProcessMetadata(Process p, out string path, out long? startTimeUtcTicks)
        {
            path = TryGetProcessFilename(p);
            startTimeUtcTicks = TryGetProcessStartTimeUtcTicks(p);
        }

        public static unsafe string TryGetProcessFilename(Process p)
        {
            try
            {
                var handle = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)p.Id);
                if (handle == HWND.Null)
                {
                    return string.Empty;
                }

                using var safeHandle = new SafeProcessHandle((nint)handle.Value, true);
                var rented = ArrayPool<char>.Shared.Rent(2048);
                try
                {
                    uint capacity = (uint)rented.Length;
                    if (!PInvoke.QueryFullProcessImageName(safeHandle, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, rented.AsSpan(), ref capacity))
                    {
                        return string.Empty;
                    }

                    return new string(rented, 0, (int)capacity);
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(rented);
                }
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
