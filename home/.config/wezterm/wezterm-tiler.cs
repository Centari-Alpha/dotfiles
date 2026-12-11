// WezTerm Auto-Tiler for Windows
// Automatically tiles newly opened WezTerm windows:
//   1. Primary monitor: Right half -> Left half (whichever side doesn't already have a terminal)
//   2. Secondary monitor (or primary fallback if single-monitor): Quarters in order
//      Top-Right -> Top-Left -> Bottom-Left -> Bottom-Right
//
// Compile with Windows built-in C# compiler:
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /optimize /target:winexe /out:"%USERPROFILE%\.config\wezterm\wezterm-tiler.exe" "%USERPROFILE%\.config\wezterm\wezterm-tiler.cs"

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class WezTermTiler
{
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const uint MONITORINFOF_PRIMARY = 1;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const int SW_RESTORE = 9;
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width { get { return Right - Left; } }
        public int Height { get { return Bottom - Top; } }
        public long Area { get { return (long)Math.Max(0, Width) * Math.Max(0, Height); } }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private sealed class MonitorRect
    {
        public bool IsPrimary;
        public RECT Work;
    }

    private sealed class WindowInfo
    {
        public IntPtr Hwnd;
        public uint Pid;
        public RECT VisibleRect;
    }

    private sealed class Slot
    {
        public string Name;
        public RECT Bounds;
        public bool IsQuarter;
    }

    private static readonly string StateFilePath = Path.Combine(Path.GetTempPath(), "wezterm-tiler-placed.txt");

    [STAThread]
    private static int Main(string[] args)
    {
        // Per-Monitor DPI Awareness v2 so all monitor and window rects are true physical pixels.
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }

        uint targetPid = 0;
        bool debug = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--pid" && i + 1 < args.Length)
            {
                uint.TryParse(args[++i], out targetPid);
            }
            else if (args[i] == "--debug")
            {
                debug = true;
            }
        }

        if (targetPid == 0)
        {
            targetPid = FindAncestorWezTermPid((uint)Process.GetCurrentProcess().Id);
        }

        // Serialize placement so rapidly opening multiple windows never collide on the same slot.
        bool createdNew;
        using (Mutex mutex = new Mutex(false, "Local\\WezTermAutoTilerMutex", out createdNew))
        {
            bool acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(5000);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                {
                    return 1;
                }

                RunPlacement(targetPid, debug);
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }

        return 0;
    }

    private static void RunPlacement(uint targetPid, bool debug)
    {
        Dictionary<long, uint> placed = LoadPlacedState();

        // Wait briefly for the newly created WezTerm window to become visible.
        IntPtr targetHwnd = IntPtr.Zero;
        IntPtr fg = GetForegroundWindow();
        Stopwatch sw = Stopwatch.StartNew();

        while (sw.ElapsedMilliseconds < 2000)
        {
            List<WindowInfo> allWez = EnumerateWezTermWindows();
            List<WindowInfo> candidates = new List<WindowInfo>();

            foreach (WindowInfo w in allWez)
            {
                if ((targetPid == 0 || w.Pid == targetPid) && !placed.ContainsKey(w.Hwnd.ToInt64()))
                {
                    candidates.Add(w);
                }
            }

            if (candidates.Count > 0)
            {
                // Prefer the foreground window if multiple candidates exist; otherwise take the first.
                fg = GetForegroundWindow();
                targetHwnd = candidates[0].Hwnd;
                foreach (WindowInfo c in candidates)
                {
                    if (c.Hwnd == fg)
                    {
                        targetHwnd = c.Hwnd;
                        break;
                    }
                }
                break;
            }

            Thread.Sleep(20);
        }

        if (targetHwnd == IntPtr.Zero)
        {
            return;
        }

        List<Slot> slots = BuildSlots();
        if (slots.Count == 0)
        {
            return;
        }

        // Collect all OTHER visible, unminimized, uncloaked WezTerm windows across all processes.
        List<WindowInfo> otherWindows = new List<WindowInfo>();
        foreach (WindowInfo w in EnumerateWezTermWindows())
        {
            if (w.Hwnd != targetHwnd)
            {
                otherWindows.Add(w);
            }
        }

        Slot chosen = ChooseSlot(slots, otherWindows);
        PlaceWindow(targetHwnd, chosen.Bounds);

        // Give WezTerm a brief moment to settle initial sizing, then re-verify exact alignment once.
        Thread.Sleep(60);
        if (IsWindow(targetHwnd))
        {
            RECT current = GetVisibleRect(targetHwnd);
            if (Math.Abs(current.Left - chosen.Bounds.Left) > 2 ||
                Math.Abs(current.Top - chosen.Bounds.Top) > 2 ||
                Math.Abs(current.Right - chosen.Bounds.Right) > 2 ||
                Math.Abs(current.Bottom - chosen.Bounds.Bottom) > 2)
            {
                PlaceWindow(targetHwnd, chosen.Bounds);
            }
        }

        uint placedPid = targetPid;
        if (placedPid == 0)
        {
            GetWindowThreadProcessId(targetHwnd, out placedPid);
        }
        placed[targetHwnd.ToInt64()] = placedPid;
        SavePlacedState(placed);

        if (debug)
        {
            string logPath = Path.Combine(Path.GetTempPath(), "wezterm-tiler-debug.log");
            File.AppendAllText(logPath, string.Format(
                "[{0:HH:mm:ss.fff}] PID={1} HWND=0x{2:X} Others={3} -> {4} ({5},{6},{7},{8}){9}",
                DateTime.Now, targetPid, targetHwnd.ToInt64(), otherWindows.Count, chosen.Name,
                chosen.Bounds.Left, chosen.Bounds.Top, chosen.Bounds.Right, chosen.Bounds.Bottom,
                Environment.NewLine));
        }
    }

    private static List<Slot> BuildSlots()
    {
        List<MonitorRect> monitors = new List<MonitorRect>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data) =>
        {
            MONITORINFO mi = new MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            if (GetMonitorInfo(hMon, ref mi))
            {
                monitors.Add(new MonitorRect
                {
                    IsPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0,
                    Work = mi.rcWork
                });
            }
            return true;
        }, IntPtr.Zero);

        if (monitors.Count == 0)
        {
            return new List<Slot>();
        }

        MonitorRect primary = monitors[0];
        List<MonitorRect> secondaries = new List<MonitorRect>();
        foreach (MonitorRect m in monitors)
        {
            if (m.IsPrimary)
            {
                primary = m;
            }
            else
            {
                secondaries.Add(m);
            }
        }

        secondaries.Sort((a, b) =>
        {
            int c = a.Work.Left.CompareTo(b.Work.Left);
            return c != 0 ? c : a.Work.Top.CompareTo(b.Work.Top);
        });

        RECT p = primary.Work;
        int pMidX = p.Left + p.Width / 2;

        // Quarters go on the secondary monitor when connected, otherwise fall back to primary.
        RECT q = secondaries.Count > 0 ? secondaries[0].Work : p;
        int qMidX = q.Left + q.Width / 2;
        int qMidY = q.Top + q.Height / 2;

        return new List<Slot>
        {
            // 1. Primary Right Half -> 2. Primary Left Half
            new Slot { Name = "Primary-Right", IsQuarter = false, Bounds = new RECT { Left = pMidX, Top = p.Top, Right = p.Right, Bottom = p.Bottom } },
            new Slot { Name = "Primary-Left",  IsQuarter = false, Bounds = new RECT { Left = p.Left, Top = p.Top, Right = pMidX,   Bottom = p.Bottom } },
            // 3-6. Secondary (or fallback) Quarters: TR -> TL -> BL -> BR
            new Slot { Name = "Quarter-TR", IsQuarter = true, Bounds = new RECT { Left = qMidX,  Top = q.Top,   Right = q.Right, Bottom = qMidY    } },
            new Slot { Name = "Quarter-TL", IsQuarter = true, Bounds = new RECT { Left = q.Left, Top = q.Top,   Right = qMidX,   Bottom = qMidY    } },
            new Slot { Name = "Quarter-BL", IsQuarter = true, Bounds = new RECT { Left = q.Left, Top = qMidY,   Right = qMidX,   Bottom = q.Bottom } },
            new Slot { Name = "Quarter-BR", IsQuarter = true, Bounds = new RECT { Left = qMidX,  Top = qMidY,   Right = q.Right, Bottom = q.Bottom } },
        };
    }

    private static Slot ChooseSlot(List<Slot> slots, List<WindowInfo> otherWindows)
    {
        int[] counts = new int[slots.Count];

        for (int i = 0; i < slots.Count; i++)
        {
            RECT slotRect = slots[i].Bounds;
            long slotArea = slotRect.Area;
            if (slotArea <= 0) continue;

            foreach (WindowInfo w in otherWindows)
            {
                if (WindowOccupiesSlot(w.VisibleRect, slotRect, slotArea))
                {
                    counts[i]++;
                }
            }
        }

        // First pick the highest-priority completely empty slot.
        for (int i = 0; i < slots.Count; i++)
        {
            if (counts[i] == 0)
            {
                return slots[i];
            }
        }

        // If all 6 slots are already occupied, cycle through quarters by fewest windows (TR -> TL -> BL -> BR).
        int bestIdx = 0;
        int bestCount = int.MaxValue;
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i].IsQuarter && counts[i] < bestCount)
            {
                bestCount = counts[i];
                bestIdx = i;
            }
        }
        return slots[bestIdx];
    }

    private static bool WindowOccupiesSlot(RECT win, RECT slot, long slotArea)
    {
        int cx = win.Left + win.Width / 2;
        int cy = win.Top + win.Height / 2;
        if (cx >= slot.Left && cx < slot.Right && cy >= slot.Top && cy < slot.Bottom)
        {
            return true;
        }

        // Also count large overlaps (e.g., a maximized terminal covering both halves of a monitor).
        int ix1 = Math.Max(win.Left, slot.Left);
        int iy1 = Math.Max(win.Top, slot.Top);
        int ix2 = Math.Min(win.Right, slot.Right);
        int iy2 = Math.Min(win.Bottom, slot.Bottom);
        if (ix2 > ix1 && iy2 > iy1)
        {
            long interArea = (long)(ix2 - ix1) * (iy2 - iy1);
            if (interArea * 100 >= slotArea * 45)
            {
                return true;
            }
        }

        return false;
    }

    private static void PlaceWindow(IntPtr hWnd, RECT target)
    {
        if (IsZoomed(hWnd) || IsIconic(hWnd))
        {
            ShowWindow(hWnd, SW_RESTORE);
        }

        // Pass 1: Move/resize using current invisible DWM border offsets.
        ApplyWithDwmCompensation(hWnd, target);

        // Pass 2: Re-measure in case crossing monitors changed DPI or frame border thickness.
        RECT ef = GetVisibleRect(hWnd);
        if (Math.Abs(ef.Left - target.Left) > 1 ||
            Math.Abs(ef.Top - target.Top) > 1 ||
            Math.Abs(ef.Right - target.Right) > 1 ||
            Math.Abs(ef.Bottom - target.Bottom) > 1)
        {
            ApplyWithDwmCompensation(hWnd, target);
        }
    }

    private static void ApplyWithDwmCompensation(IntPtr hWnd, RECT target)
    {
        RECT wr;
        if (!GetWindowRect(hWnd, out wr))
        {
            return;
        }

        RECT ef = GetVisibleRect(hWnd);
        int padLeft = ef.Left - wr.Left;
        int padTop = ef.Top - wr.Top;
        int padRight = wr.Right - ef.Right;
        int padBottom = wr.Bottom - ef.Bottom;

        // Guard against pathological DWM values on freshly initializing windows.
        if (padLeft < 0 || padLeft > 40) padLeft = 0;
        if (padTop < 0 || padTop > 40) padTop = 0;
        if (padRight < 0 || padRight > 40) padRight = 0;
        if (padBottom < 0 || padBottom > 40) padBottom = 0;

        int winX = target.Left - padLeft;
        int winY = target.Top - padTop;
        int winW = target.Width + padLeft + padRight;
        int winH = target.Height + padTop + padBottom;

        SetWindowPos(hWnd, IntPtr.Zero, winX, winY, winW, winH, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private static RECT GetVisibleRect(IntPtr hWnd)
    {
        RECT ef;
        if (DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out ef, Marshal.SizeOf(typeof(RECT))) == 0 &&
            ef.Width > 0 && ef.Height > 0)
        {
            return ef;
        }

        RECT wr;
        GetWindowRect(hWnd, out wr);
        return wr;
    }

    private static List<WindowInfo> EnumerateWezTermWindows()
    {
        List<WindowInfo> result = new List<WindowInfo>();
        Dictionary<uint, bool> pidCache = new Dictionary<uint, bool>();

        EnumWindows((IntPtr hWnd, IntPtr lParam) =>
        {
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd))
            {
                return true;
            }

            int cloaked = 0;
            if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                return true;
            }

            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            if (pid == 0)
            {
                return true;
            }

            bool isWez;
            if (!pidCache.TryGetValue(pid, out isWez))
            {
                isWez = IsWezTermGuiProcess(pid);
                pidCache[pid] = isWez;
            }

            if (!isWez)
            {
                return true;
            }

            RECT vis = GetVisibleRect(hWnd);
            if (vis.Width < 100 || vis.Height < 100)
            {
                return true;
            }

            result.Add(new WindowInfo
            {
                Hwnd = hWnd,
                Pid = pid,
                VisibleRect = vis
            });
            return true;
        }, IntPtr.Zero);

        return result;
    }

    private static bool IsWezTermGuiProcess(uint pid)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            StringBuilder sb = new StringBuilder(512);
            uint size = (uint)sb.Capacity;
            if (!QueryFullProcessImageName(hProc, 0, sb, ref size))
            {
                return false;
            }
            string fileName = Path.GetFileName(sb.ToString());
            return string.Equals(fileName, "wezterm-gui.exe", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static uint FindAncestorWezTermPid(uint startPid)
    {
        uint cur = startPid;
        for (int depth = 0; depth < 6; depth++)
        {
            uint parent = GetParentProcessId(cur);
            if (parent == 0 || parent == cur)
            {
                break;
            }
            if (IsWezTermGuiProcess(parent))
            {
                return parent;
            }
            cur = parent;
        }
        return 0;
    }

    private static uint GetParentProcessId(uint pid)
    {
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
        {
            return 0;
        }

        try
        {
            PROCESSENTRY32 pe = new PROCESSENTRY32();
            pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
            if (Process32First(snap, ref pe))
            {
                do
                {
                    if (pe.th32ProcessID == pid)
                    {
                        return pe.th32ParentProcessID;
                    }
                } while (Process32Next(snap, ref pe));
            }
        }
        finally
        {
            CloseHandle(snap);
        }

        return 0;
    }

    private static Dictionary<long, uint> LoadPlacedState()
    {
        Dictionary<long, uint> map = new Dictionary<long, uint>();
        if (!File.Exists(StateFilePath))
        {
            return map;
        }

        try
        {
            string[] lines = File.ReadAllLines(StateFilePath);
            foreach (string line in lines)
            {
                string[] parts = line.Split(',');
                if (parts.Length != 2) continue;

                long hwndVal;
                uint storedPid;
                if (!long.TryParse(parts[0], out hwndVal) || !uint.TryParse(parts[1], out storedPid))
                {
                    continue;
                }

                IntPtr hWnd = new IntPtr(hwndVal);
                if (!IsWindow(hWnd))
                {
                    continue;
                }

                uint livePid;
                GetWindowThreadProcessId(hWnd, out livePid);
                if (livePid == storedPid && IsWezTermGuiProcess(livePid))
                {
                    map[hwndVal] = storedPid;
                }
            }
        }
        catch { }

        return map;
    }

    private static void SavePlacedState(Dictionary<long, uint> map)
    {
        try
        {
            List<string> lines = new List<string>();
            foreach (KeyValuePair<long, uint> kv in map)
            {
                lines.Add(kv.Key + "," + kv.Value);
            }
            File.WriteAllLines(StateFilePath, lines.ToArray());
        }
        catch { }
    }
}
