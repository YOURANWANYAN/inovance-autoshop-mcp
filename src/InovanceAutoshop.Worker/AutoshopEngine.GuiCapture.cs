using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace InovanceAutoshop.Worker;

// capture_ladder: renders a Ladder POU in a real AutoShop GUI window on a private, invisible
// Win32 desktop (CreateDesktop + CreateProcess lpDesktop), captures the window with
// PrintWindow(PW_RENDERFULLCONTENT) and writes a PNG. The project is copied to a temp folder
// first, so the source project is never opened, locked or modified by the GUI.
// Flow inside the hidden desktop:
//   CreateProcess(AutoShop.exe "<copy>.hcp") -> wait main frame -> resize -> find project tree
//   -> expand tree -> type-ahead select target POU (WM_CHAR) -> double-click its visible row
//   -> optional scroll (top / bottom / page:N) -> PrintWindow -> PNG -> TerminateProcess.
public sealed unsafe partial class AutoshopEngine
{
    private const string CaptureLadderAction = "capture_ladder";

    // --- Win32 constants ---
    private const uint TVM_EXPAND = 0x1102;
    private const uint TVM_GETNEXTITEM = 0x110A;
    private const uint TVM_SELECTITEM = 0x110B;
    private const uint TVM_ENSUREVISIBLE = 0x1114;
    private const uint TVM_GETITEMHEIGHT = 0x111C;
    private const int TVE_EXPAND = 2;
    private const int TVGN_ROOT = 0;
    private const int TVGN_NEXT = 1;
    private const int TVGN_CHILD = 4;
    private const int TVGN_FIRSTVISIBLE = 5;
    private const int TVGN_NEXTVISIBLE = 6;
    private const int TVGN_CARET = 9;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_VSCROLL = 0x0115;
    private const int SB_PAGEDOWN = 3;
    private const int SB_TOP = 6;
    private const int SB_BOTTOM = 7;
    private const int SW_RESTORE = 9;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint PW_RENDERFULLCONTENT = 2;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint DESKTOP_ALL_ACCESS = 0x01FF;

