using System;
using System.Runtime.InteropServices;
using System.Threading;
using Flow.Launcher.Infrastructure.Logger;
using Flow.Launcher.Plugin;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;
using WindowsInput;
using WindowsInput.Native;

namespace Flow.Launcher.Infrastructure.DialogJump.Models
{
    /// <summary>
    /// Class for handling Windows File Dialog instances in DialogJump.
    /// </summary>
    public class WindowsDialog : IDialogJumpDialog
    {
        private const string WindowsDialogClassName = "#32770";

        public IDialogJumpDialogWindow CheckDialogWindow(IntPtr hwnd)
        {
            // Is it a Win32 dialog box?
            if (GetClassName(new(hwnd)) == WindowsDialogClassName)
            {
                // Is it a windows file dialog?
                var dialogType = GetFileDialogType(new(hwnd));
                if (dialogType != DialogType.Others)
                {
                    return new WindowsDialogWindow(hwnd, dialogType);
                }
            }

            return null;
        }

        public void Dispose()
        {

        }

        #region Help Methods

        private static unsafe string GetClassName(HWND handle)
        {
            Span<char> buf = stackalloc char[256];
            int length;
            fixed (char* pBuf = buf)
            {
                length = PInvoke.GetClassName(handle, pBuf, buf.Length);
            }

            return length > 0 ? buf[..length].ToString() : string.Empty;
        }

        private static DialogType GetFileDialogType(HWND handle)
        {
            // Is it a Windows Open file dialog?
            var fileEditor = PInvoke.GetDlgItem(handle, 0x047C);
            if (fileEditor != HWND.Null && GetClassName(fileEditor) == "ComboBoxEx32") return DialogType.Open;

            // Is it a Windows Save or Save As file dialog?
            fileEditor = PInvoke.FindWindowEx(handle, HWND.Null, "DUIViewWndClassName", null);
            if (fileEditor != HWND.Null && GetClassName(fileEditor) == "DUIViewWndClassName") return DialogType.SaveOrSaveAs;

            return DialogType.Others;
        }

        #endregion
    }

    public class WindowsDialogWindow : IDialogJumpDialogWindow
    {
        public IntPtr Handle { get; private set; } = IntPtr.Zero;

        // After jumping folder, file editor handle of Save / SaveAs file dialogs cannot be found anymore
        // So we need to cache the current tab and use the original handle
        private IDialogJumpDialogWindowTab _currentTab { get; set; } = null;

        private readonly DialogType _dialogType;

        internal WindowsDialogWindow(IntPtr handle, DialogType dialogType)
        {
            Handle = handle;
            _dialogType = dialogType;
        }

        public IDialogJumpDialogWindowTab GetCurrentTab()
        {
            return _currentTab ??= new WindowsDialogTab(Handle, _dialogType);
        }

        public void Dispose()
        {

        }
    }

    public class WindowsDialogTab : IDialogJumpDialogWindowTab
    {
        #region Public Properties

        public IntPtr Handle { get; private set; } = IntPtr.Zero;

        #endregion

        #region Private Fields

        private static readonly string ClassName = nameof(WindowsDialogTab);

        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint SendMessageTimeoutMs = 1000;

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint SendMessageTimeout(
            nint hWnd,
            uint Msg,
            nuint wParam,
            nint lParam,
            uint fuFlags,
            uint uTimeout,
            out nuint lpdwResult);

        private static readonly InputSimulator _inputSimulator = new();

        private readonly DialogType _dialogType;

        private HWND _addressBand { get; set; } = HWND.Null;
        private HWND _pathControl { get; set; } = HWND.Null;
        private HWND _pathEditor { get; set; } = HWND.Null;
        private HWND _fileEditor { get; set; } = HWND.Null;
        private HWND _openButton { get; set; } = HWND.Null;

        #endregion

        #region Constructor

        internal WindowsDialogTab(IntPtr handle, DialogType dialogType)
        {
            Handle = handle;
            _dialogType = dialogType;
            Log.Debug(ClassName, $"File dialog type: {dialogType}");
        }

        #endregion

        #region Public Methods

        public string GetCurrentFolder()
        {
            // Enter closes the breadcrumb editor, so a handle cached from the last jump is not reusable.
            if ((_pathEditor.IsNull || !PInvoke.IsWindow(_pathEditor)) && !GetPathControlEditor()) return string.Empty;
            return GetWindowText(_pathEditor);
        }

        public string GetCurrentFile()
        {
            if ((_fileEditor.IsNull || !PInvoke.IsWindow(_fileEditor)) && !GetFileEditor()) return string.Empty;
            return GetWindowText(_fileEditor);
        }

