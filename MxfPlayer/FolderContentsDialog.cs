using System;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MxfPlayer
{
    // Native Explorer dialog; the extra button selects the displayed folder,
    // independently of the highlighted file or subfolder.
    public sealed class FolderContentsDialog : IDisposable
    {
        private const uint SelectCurrentFolderId = 1001;
        private const int Cancelled = unchecked((int)0x800704C7);
        private IFileDialog? _dialog;
        private DialogLayoutWindow? _layoutWindow;
        public string SelectedPath { get; private set; } = "";
        private readonly string _initialPath;

        public FolderContentsDialog(string initialPath) => _initialPath = initialPath;

        public DialogResult ShowDialog(IWin32Window owner)
        {
            _dialog = (IFileDialog)new FileOpenDialog();
            uint cookie = 0;
            bool advised = false;
            var events = new DialogEvents(this);
            try
            {
                _dialog.GetOptions(out uint options);
                _dialog.SetOptions(options | 0x40 | 0x800 | 0x1000 | 0x10000000); // filesystem, path/file exist, no recent entry
                _dialog.SetTitle("選擇資料夾：可瀏覽全部檔案，按「選擇目前資料夾」確認");
                _dialog.SetFileTypes(1, new[] { new FilterSpec { Name = "所有檔案", Spec = "*.*" } });
                if (Directory.Exists(_initialPath))
                {
                    Guid iid = typeof(IShellItem).GUID;
                    SHCreateItemFromParsingName(_initialPath, IntPtr.Zero, ref iid, out var folder);
                    try { _dialog.SetFolder(folder); }
                    finally { Marshal.ReleaseComObject(folder); }
                }
                ((IFileDialogCustomize)_dialog).AddPushButton(SelectCurrentFolderId, "選擇目前資料夾");
                _dialog.Advise(events, out cookie);
                advised = true;
                int result = _dialog.Show(owner.Handle);
                if (result == Cancelled) return DialogResult.Cancel;
                Marshal.ThrowExceptionForHR(result);
                return string.IsNullOrEmpty(SelectedPath) ? DialogResult.Cancel : DialogResult.OK;
            }
            finally
            {
                if (advised) _dialog.Unadvise(cookie);
                GC.KeepAlive(events);
                Dispose();
            }
        }

        private void AttachLayout(IFileDialog dialog)
        {
            ((IOleWindow)dialog).GetWindow(out IntPtr window);
            if (_layoutWindow == null && window != IntPtr.Zero)
                _layoutWindow = new DialogLayoutWindow(window, dialog);
            AlignFolderButtons(dialog);
        }

        private sealed class DialogLayoutWindow : NativeWindow
        {
            private readonly IFileDialog _dialog;
            private bool _arranging;
            public DialogLayoutWindow(IntPtr window, IFileDialog dialog)
            {
                _dialog = dialog;
                AssignHandle(window);
            }
            public void Detach()
            {
                if (Handle != IntPtr.Zero) ReleaseHandle();
            }
            protected override void WndProc(ref Message message)
            {
                int id = message.Msg;
                base.WndProc(ref message);
                // Run after Windows finishes its own resize layout, in the same
                // message dispatch, rather than racing it with a polling timer.
                if (Handle == IntPtr.Zero || _arranging ||
                    id is not (0x0005 or 0x0047 or 0x02E0)) return;
                _arranging = true;
                try { AlignFolderButtons(_dialog); }
                finally { _arranging = false; }
            }
        }

        private static void AlignFolderButtons(IFileDialog dialog)
        {
            ((IOleWindow)dialog).GetWindow(out IntPtr window);
            IntPtr select = IntPtr.Zero;
            EnumChildWindows(window, (child, _) =>
            {
                var text = new StringBuilder(128);
                GetWindowText(child, text, text.Capacity);
                if (text.ToString().Replace("&", "") != "選擇目前資料夾") return true;
                select = child;
                return false;
            }, IntPtr.Zero);
            IntPtr cancel = GetDlgItem(window, 2);
            if (select == IntPtr.Zero || cancel == IntPtr.Zero) return;
            if (!GetWindowRect(select, out var selectBounds) ||
                !GetWindowRect(cancel, out var cancelBounds) ||
                !GetClientRect(window, out var clientBounds)) return;
            double scale = GetDpiForWindow(window) / 96.0;
            int gap = (int)Math.Round(8 * scale);
            int margin = (int)Math.Round(12 * scale);
            int selectWidth = selectBounds.Right - selectBounds.Left;
            int cancelWidth = cancelBounds.Right - cancelBounds.Left;
            int height = Math.Max(selectBounds.Bottom - selectBounds.Top, cancelBounds.Bottom - cancelBounds.Top);
            var corner = new NativePoint { X = clientBounds.Right - margin, Y = clientBounds.Bottom - margin };
            ClientToScreen(window, ref corner);
            MoveButton(cancel, corner.X - cancelWidth, corner.Y - height, cancelWidth, height);
            MoveButton(select, corner.X - cancelWidth - gap - selectWidth, corner.Y - height, selectWidth, height);
        }

        private static void MoveButton(IntPtr button, int x, int y, int width, int height)
        {
            if (GetWindowRect(button, out var current) && current.Left == x && current.Top == y &&
                current.Right - current.Left == width && current.Bottom - current.Top == height) return;
            var point = new NativePoint { X = x, Y = y };
            ScreenToClient(GetParent(button), ref point);
            SetWindowPos(button, IntPtr.Zero, point.X, point.Y, width, height, 0x14);
        }

        private static string GetPath(IShellItem item)
        {
            item.GetDisplayName(0x80058000, out IntPtr value); // SIGDN_FILESYSPATH
            try { return Marshal.PtrToStringUni(value) ?? ""; }
            finally { Marshal.FreeCoTaskMem(value); }
        }

        public void Dispose()
        {
            _layoutWindow?.Detach();
            _layoutWindow = null;
            if (_dialog == null) return;
            Marshal.ReleaseComObject(_dialog);
            _dialog = null;
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        public sealed class DialogEvents : IFileDialogEvents, IFileDialogControlEvents
        {
            private readonly FolderContentsDialog _owner;
            public DialogEvents(FolderContentsDialog owner) => _owner = owner;
            // Files are preview-only here; only our folder button confirms.
            public int OnFileOk(IFileDialog dialog) => 1;

            private static void HideFileConfirmation(IFileDialog dialog)
            {
                ((IOleWindow)dialog).GetWindow(out IntPtr window);
                IntPtr button = GetDlgItem(window, 1); // standard IDOK
                if (button != IntPtr.Zero) ShowWindow(button, 0);
            }

            public int OnButtonClicked(IFileDialogCustomize customize, uint id)
            {
                if (id != SelectCurrentFolderId) return 0;
                try
                {
                    _owner._dialog!.GetFolder(out var folder);
                    try { _owner.SelectedPath = GetPath(folder); }
                    finally { Marshal.ReleaseComObject(folder); }
                    if (Directory.Exists(_owner.SelectedPath)) _owner._dialog.Close(0);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("無法選擇目前資料夾：" + ex.Message);
                }
                return 0;
            }
            public int OnFolderChanging(IFileDialog dialog, IShellItem folder) => 0;
            public int OnFolderChange(IFileDialog dialog)
            {
                HideFileConfirmation(dialog);
                _owner.AttachLayout(dialog);
                return 0;
            }
            public int OnSelectionChange(IFileDialog dialog)
            {
                HideFileConfirmation(dialog);
                _owner.AttachLayout(dialog);
                return 0;
            }
            public int OnShareViolation(IFileDialog dialog, IShellItem item, out uint response) { response = 0; return 0; }
            public int OnTypeChange(IFileDialog dialog) => 0;
            public int OnOverwrite(IFileDialog dialog, IShellItem item, out uint response) { response = 0; return 0; }
            public int OnItemSelected(IFileDialogCustomize customize, uint control, uint item) => 0;
            public int OnCheckButtonToggled(IFileDialogCustomize customize, uint control, [MarshalAs(UnmanagedType.Bool)] bool value) => 0;
            public int OnControlActivating(IFileDialogCustomize customize, uint control) => 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X, Y; }
        private delegate bool EnumWindowCallback(IntPtr window, IntPtr parameter);
        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumWindowCallback callback, IntPtr parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr window, out NativeRect bounds);
        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr window, ref NativePoint point);
        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDlgItem(IntPtr dialog, int id);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr window, int command);

        [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IOleWindow
        {
            void GetWindow(out IntPtr window);
            void ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enterMode);
        }

        [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
        private class FileOpenDialog { }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct FilterSpec
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string Name;
            [MarshalAs(UnmanagedType.LPWStr)] public string Spec;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, out IShellItem item);

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IShellItem
        {
            void BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid iid, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint kind, out IntPtr name);
            void GetAttributes(uint mask, out uint attributes);
            void Compare(IShellItem other, uint hint, out int order);
        }
        // Include inherited IModalWindow.Show first to preserve native vtable order.
        [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] FilterSpec[] filters);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IFileDialogEvents events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem folder);
            void SetFolder(IShellItem folder);
            void GetFolder(out IShellItem folder);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName(out IntPtr name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void GetResult(out IShellItem item);
            void AddPlace(IShellItem item, uint location);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
            void Close(int result);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr filter);
        }
        [ComImport, Guid("E6FDD21A-163F-4975-9C8C-A69F1BA37034"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IFileDialogCustomize
        {
            void EnableOpenDropDown(uint id);
            void AddMenu(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
            void AddPushButton(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
        }
        [ComVisible(true), Guid("973510DB-7D7F-452B-8975-74A85828D354"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IFileDialogEvents
        {
            [PreserveSig] int OnFileOk(IFileDialog dialog);
            [PreserveSig] int OnFolderChanging(IFileDialog dialog, IShellItem folder);
            [PreserveSig] int OnFolderChange(IFileDialog dialog);
            [PreserveSig] int OnSelectionChange(IFileDialog dialog);
            [PreserveSig] int OnShareViolation(IFileDialog dialog, IShellItem item, out uint response);
            [PreserveSig] int OnTypeChange(IFileDialog dialog);
            [PreserveSig] int OnOverwrite(IFileDialog dialog, IShellItem item, out uint response);
        }
        [ComVisible(true), Guid("36116642-D713-4B97-9B83-7484A9D00433"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IFileDialogControlEvents
        {
            [PreserveSig] int OnItemSelected(IFileDialogCustomize customize, uint control, uint item);
            [PreserveSig] int OnButtonClicked(IFileDialogCustomize customize, uint control);
            [PreserveSig] int OnCheckButtonToggled(IFileDialogCustomize customize, uint control, [MarshalAs(UnmanagedType.Bool)] bool value);
            [PreserveSig] int OnControlActivating(IFileDialogCustomize customize, uint control);
        }
    }
}
