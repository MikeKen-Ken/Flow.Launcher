using System;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Plugin;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;

namespace Flow.Launcher.Infrastructure.DialogJump.Models
{
    /// <summary>
    /// Class for handling Windows Explorer instances in DialogJump.
    /// </summary>
    public class WindowsExplorer : IDialogJumpExplorer
    {
        public IDialogJumpExplorerWindow CheckExplorerWindow(IntPtr hwnd)
        {
            var handle = new HWND(hwnd);
            if (!IsExplorerWindowClass(handle))
            {
                return null;
            }

            // Is it from Explorer?
            var processName = Win32Helper.GetProcessNameFromHwnd(handle);
            if (!processName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            try
            {
                return DedicatedStaWorker.Instance.Invoke<IDialogJumpExplorerWindow>(() =>
                {
                    IDialogJumpExplorerWindow explorerWindow = null;
                    EnumerateShellWindows((shellWindow) =>
                    {
                        try
                        {
                            if (shellWindow is not IWebBrowser2 explorer) return true;

                            if (explorer.HWND != hwnd) return true;

                            explorerWindow = new WindowsExplorerWindow(hwnd);
                            return false;
                        }
                        catch
                        {
                            // Ignored
                        }

                        return true;
                    });
                    return explorerWindow;
                }, TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                return null;
            }
        }

        private static unsafe bool IsExplorerWindowClass(HWND handle)
        {
            if (handle.IsNull) return false;

            Span<char> buffer = stackalloc char[256];
            int length;
            fixed (char* pBuffer = buffer)
            {
                length = PInvoke.GetClassName(handle, pBuffer, buffer.Length);
            }

            if (length <= 0) return false;

            ReadOnlySpan<char> className = buffer[..length];
            return className.SequenceEqual("CabinetWClass") ||
                   className.SequenceEqual("ExploreWClass");
        }

        internal static unsafe void EnumerateShellWindows(Func<object, bool> action)
        {
            // Create an instance of ShellWindows
            var clsidShellWindows = new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"); // ShellWindowsClass
            var iidIShellWindows = typeof(IShellWindows).GUID; // IShellWindows

            var result = PInvoke.CoCreateInstance(
                &clsidShellWindows,
                null,
                CLSCTX.CLSCTX_ALL,
                &iidIShellWindows,
                out var shellWindowsObj);

            if (result.Failed || shellWindowsObj is null) return;

            try
            {
                var shellWindows = (IShellWindows)shellWindowsObj;

                // Enumerate the shell windows
                var count = shellWindows.Count;
                for (var i = 0; i < count; i++)
                {
                    object item = null;
                    try
                    {
                        item = shellWindows.Item(i);
                        if (item is null) continue;

                        if (!action(item))
                        {
                            return;
                        }
                    }
                    finally
                    {
                        if (item is not null && Marshal.IsComObject(item))
                        {
                            Marshal.ReleaseComObject(item);
                        }
                    }
                }
            }
            finally
            {
                if (Marshal.IsComObject(shellWindowsObj))
                {
                    Marshal.ReleaseComObject(shellWindowsObj);
                }
            }
        }

        public void Dispose()
        {
            
        }
    }

    public class WindowsExplorerWindow : IDialogJumpExplorerWindow
    {
        public IntPtr Handle { get; }

        private static Guid _shellBrowserGuid = typeof(IShellBrowser).GUID;

        internal WindowsExplorerWindow(IntPtr handle)
        {
            Handle = handle;
        }

        public string GetExplorerPath()
        {
            if (Handle == IntPtr.Zero) return null;

            var activeTabHandle = GetActiveTabHandle(new(Handle));
            if (activeTabHandle.IsNull) return null;

            try
            {
                return DedicatedStaWorker.Instance.Invoke(() => GetLocationByTabHandle(activeTabHandle), TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                return null;
            }
        }

        public void Dispose()
        {

        }

        #region Helper Methods

        // Inspired by: https://github.com/w4po/ExplorerTabUtility

        private static HWND GetActiveTabHandle(HWND windowHandle)
        {
            // Active tab always at the top of the z-index, so it is the first child of the ShellTabWindowClass.
            var activeTab = PInvoke.FindWindowEx(windowHandle, HWND.Null, "ShellTabWindowClass", null);
            return activeTab;
        }

        private static string GetLocationByTabHandle(HWND tabHandle)
        {
            if (tabHandle.IsNull) return null;

            string path = null;
            WindowsExplorer.EnumerateShellWindows((shellWindow) =>
            {
                try
                {
                    if (shellWindow is not IWebBrowser2 explorer) return true;

                    if (explorer is not IServiceProvider sp) return true;

                    sp.QueryService(ref _shellBrowserGuid, ref _shellBrowserGuid, out var shellBrowser);
                    if (shellBrowser == null) return true;

                    try
                    {
                        shellBrowser.GetWindow(out var hWnd); // Must execute in STA thread to get this hWnd

                        if (hWnd == tabHandle)
                        {
                            path = GetLocation(explorer);
                            return false;
                        }
                    }
                    catch
                    {
                        // Ignored
                    }
                    finally
                    {
                        if (Marshal.IsComObject(shellBrowser))
                        {
                            Marshal.ReleaseComObject(shellBrowser);
                        }
                    }
                }
                catch
                {
                    // Ignored
                }

                return true;
            });

            return path;
        }

        private static string GetLocation(IWebBrowser2 window)
        {
            var path = window.LocationURL.ToString();
            if (!string.IsNullOrWhiteSpace(path)) return NormalizeLocation(path);

            // Recycle Bin, This PC, etc
            var document = window.Document;
            if (document is not IShellFolderViewDual folderView)
            {
                if (document != null && Marshal.IsComObject(document))
                {
                    Marshal.ReleaseComObject(document);
                }
                return null;
            }

            object folder = null;
            object folderItem = null;

            // Attempt to get the path from the folder view
            try
            {
                // CSWin32 Folder does not have Self, so we need to use dynamic type here
                // Use dynamic to bypass static typing
                dynamic dynFolderView = folderView;
                folder = dynFolderView.Folder;

                // Access the Self property via dynamic binding
                dynamic dynFolder = folder;
                folderItem = dynFolder.Self;

                // Get path from the folder item
                dynamic dynFolderItem = folderItem;
                path = dynFolderItem.Path;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (folderItem != null && Marshal.IsComObject(folderItem))
                {
                    Marshal.ReleaseComObject(folderItem);
                }
                if (folder != null && Marshal.IsComObject(folder))
                {
                    Marshal.ReleaseComObject(folder);
                }
                if (Marshal.IsComObject(folderView))
                {
                    Marshal.ReleaseComObject(folderView);
                }
            }

            return path == null ? null : NormalizeLocation(path);
        }

        private static string NormalizeLocation(string location)
        {
            if (location.IndexOf('%') > -1)
                location = Environment.ExpandEnvironmentVariables(location);

            if (location.StartsWith("::", StringComparison.Ordinal))
                location = $"shell:{location}";

            else if (location.StartsWith("{", StringComparison.Ordinal))
                location = $"shell:::{location}";

            location = location.Trim(' ', '/', '\\', '\n', '\'', '"');

            return location.Replace('/', '\\');
        }

        #endregion
    }

    internal sealed class DedicatedStaWorker
    {
        internal static readonly DedicatedStaWorker Instance = new();

        private readonly BlockingCollection<Action> _queue = new();
        private readonly int _staThreadId;

        internal DedicatedStaWorker()
        {
            using var ready = new ManualResetEventSlim();
            var threadId = 0;
            var thread = new Thread(() =>
            {
                threadId = Environment.CurrentManagedThreadId;
                PInvoke.OleInitialize();
                ready.Set();
                try
                {
                    foreach (var work in _queue.GetConsumingEnumerable())
                    {
                        try
                        {
                            work();
                        }
                        catch
                        {
                            // Isolate unexpected work wrapper failures so the STA thread never terminates.
                        }
                    }
                }
                finally
                {
                    PInvoke.OleUninitialize();
                }
            })
            {
                IsBackground = true,
                Name = "Flow.Launcher.ExplorerSTA"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
            _staThreadId = threadId;
        }

        internal int StaThreadId => _staThreadId;

        internal T Invoke<T>(Func<T> action, TimeSpan? timeout = null)
        {
            ArgumentNullException.ThrowIfNull(action);

            if (Environment.CurrentManagedThreadId == _staThreadId)
            {
                return action();
            }

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(() =>
            {
                try
                {
                    tcs.TrySetResult(action());
                }
                catch (System.Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                if (timeout is { } limit)
                {
                    if (!tcs.Task.Wait(limit))
                    {
                        throw new TimeoutException($"STA worker did not complete within {limit.TotalMilliseconds:0}ms.");
                    }
                }
                else
                {
                    tcs.Task.Wait();
                }

                return tcs.Task.GetAwaiter().GetResult();
            }
            catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                throw;
            }
        }
    }

    #region COM Interfaces

    // Inspired by: https://github.com/w4po/ExplorerTabUtility

    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("6d5140c1-7436-11ce-8034-00aa006009fa")]
    [ComImport]
    public interface IServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellBrowser ppvObject);
    }

    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214E2-0000-0000-C000-000000000046")]
    [ComImport]
    public interface IShellBrowser
    {
        [PreserveSig]
        int GetWindow(out nint handle);
    }

    #endregion
}