        public bool JumpFolder(string path, bool auto)
        {
            if (auto)
            {
                // Use legacy jump folder method for auto Dialog Jump because file editor is default value.
                // After setting path using file editor, we do not need to revert its value.
                return JumpFolderWithFileEditor(path, false);
            }

            // Ctrl-L focuses the address bar without conflicting with localized dialog mnemonics.
            // Folder pickers show a breadcrumb until Ctrl-L, so the edit control does not exist yet.
            // A missing edit is not the same as a dialog with no address band.
            _addressBand = HWND.Null;
            _pathControl = HWND.Null;
            _pathEditor = HWND.Null;
            GetPathControlEditor();
            if (_addressBand.IsNull) return JumpFolderWithFileEditor(path, true);

            // The Dialog Jump hotkey (Alt+G by default) runs while its modifiers are still held,
            // which would turn Ctrl-L into Ctrl-Alt-L and Enter into Alt-Enter. Allow a brief
            // release window without holding the navigation lock for several seconds.
            if (!SpinWait.SpinUntil(() => !AreModifierKeysDown(), 500))
            {
                Log.Debug(ClassName, "Modifier keys are still held, cancelling dialog jump");
                return false;
            }
            _inputSimulator.Keyboard.ModifiedKeyStroke(VirtualKeyCode.LCONTROL, VirtualKeyCode.VK_L);

            var timeOut = !SpinWait.SpinUntil(() =>
            {
                // Modern dialogs create the address editor after processing Ctrl-L.
                if ((_pathControl.IsNull || _pathEditor.IsNull) && !GetPathControlEditor()) return false;
                return IsPathEditorFocused();
            }, 1000);
            if (timeOut)
            {
                Log.Debug(ClassName, "Path editor did not receive focus, using legacy jump folder method");
                return JumpFolderWithFileEditor(path, true);
            }

            if (_pathEditor.IsNull)
            {
                // Path editor cannot be found, so we can only edit file editor directly.
                Log.Debug(ClassName, "Path editor cannot be found, using legacy jump folder method");
                return JumpFolderWithFileEditor(path, true);
            }
            SetWindowText(_pathEditor, path);

            _inputSimulator.Keyboard.KeyPress(VirtualKeyCode.RETURN);

            return true;
        }

        public bool JumpFile(string path)
        {
            if ((_fileEditor.IsNull || !PInvoke.IsWindow(_fileEditor)) && !GetFileEditor()) return false;
            SetWindowText(_fileEditor, path);

            return true;
        }

        public bool Open()
        {
            if (_openButton.IsNull && !GetOpenButton()) return false;
            PInvoke.PostMessage(_openButton, PInvoke.BM_CLICK, 0, 0);

            return true;
        }

        public void Dispose()
        {
            
        }

        #endregion

        #region Helper Methods

        private static readonly VIRTUAL_KEY[] _modifierKeys =
        [
            VIRTUAL_KEY.VK_SHIFT, VIRTUAL_KEY.VK_CONTROL, VIRTUAL_KEY.VK_MENU, VIRTUAL_KEY.VK_LWIN, VIRTUAL_KEY.VK_RWIN
        ];

        private static bool AreModifierKeysDown()
        {
            foreach (var key in _modifierKeys)
            {
                if ((PInvoke.GetAsyncKeyState((int)key) & 0x8000) != 0) return true;
            }

            return false;
        }

        #region Get Handles

        private unsafe bool IsPathEditorFocused()
        {
            // Save dialogs can keep the ComboBoxEx32 container hidden while its edit has focus.
            var threadId = PInvoke.GetWindowThreadProcessId(new(Handle), null);
            var info = new GUITHREADINFO { cbSize = (uint)sizeof(GUITHREADINFO) };
            return PInvoke.GetGUIThreadInfo(threadId, &info) && info.hwndFocus == _pathEditor;
        }

        private bool EnsureAddressBand()
        {
            if (!_addressBand.IsNull && PInvoke.IsWindow(_addressBand))
                return true;

            // Must use PInvoke.FindWindowEx because PInvoke.GetDlgItem(Handle, 0x0000) will get another control
            var current = PInvoke.FindWindowEx(new(Handle), HWND.Null, "WorkerW", null);
            if (current.IsNull ||
                (current = PInvoke.FindWindowEx(current, HWND.Null, "ReBarWindow32", null)).IsNull ||
                (current = PInvoke.FindWindowEx(current, HWND.Null, "Address Band Root", null)).IsNull ||
                (current = PInvoke.FindWindowEx(current, HWND.Null, "msctls_progress32", null)).IsNull)
            {
                _addressBand = HWND.Null;
                return false;
            }

            _addressBand = current;
            return true;
        }