    private delegate bool EnumWindowsDelegate(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int L, T, R, B;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string lpszDesktop, IntPtr hDevice, IntPtr pDevmode, int dwFlags, uint dwDesiredAccess, IntPtr lpsaSecurity);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);
    [DllImport("user32.dll")]
    private static extern bool EnumDesktopWindows(IntPtr hDesktop, EnumWindowsDelegate lpfn, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsDelegate lpfn, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder sb, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder sb, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? appName, StringBuilder cmdLine, IntPtr procAttr, IntPtr threadAttr,
        bool inheritHandles, uint creationFlags, IntPtr env, string? currentDir, ref STARTUPINFOW si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr hProcess, uint exitCode);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private sealed class GuiCaptureTask
    {
        public string PouName { get; set; } = "";
        public string Scroll { get; set; } = "top";
        public string OutPng { get; set; } = "";
        public bool UseDefaultOutPng { get; set; }
    }

    private sealed class GuiCaptureShot
    {
        public string PouName { get; set; } = "";
        public bool Ok { get; set; }
        public string? PngPath { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public long Bytes { get; set; }
        public string? OpenedPou { get; set; }
        public string? Scroll { get; set; }
        public string? Warning { get; set; }
        public string? Error { get; set; }
    }

    // ------------------------------------------------------------------ helpers

    private static int GetIntArg(JsonElement args, string prop, int defaultValue)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(prop, out JsonElement v)) return defaultValue;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n2)) return n2;
        return defaultValue;
    }

    private static string WindowText(IntPtr h)
    {
        var sb = new StringBuilder(512);
        GetWindowTextW(h, sb, 512);
        return sb.ToString();
    }

    private static string WindowClass(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassNameW(h, sb, 256);
        return sb.ToString();
    }

    private static IntPtr GuiSend(IntPtr h, uint msg, long wParam, long lParam)
    {
        if (SendMessageTimeoutW(h, msg, (IntPtr)wParam, (IntPtr)lParam, SMTO_ABORTIFHUNG, 4000, out IntPtr res) == IntPtr.Zero)
            return IntPtr.Zero;
        return res;
    }

    private static string MdiChildText(IntPtr main)
    {
        IntPtr client = IntPtr.Zero;
        EnumChildWindows(main, (h, l) =>
        {
            if (WindowClass(h) == "MDIClient") { client = h; return false; }
            return true;
        }, IntPtr.Zero);
        string name = "";
        if (client != IntPtr.Zero)
        {
            EnumChildWindows(client, (h, l) =>
            {
                if (IsWindowVisible(h))
                {
                    string t = WindowText(h);
                    if (t.Length > 0) { name = t; return false; }
                }
                return true;
            }, IntPtr.Zero);
        }
        return name;
    }

    private static IntPtr FindVisibleChildByClass(IntPtr parent, string classSubstring, bool exact = false)
    {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(parent, (h, l) =>
        {
            if (!IsWindowVisible(h)) return true;
            string c = WindowClass(h);
            bool hit = exact ? c.Equals(classSubstring, StringComparison.OrdinalIgnoreCase)
                             : c.IndexOf(classSubstring, StringComparison.OrdinalIgnoreCase) >= 0;
            if (hit) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static IntPtr FindMainFrameOnDesktop(IntPtr desktop)
    {
        IntPtr main = IntPtr.Zero;
        EnumDesktopWindows(desktop, (h, l) =>
        {
            string t = WindowText(h);
            if (t.StartsWith("AutoShop", StringComparison.OrdinalIgnoreCase) && t.Contains(" - [", StringComparison.Ordinal))
                main = h;
            return true;
        }, IntPtr.Zero);
        return main;
    }

    private static void DismissBlockingDialogs(IntPtr desktop, IntPtr main)
    {
        try
        {
            if (IsWindowEnabled(main)) return;
            EnumDesktopWindows(desktop, (h, l) =>
            {
                if (IsWindowVisible(h) && WindowClass(h) == "#32770")
                    PostMessageW(h, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }

    // ------------------------------------------------------------------ tree / POU opening

    private static List<IntPtr> ExpandAndCollectTreeItems(IntPtr tree)
    {
        var items = new List<IntPtr>();
        var stack = new Stack<IntPtr>();
        var visited = new HashSet<long>();
        IntPtr root = GuiSend(tree, TVM_GETNEXTITEM, TVGN_ROOT, 0);
        if (root != IntPtr.Zero) stack.Push(root);
        while (stack.Count > 0)
        {
            IntPtr it = stack.Pop();
            if (!visited.Add(it.ToInt64())) continue;
            items.Add(it);
            GuiSend(tree, TVM_EXPAND, TVE_EXPAND, it.ToInt64());
            IntPtr child = GuiSend(tree, TVM_GETNEXTITEM, TVGN_CHILD, it.ToInt64());
            if (child != IntPtr.Zero) stack.Push(child);
            IntPtr next = GuiSend(tree, TVM_GETNEXTITEM, TVGN_NEXT, it.ToInt64());
            if (next != IntPtr.Zero) stack.Push(next);
        }
        return items;
    }

    private static int FindVisibleRowOf(IntPtr tree, IntPtr item)
    {
        if (item == IntPtr.Zero) return -1;
        IntPtr cur = GuiSend(tree, TVM_GETNEXTITEM, TVGN_FIRSTVISIBLE, 0);
        for (int row = 0; cur != IntPtr.Zero && row < 250; row++)
        {
            if (cur == item) return row;
            cur = GuiSend(tree, TVM_GETNEXTITEM, TVGN_NEXTVISIBLE, cur.ToInt64());
        }
        return -1;
    }

    private static void DoubleClickTreeRow(IntPtr tree, int x, int y)
    {
        IntPtr lp = (IntPtr)((y << 16) | (x & 0xFFFF));
        GuiSend(tree, WM_LBUTTONDOWN, 1, lp.ToInt64());
        GuiSend(tree, WM_LBUTTONUP, 0, lp.ToInt64());
        Thread.Sleep(40);
        GuiSend(tree, WM_LBUTTONDBLCLK, 1, lp.ToInt64());
        GuiSend(tree, WM_LBUTTONUP, 0, lp.ToInt64());
    }

    private static bool WaitMdiEquals(IntPtr desktop, IntPtr main, string pouName, int timeoutMs, out string current)
    {
        string mdi = "";
        int waited = 0;
        while (waited <= timeoutMs)
        {
            mdi = MdiChildText(main);
            if (string.Equals(mdi, pouName, StringComparison.OrdinalIgnoreCase)) { current = mdi; return true; }
            if (!IsWindowEnabled(main)) DismissBlockingDialogs(desktop, main);
            Thread.Sleep(100);
            waited += 100;
        }
        current = mdi;
        return string.Equals(mdi, pouName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TypeAheadOpenPou(IntPtr desktop, IntPtr main, IntPtr tree, string pouName, int treeW, int itemHeight, out string mdi)
    {
        // Start search from the tree root so the type-ahead scan is deterministic.
        IntPtr root = GuiSend(tree, TVM_GETNEXTITEM, TVGN_ROOT, 0);
        if (root != IntPtr.Zero)
        {
            GuiSend(tree, TVM_SELECTITEM, TVGN_CARET, root.ToInt64());
            Thread.Sleep(60);
        }
        foreach (char ch in pouName)
        {
            GuiSend(tree, WM_CHAR, ch, 1);
            Thread.Sleep(55);
        }
        Thread.Sleep(200);
        IntPtr caret = GuiSend(tree, TVM_GETNEXTITEM, TVGN_CARET, 0);
        int row = FindVisibleRowOf(tree, caret);
        if (row < 0)
        {
            mdi = MdiChildText(main);
            return false;
        }
        DoubleClickTreeRow(tree, Math.Max(10, treeW - 12), row * itemHeight + itemHeight / 2);
        return WaitMdiEquals(desktop, main, pouName, 5000, out mdi);
    }

    private static bool BruteForceOpenPou(IntPtr desktop, IntPtr main, IntPtr tree, string pouName, int treeW, int itemHeight, out string mdi, out string? warning)
    {
        // Fallback when the name is not a unique type-ahead prefix: expand everything, then
        // double-click each item row until the MDI document title matches the POU name.
        warning = "type-ahead lookup did not land on the target POU; used full tree scan fallback";
        List<IntPtr> items = ExpandAndCollectTreeItems(tree);
        IntPtr root = GuiSend(tree, TVM_GETNEXTITEM, TVGN_ROOT, 0);
        foreach (IntPtr h in items)
        {
            GuiSend(tree, TVM_ENSUREVISIBLE, 0, h.ToInt64());
            Thread.Sleep(20);
            int row = FindVisibleRowOf(tree, h);
            if (row < 0) continue;
            IntPtr caret = GuiSend(tree, TVM_GETNEXTITEM, TVGN_CARET, 0);
            if (caret == h && root != IntPtr.Zero && root != h)
            {
                GuiSend(tree, TVM_SELECTITEM, TVGN_CARET, root.ToInt64());
                Thread.Sleep(15);
            }
            DoubleClickTreeRow(tree, Math.Max(10, treeW - 12), row * itemHeight + itemHeight / 2);
            string cur = "";
            int waited = 0;
            while (waited < 700)
            {
                cur = MdiChildText(main);
                if (string.Equals(cur, pouName, StringComparison.OrdinalIgnoreCase)) { mdi = cur; return true; }
                if (!IsWindowEnabled(main)) DismissBlockingDialogs(desktop, main);
                Thread.Sleep(60);
                waited += 60;
            }
        }
        mdi = MdiChildText(main);
        return string.Equals(mdi, pouName, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ scroll / capture

    private static void ApplyCaptureScroll(IntPtr main, string scroll)
    {
        if (scroll == "none") return;
        IntPtr view = FindVisibleChildByClass(main, "FrameOrView");
        if (view == IntPtr.Zero) return;
        if (scroll == "top")
        {
            GuiSend(view, WM_VSCROLL, SB_TOP, 0);
            Thread.Sleep(300);
        }
        else if (scroll == "bottom")
        {
            GuiSend(view, WM_VSCROLL, SB_BOTTOM, 0);
            Thread.Sleep(700);
        }
        else if (scroll.StartsWith("page:", StringComparison.Ordinal))
        {
            int n = int.Parse(scroll[5..], CultureInfo.InvariantCulture);
            GuiSend(view, WM_VSCROLL, SB_TOP, 0);
            Thread.Sleep(500);
            for (int i = 0; i < n; i++)
            {
                GuiSend(view, WM_VSCROLL, SB_PAGEDOWN, 0);
                Thread.Sleep(200);
            }
            Thread.Sleep(500);
        }
    }

    private static byte[]? CaptureWindowPng(IntPtr hwnd, out int width, out int height)
    {
        width = height = 0;
        if (!GetWindowRect(hwnd, out RECT r)) return null;
        int w = Math.Max(1, r.R - r.L), h = Math.Max(1, r.B - r.T);
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = h, // bottom-up
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };
        IntPtr dib = CreateDIBSection(memDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || bits == IntPtr.Zero)
        {
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
            return null;
        }
        IntPtr old = SelectObject(memDc, dib);
        bool ok = PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT);
        if (!ok) PrintWindow(hwnd, memDc, 0);
        byte[]? png = null;
        try
        {
            byte[] raw = new byte[w * h * 4];
            Marshal.Copy(bits, raw, 0, raw.Length);
            png = EncodePngFromBgraBottomUp(raw, w, h);
            width = w;
            height = h;
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(dib);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
        return png;
    }

    // ------------------------------------------------------------------ core session

    private List<GuiCaptureShot> RunGuiCapture(string sourceProjectDir, string hcpFileName, List<GuiCaptureTask> tasks,
        int winW, int winH, int timeoutSeconds, string projectStem, out string? fatalError)
    {
        fatalError = null;
        var shots = new List<GuiCaptureShot>();
        string tempRoot = Path.Combine(Path.GetTempPath(), "InovanceAutoshopMcp", "gui_capture",
            DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..8]);
        string projCopy = Path.Combine(tempRoot, "project");
        IntPtr desktop = IntPtr.Zero;
        PROCESS_INFORMATION pi = default;
        bool started = false;
        try
        {
            try
            {
                Directory.CreateDirectory(tempRoot);
                CopyDirectoryRecursive(sourceProjectDir, projCopy);
            }
            catch (Exception ex)
            {
                fatalError = $"E_COPY_FAILED: could not copy project to temp folder (is AutoShop holding an exclusive lock on it?): {ex.Message}";
                return MarkAllFailed(tasks, shots, fatalError);
            }
            string hcpCopy = Path.Combine(projCopy, hcpFileName);
            if (!File.Exists(hcpCopy))
            {
                fatalError = "E_HCP_MISSING: copied project does not contain " + hcpFileName;
                return MarkAllFailed(tasks, shots, fatalError);
            }
            string exe = Path.Combine(AutoShopDir, "AutoShop.exe");
            if (!File.Exists(exe))
            {
                fatalError = "E_AUTOSHOP_MISSING: AutoShop.exe not found in " + AutoShopDir;
                return MarkAllFailed(tasks, shots, fatalError);
            }

            string deskName = "InovanceCapture_" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..6];
            desktop = CreateDesktopW(deskName, IntPtr.Zero, IntPtr.Zero, 0, DESKTOP_ALL_ACCESS, IntPtr.Zero);
            if (desktop == IntPtr.Zero)
            {
                fatalError = "E_DESKTOP_FAILED: CreateDesktop failed (win32=" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ")";
                return MarkAllFailed(tasks, shots, fatalError);
            }

            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), lpDesktop = deskName };
            var cmd = new StringBuilder("\"" + exe + "\" \"" + hcpCopy + "\"");
            if (!CreateProcessW(exe, cmd, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, AutoShopDir, ref si, out pi))
            {
                fatalError = "E_LAUNCH_FAILED: CreateProcess(AutoShop.exe) failed (win32=" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ")";
                return MarkAllFailed(tasks, shots, fatalError);
            }
            started = true;

            IntPtr main = IntPtr.Zero;
            int waitedMs = 0;
            int timeoutMs = timeoutSeconds * 1000;
            while (waitedMs < timeoutMs && main == IntPtr.Zero)
            {
                Thread.Sleep(500);
                waitedMs += 500;
                main = FindMainFrameOnDesktop(desktop);
                if (main == IntPtr.Zero && WaitForSingleObject(pi.hProcess, 0) == 0)
                {
                    fatalError = "E_PROCESS_EXITED: AutoShop.exe exited before opening the project (another AutoShop instance may be blocking a second launch, or a startup dialog appeared).";
                    return MarkAllFailed(tasks, shots, fatalError);
                }
            }
            if (main == IntPtr.Zero)
            {
                fatalError = $"E_TIMEOUT: AutoShop window with project '{hcpFileName}' did not appear within {timeoutSeconds}s.";
                return MarkAllFailed(tasks, shots, fatalError);
            }
            Thread.Sleep(1000);
            ShowWindow(main, SW_RESTORE);
            Thread.Sleep(250);
            SetWindowPos(main, IntPtr.Zero, 0, 0, winW, winH, SWP_NOZORDER | SWP_SHOWWINDOW);
            Thread.Sleep(700);

            IntPtr tree = FindVisibleChildByClass(main, "SysTreeView32", exact: true);
            if (tree == IntPtr.Zero)
            {
                fatalError = "E_TREE_NOT_FOUND: project tree (SysTreeView32) not found in AutoShop main window.";
                return MarkAllFailed(tasks, shots, fatalError);
            }
            ExpandAndCollectTreeItems(tree);
            int itemH = (int)GuiSend(tree, TVM_GETITEMHEIGHT, 0, 0);
            if (itemH <= 0) itemH = 20;
            GetClientRect(tree, out RECT cr);
            int treeW = cr.R - cr.L;
            if (treeW < 30) treeW = 180;

            // focus the tree with a single click on the first visible row
            IntPtr lp0 = (IntPtr)(((itemH / 2) << 16) | ((Math.Max(10, treeW - 10)) & 0xFFFF));
            GuiSend(tree, WM_LBUTTONDOWN, 1, lp0.ToInt64());
            GuiSend(tree, WM_LBUTTONUP, 0, lp0.ToInt64());
            Thread.Sleep(150);

            foreach (GuiCaptureTask t in tasks)
            {
                var shot = new GuiCaptureShot { PouName = t.PouName, Scroll = t.Scroll };
                shots.Add(shot);
                try
                {
                    string mdi = "";
                    bool opened = TypeAheadOpenPou(desktop, main, tree, t.PouName, treeW, itemH, out mdi);
                    if (!opened)
                    {
                        string? fallbackWarning;
                        opened = BruteForceOpenPou(desktop, main, tree, t.PouName, treeW, itemH, out mdi, out fallbackWarning);
                        if (opened) shot.Warning = fallbackWarning;
                        ExpandAndCollectTreeItems(tree); // expand-all again in case brute-force collapsed things
                    }
                    shot.OpenedPou = mdi;
                    if (!opened)
                    {
                        shot.Error = $"E_POU_NOT_OPENED: double-clicking the tree could not open '{t.PouName}' (current document={mdi}).";
                        continue;
                    }
                    Thread.Sleep(600);
                    ApplyCaptureScroll(main, t.Scroll);
                    string outPng = t.OutPng;
                    if (t.UseDefaultOutPng || string.IsNullOrWhiteSpace(outPng))
                        outPng = DefaultCapturePngPath(projectStem, t.PouName);
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPng))!);
                    byte[]? png = CaptureWindowPng(main, out int w, out int h);
                    if (png == null || png.Length == 0)
                    {
                        shot.Error = "E_CAPTURE_FAILED: PrintWindow returned no pixels.";
                        continue;
                    }
                    File.WriteAllBytes(outPng, png);
                    shot.Ok = true;
                    shot.PngPath = Path.GetFullPath(outPng);
                    shot.Width = w;
                    shot.Height = h;
                    shot.Bytes = png.Length;
                }
                catch (Exception ex)
                {
                    shot.Error = "E_CAPTURE_EXCEPTION: " + ex.Message;
                }
            }
            return shots;
        }
        finally
        {
            if (started)
            {
                try { TerminateProcess(pi.hProcess, 0); } catch { }
                try { WaitForSingleObject(pi.hProcess, 3000); } catch { }
                try { CloseHandle(pi.hThread); } catch { }
                try { CloseHandle(pi.hProcess); } catch { }
            }
            if (desktop != IntPtr.Zero)
            {
                try { CloseDesktop(desktop); } catch { }
            }
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); break; }
                catch { Thread.Sleep(250); }
            }
        }
    }

    private static List<GuiCaptureShot> MarkAllFailed(List<GuiCaptureTask> tasks, List<GuiCaptureShot> shots, string error)
    {
        foreach (GuiCaptureTask t in tasks)
            shots.Add(new GuiCaptureShot { PouName = t.PouName, Scroll = t.Scroll, Error = error });
        return shots;
    }

    // ------------------------------------------------------------------ worker action

    private object HandleCaptureLadder(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string pouName = (GetStr(args, "pouName") ?? "MAIN").Trim();
        if (string.IsNullOrWhiteSpace(pouName)) pouName = "MAIN";
        string? outPngArg = GetStr(args, "outputPng");
        string scroll = NormalizeCaptureScroll(GetStr(args, "scroll"));
        int winW = Math.Clamp(GetIntArg(args, "windowWidth", 1600), 640, 3840);
        int winH = Math.Clamp(GetIntArg(args, "windowHeight", 1000), 480, 2160);
        int timeout = Math.Clamp(GetIntArg(args, "timeoutSeconds", 30), 5, 120);
        var sw = Stopwatch.StartNew();

        ProjectWorkspaceContext ws = HcppContainer.ResolveReadOnly(projectPath);
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        var peuNames = new List<string>();
        foreach (var rec in HcpProjectXml.GetFileRecords(doc))
        {
            if (!string.IsNullOrWhiteSpace(rec.Caption) && !peuNames.Contains(rec.Caption, StringComparer.OrdinalIgnoreCase))
                peuNames.Add(rec.Caption);
        }
        if (!peuNames.Contains(pouName, StringComparer.OrdinalIgnoreCase))
        {
            return new
            {
                ok = false, action = CaptureLadderAction, errorCode = "E_POU_NOT_FOUND",
                error = $"POU '{pouName}' not found in project '{ws.ProjectName}'.",
                availablePous = peuNames.Take(25).ToArray()
            };
        }

        var task = new GuiCaptureTask
        {
            PouName = pouName,
            Scroll = scroll,
            OutPng = string.IsNullOrWhiteSpace(outPngArg) ? "" : Path.GetFullPath(outPngArg!),
            UseDefaultOutPng = string.IsNullOrWhiteSpace(outPngArg)
        };
        var shots = RunGuiCapture(ws.ProjectDir, Path.GetFileName(ws.HcpPath), [task], winW, winH, timeout, ws.ProjectName, out string? fatalError);
        GuiCaptureShot shot = shots[0];
        sw.Stop();
        object? result = shot.Ok ? new
        {
            pouName = shot.PouName,
            openedPou = shot.OpenedPou,
            pngPath = shot.PngPath,
            width = shot.Width,
            height = shot.Height,
            bytes = shot.Bytes,
            scroll = shot.Scroll,
            warning = shot.Warning
        } : null;
        return new
        {
            ok = shot.Ok,
            action = CaptureLadderAction,
            projectPath,
            hcpPath = ws.HcpPath,
            pouName,
            scroll,
            pngPath = shot.PngPath,
            width = shot.Width,
            height = shot.Height,
            bytes = shot.Bytes,
            openedPou = shot.OpenedPou,
            warning = shot.Warning,
            errorCode = shot.Ok ? null : (fatalError != null ? fatalError.Split(':')[0] : (shot.Error ?? "E_CAPTURE_FAILED").Split(':')[0]),
            error = shot.Ok ? null : (shot.Error ?? fatalError),
            elapsedMs = sw.ElapsedMilliseconds,
            result
        };
    }
}
