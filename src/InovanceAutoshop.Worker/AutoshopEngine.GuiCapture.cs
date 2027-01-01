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
// first, so the source project is never opened, locked or modified by the GUI. Explicit outputPng
// targets are validated BEFORE any GUI work starts (CheckCaptureOutputPath): .png only, outside
// the source project directory (links/junctions resolved), existing files require overwrite=true
// and are backed up before an atomic replace.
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
    private const int SB_LINEDOWN = 1;
    private const int SB_PAGEDOWN = 3;
    private const int SB_TOP = 6;
    private const int SB_BOTTOM = 7;
    private const int SB_VERT = 1;
    private const uint SIF_ALL = 0x17;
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
    private struct SCROLLINFO
    {
        public uint cbSize, fMask;
        public int nMin, nMax, nPage, nPos, nTrackPos;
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
    private static extern bool GetScrollInfo(IntPtr hWnd, int nBar, ref SCROLLINFO si);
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
        public string Crop { get; set; } = "window";
        public string OutPng { get; set; } = "";
        public bool UseDefaultOutPng { get; set; }
    }

    private sealed class GuiCaptureShot
    {
        public string PouName { get; set; } = "";
        public string Scroll { get; set; } = "top";
        public string Crop { get; set; } = "window";
        public bool Ok { get; set; }
        public string? PngPath { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public long Bytes { get; set; }
        public string? OpenedPou { get; set; }
        public Dictionary<string, object?>? ScrollInfo { get; set; }
        public string? Warning { get; set; }
        public string? Error { get; set; }
        public bool Overwritten { get; set; }
        public string? BackupPath { get; set; }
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

    private static void DismissBlockingDialogs(IntPtr desktop, IntPtr main, List<string> dialogLog)
    {
        try
        {
            if (IsWindowEnabled(main)) return;
            EnumDesktopWindows(desktop, (h, l) =>
            {
                if (IsWindowVisible(h) && WindowClass(h) == "#32770")
                {
                    string title = WindowText(h).Trim();
                    string body = FirstChildText(h);
                    string label = (title.Length > 0 ? title : "(untitled dialog)")
                        + (body.Length > 0 ? ": " + body : "");
                    if (!dialogLog.Contains(label)) dialogLog.Add(label);
                    PostMessageW(h, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }

    private static string FirstChildText(IntPtr dlg)
    {
        string acc = "";
        int count = 0;
        EnumChildWindows(dlg, (h, l) =>
        {
            if (count >= 3) return false;
            if (IsWindowVisible(h) && WindowClass(h) == "Static")
            {
                string t = WindowText(h).Trim();
                if (t.Length > 0)
                {
                    acc += (acc.Length > 0 ? " | " : "") + t;
                    count++;
                }
            }
            return true;
        }, IntPtr.Zero);
        if (acc.Length > 160) acc = acc[..160] + "...";
        return acc;
    }

    private static string? CombineWarnings(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a)) return string.IsNullOrWhiteSpace(b) ? null : b;
        if (string.IsNullOrWhiteSpace(b)) return a;
        return a + "; " + b;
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

    private static bool WaitMdiEquals(IntPtr desktop, IntPtr main, string pouName, int timeoutMs, List<string> dialogLog, out string current)
    {
        string mdi = "";
        int waited = 0;
        while (waited <= timeoutMs)
        {
            mdi = MdiChildText(main);
            if (string.Equals(mdi, pouName, StringComparison.OrdinalIgnoreCase)) { current = mdi; return true; }
            if (!IsWindowEnabled(main)) DismissBlockingDialogs(desktop, main, dialogLog);
            Thread.Sleep(80);
            waited += 80;
        }
        current = mdi;
        return string.Equals(mdi, pouName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TypeAheadOpenPou(IntPtr desktop, IntPtr main, IntPtr tree, string pouName, int treeW, int itemHeight, List<string> dialogLog, out string mdi)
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
        return WaitMdiEquals(desktop, main, pouName, 5000, dialogLog, out mdi);
    }

    private static bool BruteForceOpenPou(IntPtr desktop, IntPtr main, IntPtr tree, string pouName, int treeW, int itemHeight, List<string> dialogLog, out string mdi, out string? warning)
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
                if (!IsWindowEnabled(main)) DismissBlockingDialogs(desktop, main, dialogLog);
                Thread.Sleep(60);
                waited += 60;
            }
        }
        mdi = MdiChildText(main);
        return string.Equals(mdi, pouName, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ scroll / capture

    private sealed class GuiScrollOutcome
    {
        public Dictionary<string, object?>? Info;
        public string? Warning;
    }

    // Scrolls the ladder view to the requested position using the view's real scrollbar range
    // (GetScrollInfo) so 'bottom' never overshoots into blank space and the caller gets the
    // resulting position back. Falls back to classic WM_VSCROLL commands if the view reports
    // no scroll information.
    private static int ReadScrollPos(IntPtr view, out SCROLLINFO si)
    {
        si = new SCROLLINFO { cbSize = (uint)Marshal.SizeOf<SCROLLINFO>(), fMask = SIF_ALL };
        GetScrollInfo(view, SB_VERT, ref si);
        return si.nPos;
    }

    // Moves the ladder view to 'target' using only real WM_VSCROLL commands (SB_TOP then
    // page/line steps), reading the scrollbar position back after every step so the result
    // is exact regardless of how the view interprets scroll codes. The iteration bound and
    // the overall wall-clock deadline (CaptureScrollDeadline) together bound worst-case time;
    // hitting either leaves the view at the last settled position.
    private static int ScrollViewTo(IntPtr view, int target, out SCROLLINFO finalSi, out bool deadlineHit)
    {
        deadlineHit = false;
        target = Math.Max(0, target);
        var clock = Stopwatch.StartNew();
        int deadlineMs = CaptureScrollDeadline.ResolveMs();
        GuiSend(view, WM_VSCROLL, SB_TOP, 0);
        Thread.Sleep(60);
        ReadScrollPos(view, out SCROLLINFO si);
        for (int i = 0; i < 4000 && si.nPos < target; i++)
        {
            if (clock.ElapsedMilliseconds >= deadlineMs)
            {
                deadlineHit = true;
                break;
            }
            int remain = target - si.nPos;
            long page = Math.Max(1, si.nPage);
            long primary = remain >= page ? SB_PAGEDOWN : SB_LINEDOWN;
            long secondary = primary == SB_PAGEDOWN ? SB_LINEDOWN : SB_PAGEDOWN;
            int before = si.nPos;
            GuiSend(view, WM_VSCROLL, primary, 0);
            ReadScrollPos(view, out si);
            if (si.nPos == before)
            {
                GuiSend(view, WM_VSCROLL, secondary, 0);
                ReadScrollPos(view, out si);
                if (si.nPos == before) break; // view cannot move further
            }
        }
        finalSi = si;
        return si.nPos;
    }

    private static GuiScrollOutcome ApplyCaptureScroll(IntPtr main, string scroll)
    {
        var outcome = new GuiScrollOutcome();
        if (scroll == "none") return outcome;
        IntPtr view = FindVisibleChildByClass(main, "FrameOrView");
        if (view == IntPtr.Zero)
        {
            outcome.Warning = "ladder view (FrameOrView) not found; scroll skipped";
            return outcome;
        }
        var si = new SCROLLINFO { cbSize = (uint)Marshal.SizeOf<SCROLLINFO>(), fMask = SIF_ALL };
        bool got = GetScrollInfo(view, SB_VERT, ref si);
        if (!got || si.nMax <= si.nMin || si.nPage <= 0)
        {
            // No usable scrollbar info: legacy message based scrolling, reported as unsupported.
            if (scroll == "top") { GuiSend(view, WM_VSCROLL, SB_TOP, 0); Thread.Sleep(300); }
            else if (scroll == "bottom") { GuiSend(view, WM_VSCROLL, SB_BOTTOM, 0); Thread.Sleep(700); }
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
            outcome.Info = new Dictionary<string, object?> { ["hasScrollbar"] = false, ["requested"] = scroll };
            outcome.Warning = "vertical scrollbar info unavailable; used legacy scroll commands";
            return outcome;
        }

        int maxScroll = Math.Max(si.nMin, si.nMax - si.nPage + 1);
        int target = si.nPos;
        if (scroll == "top") target = si.nMin;
        else if (scroll == "bottom") target = maxScroll;
        else if (scroll.StartsWith("page:", StringComparison.Ordinal))
        {
            int n = int.Parse(scroll[5..], CultureInfo.InvariantCulture);
            long pos = (long)si.nMin + (long)n * Math.Max(1, si.nPage);
            target = (int)Math.Min((long)maxScroll, pos);
        }
        else if (scroll.StartsWith("ratio:", StringComparison.Ordinal))
        {
            double r = double.Parse(scroll[6..], CultureInfo.InvariantCulture);
            target = si.nMin + (int)Math.Round(maxScroll * r);
        }
        target = Math.Clamp(target, si.nMin, maxScroll);

        int settled = ScrollViewTo(view, target, out SCROLLINFO final, out bool deadlineHit);
        Thread.Sleep(200);

        outcome.Info = new Dictionary<string, object?>
        {
            ["hasScrollbar"] = true,
            ["requested"] = scroll,
            ["target"] = target,
            ["position"] = settled,
            ["min"] = final.nMin,
            ["max"] = final.nMax,
            ["page"] = final.nPage,
            ["maxScroll"] = maxScroll
        };
        if (deadlineHit)
            outcome.Warning = $"scroll deadline ({CaptureScrollDeadline.ResolveMs()} ms) reached; settled at {settled} (requested {target})";
        else if (settled != target)
            outcome.Warning = $"scroll position settled at {settled} (requested {target})";
        return outcome;
    }

    private static byte[]? CaptureWindowPng(IntPtr hwnd, string crop, out int width, out int height, out string? error, out string? warning)
    {
        width = height = 0;
        error = null;
        warning = null;
        if (!GetWindowRect(hwnd, out RECT r)) { error = "E_CAPTURE_FAILED: GetWindowRect failed"; return null; }
        int w = Math.Max(1, r.R - r.L), h = Math.Max(1, r.B - r.T);

        // "ladder" crop: keep only the visible ladder view area, relative to the main window.
        int cropX = 0, cropY = 0, cropW = w, cropH = h;
        if (crop == "ladder")
        {
            IntPtr view = FindVisibleChildByClass(hwnd, "FrameOrView");
            if (view != IntPtr.Zero && GetWindowRect(view, out RECT vr))
            {
                if (ClampCropRect(w, h, vr.L - r.L, vr.T - r.T, vr.R - vr.L, vr.B - vr.T, out int ox, out int oy, out int ow, out int oh))
                {
                    cropX = ox; cropY = oy; cropW = ow; cropH = oh;
                }
                else warning = "ladder view rectangle is empty or outside the window; captured the full window";
            }
            else warning = "ladder view (FrameOrView) not found; captured the full window";
        }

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
            error = "E_CAPTURE_FAILED: CreateDIBSection failed (win32=" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ")";
            return null;
        }
        IntPtr old = SelectObject(memDc, dib);
        bool printed = PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT);
        if (!printed)
        {
            Thread.Sleep(140);
            printed = PrintWindow(hwnd, memDc, 0);
        }
        byte[]? png = null;
        try
        {
            if (!printed)
            {
                error = "E_CAPTURE_FAILED: PrintWindow returned false for the AutoShop window";
                return null;
            }
            byte[] raw = new byte[w * h * 4];
            Marshal.Copy(bits, raw, 0, raw.Length);
            png = EncodePngFromBgraBottomUpCropped(raw, w, h, cropX, cropY, cropW, cropH);
            width = cropW;
            height = cropH;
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
        int winW, int winH, int timeoutSeconds, bool overwrite, string projectStem, out string? fatalError)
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
                Thread.Sleep(200);
                waitedMs += 200;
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

            var dialogLog = new List<string>();
            foreach (GuiCaptureTask t in tasks)
            {
                int dialogsBefore = dialogLog.Count;
                var shot = new GuiCaptureShot { PouName = t.PouName, Scroll = t.Scroll, Crop = t.Crop };
                shots.Add(shot);
                try
                {
                    string mdi = "";
                    bool opened = TypeAheadOpenPou(desktop, main, tree, t.PouName, treeW, itemH, dialogLog, out mdi);
                    if (!opened)
                    {
                        string? fallbackWarning;
                        opened = BruteForceOpenPou(desktop, main, tree, t.PouName, treeW, itemH, dialogLog, out mdi, out fallbackWarning);
                        if (opened) shot.Warning = fallbackWarning;
                        ExpandAndCollectTreeItems(tree); // expand-all again in case brute-force collapsed things
                    }
                    shot.OpenedPou = mdi;
                    if (!opened)
                    {
                        shot.Warning = AppendDialogs(shot.Warning, dialogLog, dialogsBefore);
                        shot.Error = $"E_POU_NOT_OPENED: double-clicking the tree could not open '{t.PouName}' (current document={mdi}).";
                        continue;
                    }
                    Thread.Sleep(450);
                    GuiScrollOutcome so = ApplyCaptureScroll(main, t.Scroll);
                    shot.ScrollInfo = so.Info;
                    if (so.Warning != null) shot.Warning = CombineWarnings(shot.Warning, so.Warning);
                    string outPng = t.OutPng;
                    bool explicitTarget = !t.UseDefaultOutPng && !string.IsNullOrWhiteSpace(outPng);
                    if (!explicitTarget)
                    {
                        outPng = DefaultCapturePngPath(projectStem, t.PouName, CaptureTag(t.Crop, t.Scroll));
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPng))!);
                    }
                    else
                    {
                        // Re-check right before the capture: the target may have appeared or been
                        // replaced while the hidden AutoShop was starting.
                        var outCheck = CheckCaptureOutputPath(outPng, sourceProjectDir, overwrite);
                        if (!outCheck.Ok)
                        {
                            shot.Warning = AppendDialogs(shot.Warning, dialogLog, dialogsBefore);
                            shot.Error = outCheck.Error ?? "INVALID_ARGUMENT: outputPng rejected by the output policy.";
                            continue;
                        }
                        outPng = outCheck.FullPath;
                    }
                    byte[]? png = CaptureWindowPng(main, t.Crop, out int w, out int h, out string? capErr, out string? cropWarn);
                    if (cropWarn != null) shot.Warning = CombineWarnings(shot.Warning, cropWarn);
                    if (png == null || png.Length == 0)
                    {
                        shot.Warning = AppendDialogs(shot.Warning, dialogLog, dialogsBefore);
                        shot.Error = capErr ?? "E_CAPTURE_FAILED: PrintWindow returned no pixels.";
                        continue;
                    }
                    // Temp file + atomic replace; an existing explicit target was already backed up
                    // under the transaction artifact-backups folder (WriteBytes does both).
                    ArtifactWriteResult writeRes = ArtifactOutputs.WriteBytes(new TransactionStore(), outPng, png,
                        overwrite: overwrite || !explicitTarget);
                    if (!writeRes.Ok)
                    {
                        shot.Warning = AppendDialogs(shot.Warning, dialogLog, dialogsBefore);
                        shot.Error = writeRes.Error ?? "ARTIFACT_WRITE_FAILED: could not write the PNG.";
                        continue;
                    }
                    shot.Ok = true;
                    shot.PngPath = Path.GetFullPath(outPng);
                    shot.Overwritten = writeRes.Record.Overwritten;
                    shot.BackupPath = writeRes.Record.BackupPath;
                    shot.Width = w;
                    shot.Height = h;
                    shot.Bytes = png.Length;
                    shot.Warning = AppendDialogs(shot.Warning, dialogLog, dialogsBefore);
                }
                catch (Exception ex)
                {
                    shot.Warning = AppendDialogs(shot.Warning, dialogLog, dialogsBefore);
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

    private static string? AppendDialogs(string? warning, List<string> dialogLog, int fromIndex)
    {
        if (dialogLog.Count <= fromIndex) return warning;
        string closed = "closed unexpected dialog(s): " + string.Join("; ", dialogLog.Skip(fromIndex));
        return CombineWarnings(warning, closed);
    }

    private static string? CaptureTag(string crop, string scroll)
    {
        string tag = (crop == "ladder" ? "ladder_" : "") + (scroll == "top" ? "" : scroll);
        return tag.Length == 0 ? null : tag;
    }

    private static List<GuiCaptureShot> MarkAllFailed(List<GuiCaptureTask> tasks, List<GuiCaptureShot> shots, string error)
    {
        foreach (GuiCaptureTask t in tasks)
            shots.Add(new GuiCaptureShot { PouName = t.PouName, Scroll = t.Scroll, Crop = t.Crop, Error = error });
        return shots;
    }

    // ------------------------------------------------------------------ worker action

    private object BuildShotDto(GuiCaptureShot s, string? fatalError)
    {
        string? err = s.Ok ? null : (s.Error ?? fatalError ?? "E_CAPTURE_FAILED");
        return new
        {
            pouName = s.PouName,
            scroll = s.Scroll,
            crop = s.Crop,
            ok = s.Ok,
            openedPou = s.OpenedPou,
            pngPath = s.PngPath,
            width = s.Width,
            height = s.Height,
            bytes = s.Bytes,
            scrollInfo = s.ScrollInfo,
            warning = s.Warning,
            errorCode = err == null ? null : err.Split(':')[0],
            error = err,
            overwritten = s.Overwritten,
            backupPath = s.BackupPath
        };
    }

    private object HandleCaptureLadder(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string defaultPou = (GetStr(args, "pouName") ?? "MAIN").Trim();
        if (defaultPou.Length == 0) defaultPou = "MAIN";
        string defaultScroll = NormalizeCaptureScroll(GetStr(args, "scroll"));
        string crop = NormalizeCaptureCrop(GetStr(args, "crop"));
        string? outPngArg = GetStr(args, "outputPng");
        bool overwrite = GetBool(args, "overwrite", defaultValue: false);
        int winW = Math.Clamp(GetIntArg(args, "windowWidth", 1600), 640, 3840);
        int winH = Math.Clamp(GetIntArg(args, "windowHeight", 1000), 480, 2160);
        int timeout = Math.Clamp(GetIntArg(args, "timeoutSeconds", 30), 5, 120);
        var sw = Stopwatch.StartNew();

        // Build the shot list: 'shots' (objects) > 'pouNames' (strings) > single 'pouName'.
        var tasks = new List<GuiCaptureTask>();
        JsonElement shotsEl = default, pnsEl = default;
        bool hasShotsArray = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("shots", out shotsEl) && shotsEl.ValueKind == JsonValueKind.Array;
        bool hasPouNamesArray = !hasShotsArray && args.ValueKind == JsonValueKind.Object && args.TryGetProperty("pouNames", out pnsEl) && pnsEl.ValueKind == JsonValueKind.Array;
        if (hasShotsArray)
        {
            int idx = 0;
            foreach (JsonElement item in shotsEl.EnumerateArray())
            {
                idx++;
                if (item.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException($"shots[{idx}] must be an object like {{\"pouName\":\"MAIN\",\"scroll\":\"top\"}}.");
                string? pn = item.TryGetProperty("pouName", out JsonElement pnEl) && pnEl.ValueKind == JsonValueKind.String ? pnEl.GetString() : null;
                string? sc = item.TryGetProperty("scroll", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String ? scEl.GetString() : null;
                string? op = item.TryGetProperty("outputPng", out JsonElement opEl) && opEl.ValueKind == JsonValueKind.String ? opEl.GetString() : null;
                tasks.Add(new GuiCaptureTask
                {
                    PouName = string.IsNullOrWhiteSpace(pn) ? defaultPou : pn!.Trim(),
                    Scroll = string.IsNullOrWhiteSpace(sc) ? defaultScroll : NormalizeCaptureScroll(sc),
                    Crop = crop,
                    OutPng = string.IsNullOrWhiteSpace(op) ? "" : op!.Trim(),
                    UseDefaultOutPng = string.IsNullOrWhiteSpace(op)
                });
            }
        }
        else if (hasPouNamesArray)
        {
            foreach (JsonElement item in pnsEl.EnumerateArray())
            {
                string? pn = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (string.IsNullOrWhiteSpace(pn))
                    throw new ArgumentException("pouNames entries must be non-empty strings.");
                tasks.Add(new GuiCaptureTask
                {
                    PouName = pn!.Trim(),
                    Scroll = defaultScroll,
                    Crop = crop,
                    OutPng = "",
                    UseDefaultOutPng = true
                });
            }
        }
        else
        {
            tasks.Add(new GuiCaptureTask
            {
                PouName = defaultPou,
                Scroll = defaultScroll,
                Crop = crop,
                OutPng = string.IsNullOrWhiteSpace(outPngArg) ? "" : outPngArg!.Trim(),
                UseDefaultOutPng = string.IsNullOrWhiteSpace(outPngArg)
            });
        }
        if (tasks.Count == 0)
        {
            return new
            {
                ok = false, action = CaptureLadderAction, errorCode = "E_EMPTY_SHOTS",
                error = "No shots requested: 'shots'/'pouNames' was empty and no pouName was provided."
            };
        }
        if (tasks.Count > 20)
        {
            return new
            {
                ok = false, action = CaptureLadderAction, errorCode = "E_TOO_MANY_SHOTS",
                error = $"Too many shots requested ({tasks.Count}); at most 20 screenshots per call are supported."
            };
        }
        // A single 'shots' entry still accepts the top-level outputPng as its target.
        if (tasks.Count == 1 && tasks[0].UseDefaultOutPng && !string.IsNullOrWhiteSpace(outPngArg))
        {
            tasks[0].OutPng = outPngArg!.Trim();
            tasks[0].UseDefaultOutPng = false;
        }

        ProjectWorkspaceContext ws = HcppContainer.ResolveReadOnly(projectPath);

        // Validate every explicit output target BEFORE any GUI work (fail-closed: no temp project
        // copy, no AutoShop launch) and require distinct targets so shots cannot overwrite each other.
        var explicitTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GuiCaptureTask t in tasks)
        {
            if (t.UseDefaultOutPng || string.IsNullOrWhiteSpace(t.OutPng)) continue;
            var targetCheck = CheckCaptureOutputPath(t.OutPng, ws.ProjectDir, overwrite);
            if (!targetCheck.Ok)
            {
                return new
                {
                    ok = false, action = CaptureLadderAction, errorCode = targetCheck.Code,
                    error = targetCheck.Error, projectPath, hcpPath = ws.HcpPath
                };
            }
            if (!explicitTargets.Add(targetCheck.FullPath))
            {
                return new
                {
                    ok = false, action = CaptureLadderAction, errorCode = ProjectToolCodes.InvalidArgument,
                    error = $"INVALID_ARGUMENT: duplicate outputPng target '{targetCheck.FullPath}'; every shot needs its own file.",
                    projectPath, hcpPath = ws.HcpPath
                };
            }
            t.OutPng = targetCheck.FullPath;
        }
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        var peuNames = new List<string>();
        foreach (var rec in HcpProjectXml.GetFileRecords(doc))
        {
            if (!string.IsNullOrWhiteSpace(rec.Caption) && !peuNames.Contains(rec.Caption, StringComparer.OrdinalIgnoreCase))
                peuNames.Add(rec.Caption);
        }
        var missing = tasks.Select(t => t.PouName)
            .Where(n => !peuNames.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (missing.Length > 0)
        {
            return new
            {
                ok = false, action = CaptureLadderAction, errorCode = "E_POU_NOT_FOUND",
                error = $"POU(s) not found in project '{ws.ProjectName}': {string.Join(", ", missing)}.",
                missingPous = missing,
                availablePous = peuNames.Take(25).ToArray()
            };
        }
        foreach (GuiCaptureTask t in tasks)
            t.PouName = peuNames.First(n => string.Equals(n, t.PouName, StringComparison.OrdinalIgnoreCase));

        var shots = RunGuiCapture(ws.ProjectDir, Path.GetFileName(ws.HcpPath), tasks, winW, winH, timeout, overwrite, ws.ProjectName, out string? fatalError);
        sw.Stop();
        var shotDtos = new List<object>();
        foreach (GuiCaptureShot s in shots) shotDtos.Add(BuildShotDto(s, fatalError));
        GuiCaptureShot first = shots[0];
        GuiCaptureShot? firstFailed = shots.FirstOrDefault(s => !s.Ok);
        int succeeded = shots.Count(s => s.Ok);
        string? errText = firstFailed == null ? null : (firstFailed.Error ?? fatalError ?? "E_CAPTURE_FAILED");
        return new
        {
            ok = firstFailed == null,
            action = CaptureLadderAction,
            projectPath,
            hcpPath = ws.HcpPath,
            pouName = first.PouName,
            scroll = first.Scroll,
            crop = first.Crop,
            pngPath = first.PngPath,
            width = first.Width,
            height = first.Height,
            bytes = first.Bytes,
            openedPou = first.OpenedPou,
            scrollInfo = first.ScrollInfo,
            warning = first.Warning,
            errorCode = errText == null ? null : errText.Split(':')[0],
            error = errText,
            elapsedMs = sw.ElapsedMilliseconds,
            succeeded,
            failed = shots.Count - succeeded,
            overwritten = first.Overwritten,
            backupPath = first.BackupPath,
            shots = shotDtos,
            result = tasks.Count == 1 ? shotDtos[0] : null
        };
    }
}