        private bool GetPathControlEditor()
        {
            if (!EnsureAddressBand())
            {
                _pathControl = HWND.Null;
                _pathEditor = HWND.Null;
                return false;
            }

            // Folder dialogs keep a breadcrumb here until Ctrl-L replaces it with the editor.
            _pathControl = PInvoke.FindWindowEx(_addressBand, HWND.Null, "ComboBoxEx32", null);
            if (_pathControl.IsNull)
            {
                _pathEditor = HWND.Null;
                return false;
            }

            _pathEditor = PInvoke.GetDlgItem(_pathControl, 0xA205); // ComboBox
            _pathEditor = PInvoke.GetDlgItem(_pathEditor, 0xA205); // Edit
            return !_pathEditor.IsNull;
        }

        private bool GetFileEditor()
        {
            if (_dialogType == DialogType.Open)
            {
                // Get the handle of the file name editor of Open file dialog
                _fileEditor = PInvoke.GetDlgItem(new(Handle), 0x047C); // ComboBoxEx32
                _fileEditor = PInvoke.GetDlgItem(_fileEditor, 0x047C); // ComboBox
                _fileEditor = PInvoke.GetDlgItem(_fileEditor, 0x047C); // Edit
            }
            else
            {
                // Get the handle of the file name editor of Save / SaveAs file dialog
                var dialogView = PInvoke.FindWindowEx(new(Handle), HWND.Null, "DUIViewWndClassName", null);
                if (dialogView.IsNull) return false;
                var directUI = PInvoke.FindWindowEx(dialogView, HWND.Null, "DirectUIHWND", null);
                if (directUI.IsNull) return false;

                // Several siblings have ID 0; locate the sink containing the file name edit.
                var sink = HWND.Null;
                while (!(sink = PInvoke.FindWindowEx(directUI, sink, "FloatNotifySink", null)).IsNull)
                {
                    var comboBox = PInvoke.FindWindowEx(sink, HWND.Null, "ComboBox", null);
                    if (comboBox.IsNull) continue;
                    _fileEditor = PInvoke.GetDlgItem(comboBox, 0x03E9);
                    if (!_fileEditor.IsNull) break;
                }
            }

            if (_fileEditor == HWND.Null)
            {
                Log.Error(ClassName, "Failed to find file name editor handle");
                return false;
            }

            return true;
        }

        private bool GetOpenButton()
        {
            // Get the handle of the open button
            _openButton = PInvoke.GetDlgItem(new(Handle), 0x0001); // Open/Save/SaveAs Button
            if (_openButton == HWND.Null)
            {
                Log.Error(ClassName, "Failed to find open button handle");
                return false;
            }

            return true;
        }

        #endregion

        #region Windows Text

        private static unsafe string GetWindowText(HWND handle)
        {
            const int capacity = 1000;
            nuint result;
            Span<char> buffer = stackalloc char[capacity];
            fixed (char* pBuffer = buffer)
            {
                // If the control has no title bar or text, the control handle is invalid, or the target hangs/times out, return empty.
                if (SendMessageTimeout(
                    (nint)handle.Value,
                    PInvoke.WM_GETTEXT,
                    (nuint)capacity,
                    (nint)pBuffer,
                    SMTO_ABORTIFHUNG,
                    SendMessageTimeoutMs,
                    out result) == 0)
                {
                    return string.Empty;
                }
            }

            var length = (int)result;
            if (length <= 0) return string.Empty;

            return buffer[..Math.Min(length, capacity - 1)].ToString();
        }

        private static unsafe nint SetWindowText(HWND handle, string text)
        {
            fixed (char* textPtr = (text ?? string.Empty) + '\0')
            {
                if (SendMessageTimeout(
                    (nint)handle.Value,
                    PInvoke.WM_SETTEXT,
                    0,
                    (nint)textPtr,
                    SMTO_ABORTIFHUNG,
                    SendMessageTimeoutMs,
                    out var result) == 0)
                {
                    return 0;
                }

                return (nint)result;
            }
        }

        #endregion

        #region Legacy Jump Folder

        private unsafe bool JumpFolderWithFileEditor(string path, bool resetFocus)
        {
            // For Save / Save As dialog, the default value in file editor is not null and it can cause strange behaviors.
            if (resetFocus && _dialogType == DialogType.SaveOrSaveAs) return false;

            if ((_fileEditor.IsNull || !PInvoke.IsWindow(_fileEditor)) && !GetFileEditor()) return false;
            SetWindowText(_fileEditor, path);

            if (_openButton.IsNull && !GetOpenButton()) return false;
            SendMessageTimeout(
                (nint)_openButton.Value,
                PInvoke.BM_CLICK,
                0,
                0,
                SMTO_ABORTIFHUNG,
                SendMessageTimeoutMs,
                out _);

            return true;
        }

        #endregion

        #endregion
    }

    internal enum DialogType
    {
        Others,
        Open,
        SaveOrSaveAs
    }
}
