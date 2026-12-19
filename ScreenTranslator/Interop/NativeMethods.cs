using System.Runtime.InteropServices;

namespace ScreenTranslator.Interop;

internal static class NativeMethods
{
  internal const int WH_MOUSE_LL = 14;
  internal const int WH_KEYBOARD_LL = 13;
  internal const int WM_LBUTTONDOWN = 0x0201;
  internal const int WM_LBUTTONUP = 0x0202;
  internal const int WM_MBUTTONDOWN = 0x0207;
  internal const int WM_MBUTTONUP = 0x0208;
  internal const int WM_RBUTTONDOWN = 0x0204;
  internal const int WM_RBUTTONUP = 0x0205;
  internal const int WM_MOUSEWHEEL = 0x020A;
  internal const int WM_MOUSEHWHEEL = 0x020E;

  internal const int WM_KEYDOWN = 0x0100;
  internal const int WM_KEYUP = 0x0101;
  internal const int WM_SYSKEYDOWN = 0x0104;
  internal const int WM_SYSKEYUP = 0x0105;
  internal const int WM_CLIPBOARDUPDATE = 0x031D;
  internal const int WM_ERASEBKGND = 0x0014;
  internal const int VK_LBUTTON = 0x01;
  internal const int VK_RBUTTON = 0x02;

  internal const int GWL_EXSTYLE = -20;
  internal const int WS_EX_TOOLWINDOW = 0x00000080;
  internal const int WS_EX_NOACTIVATE = 0x08000000;
  internal const int WS_EX_TRANSPARENT = 0x00000020;
  internal const int RGN_DIFF = 4;
  internal const int CURSOR_SHOWING = 0x00000001;
  internal const int DI_NORMAL = 0x0003;
  internal const int IDC_ARROW = 32512;
  internal const int IDC_IBEAM = 32513;
  internal const int IDC_HAND = 32649;

  internal const uint SWP_NOACTIVATE = 0x0010;
  internal const uint SWP_FRAMECHANGED = 0x0020;
  internal const uint SWP_NOSIZE = 0x0001;
  internal const uint SWP_NOMOVE = 0x0002;
  internal const uint SWP_NOZORDER = 0x0004;
  internal const uint SWP_SHOWWINDOW = 0x0040;

  internal const int SM_SWAPBUTTON = 23;
  internal const int SM_CXSMICON = 49;
  internal const int SM_CYSMICON = 50;
  internal const int SM_XVIRTUALSCREEN = 76;
  internal const int SM_YVIRTUALSCREEN = 77;
  internal const int SM_CXVIRTUALSCREEN = 78;
  internal const int SM_CYVIRTUALSCREEN = 79;
  internal const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
  internal const int MDT_EFFECTIVE_DPI = 0;

  internal static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);
  internal static readonly IntPtr HWND_MESSAGE = new(-3);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool SetProcessDpiAwarenessContext(IntPtr value);

  [DllImport("user32.dll")]
  internal static extern int GetSystemMetrics(int nIndex);

  [DllImport("user32.dll")]
  internal static extern short GetAsyncKeyState(int key);

  [DllImport("user32.dll")]
  internal static extern uint GetDpiForWindow(IntPtr hwnd);

  [DllImport("user32.dll")]
  internal static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);

  [DllImport("shcore.dll")]
  internal static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

  [DllImport("user32.dll")]
  internal static extern bool GetCursorPos(out POINT lpPoint);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool GetCursorInfo(ref CURSORINFO pci);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool DrawIconEx(
    IntPtr hdc,
    int xLeft,
    int yTop,
    IntPtr hIcon,
    int cxWidth,
    int cyWidth,
    uint istepIfAniCur,
    IntPtr hbrFlickerFreeDraw,
    int diFlags);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool DestroyIcon(IntPtr hIcon);

  [DllImport("user32.dll")]
  internal static extern bool SetCursorPos(int X, int Y);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool AddClipboardFormatListener(IntPtr hwnd);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

  [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
  private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

  [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
  private static extern IntPtr GetWindowLongPtr32(IntPtr hWnd, int nIndex);

  internal static int GetWindowLong(IntPtr hWnd, int nIndex)
  {
    return (int)(IntPtr.Size == 8
      ? GetWindowLongPtr64(hWnd, nIndex)
      : GetWindowLongPtr32(hWnd, nIndex));
  }

  [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
  private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

  [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
  private static extern IntPtr SetWindowLongPtr32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

  internal static int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong)
  {
    return (int)(IntPtr.Size == 8
      ? SetWindowLongPtr64(hWnd, nIndex, new IntPtr(dwNewLong))
      : SetWindowLongPtr32(hWnd, nIndex, new IntPtr(dwNewLong)));
  }

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool SetWindowPos(
    IntPtr hWnd,
    IntPtr hWndInsertAfter,
    int X,
    int Y,
    int cx,
    int cy,
    uint uFlags);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

  [DllImport("gdi32.dll", SetLastError = true)]
  internal static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

  [DllImport("gdi32.dll", SetLastError = true)]
  internal static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

  [DllImport("gdi32.dll", SetLastError = true)]
  internal static extern bool DeleteObject(IntPtr hObject);

  internal const uint SRCCOPY = 0x00CC0020;
  internal const uint DIB_RGB_COLORS = 0;
  internal const uint BI_RGB = 0;
  internal const uint PAGE_READWRITE = 0x04;
  internal static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern IntPtr GetDC(IntPtr hWnd);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

  [DllImport("gdi32.dll", SetLastError = true)]
  internal static extern IntPtr CreateCompatibleDC(IntPtr hdc);

  [DllImport("gdi32.dll", SetLastError = true)]
  internal static extern bool DeleteDC(IntPtr hdc);

  [DllImport("gdi32.dll", SetLastError = true)]
  internal static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

  [DllImport("gdi32.dll", SetLastError = true)]
  internal static extern bool BitBlt(
    IntPtr hdcDest,
    int xDest,
    int yDest,
    int width,
    int height,
    IntPtr hdcSrc,
    int xSrc,
    int ySrc,
    uint rop);

  [DllImport("gdi32.dll")]
  internal static extern bool GdiFlush();

  [DllImport("gdi32.dll", SetLastError = true)]
  internal static extern IntPtr CreateDIBSection(
    IntPtr hdc,
    ref BITMAPINFO pbmi,
    uint usage,
    out IntPtr ppvBits,
    IntPtr hSection,
    uint offset);

  [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
  internal static extern IntPtr CreateFileMapping(
    IntPtr hFile,
    IntPtr lpFileMappingAttributes,
    uint flProtect,
    uint dwMaximumSizeHigh,
    uint dwMaximumSizeLow,
    string? lpName);

  [DllImport("kernel32.dll", SetLastError = true)]
  internal static extern bool CloseHandle(IntPtr hObject);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

  [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
  internal static extern IntPtr GetWindowFromPoint(POINT point);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool IsWindowVisible(IntPtr hwnd);

  [DllImport("user32.dll")]
  internal static extern IntPtr GetWindow(IntPtr hwnd, uint command);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);

  [DllImport("user32.dll")]
  internal static extern IntPtr ChildWindowFromPointEx(IntPtr parent, POINT point, uint flags);

  [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
  internal static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

  [DllImport("user32.dll")]
  internal static extern bool SetForegroundWindow(IntPtr hWnd);

  [DllImport("user32.dll")]
  internal static extern IntPtr GetForegroundWindow();

  [DllImport("user32.dll")]
  internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

  [DllImport("user32.dll")]
  internal static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

  internal delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int objectId, int childId, uint threadId, uint eventTime);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback, uint processId, uint threadId, uint flags);

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  internal static extern bool UnhookWinEvent(IntPtr hook);

  // Windows 10 2004+ (build 19041): excludes window from screen capture.
  internal const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

  // Windows 11 (build 22000+): DWM transitions, cloaking, window bounds, caption color & corner preference.
  internal const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
  internal const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
  internal const int DWMWA_CLOAK = 13;
  internal const int DWMWA_CLOAKED = 14;
  internal const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
  internal const int DWMWCP_DONOTROUND = 1;
  internal const int DWMWA_CAPTION_COLOR = 35;

  internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

  [DllImport("user32.dll")]
  internal static extern bool IsIconic(IntPtr hWnd);

  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  internal static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

  [DllImport("dwmapi.dll")]
  internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

  [DllImport("dwmapi.dll")]
  internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

  [DllImport("dwmapi.dll")]
  internal static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

  [DllImport("dwmapi.dll")]
  internal static extern int DwmFlush();

  internal delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

  internal delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool UnhookWindowsHookEx(IntPtr hhk);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

  internal const int INPUT_KEYBOARD = 1;
  internal const int INPUT_MOUSE = 0;
  internal const uint KEYEVENTF_KEYUP = 0x0002;
  internal const uint MOUSEEVENTF_WHEEL = 0x0800;
  internal const uint VK_PRIOR = 0x21;
  internal const uint VK_NEXT = 0x22;
  internal const uint VK_SPACE = 0x20;
  internal const uint VK_ESCAPE = 0x1B;
  internal const uint VK_UP = 0x26;
  internal const uint VK_DOWN = 0x28;
  internal const uint VK_CONTROL = 0x11;
  internal const uint VK_C = 0x43;

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

  [DllImport("user32.dll")]
  internal static extern uint GetClipboardSequenceNumber();

  internal const uint CF_UNICODETEXT = 13;
  internal const uint GMEM_MOVEABLE = 0x0002;

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool OpenClipboard(IntPtr hWndNewOwner);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool CloseClipboard();

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern bool EmptyClipboard();

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

  [DllImport("user32.dll", SetLastError = true)]
  internal static extern IntPtr GetClipboardData(uint uFormat);

  [DllImport("user32.dll")]
  internal static extern bool IsClipboardFormatAvailable(uint format);

  [DllImport("kernel32.dll", SetLastError = true)]
  internal static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

  [DllImport("kernel32.dll", SetLastError = true)]
  internal static extern IntPtr GlobalLock(IntPtr hMem);

  [DllImport("kernel32.dll", SetLastError = true)]
  internal static extern bool GlobalUnlock(IntPtr hMem);

  [DllImport("kernel32.dll", SetLastError = true)]
  internal static extern IntPtr GlobalFree(IntPtr hMem);

  [StructLayout(LayoutKind.Sequential)]
  internal struct POINT
  {
    public int X;
    public int Y;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct RECT
  {
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct CURSORINFO
  {
    public int cbSize;
    public int flags;
    public IntPtr hCursor;
    public POINT ptScreenPos;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct ICONINFO
  {
    [MarshalAs(UnmanagedType.Bool)]
    public bool fIcon;
    public uint xHotspot;
    public uint yHotspot;
    public IntPtr hbmMask;
    public IntPtr hbmColor;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct MSLLHOOKSTRUCT
  {
    public POINT pt;
    public uint mouseData;
    public uint flags;
    public uint time;
    public IntPtr dwExtraInfo;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct KBDLLHOOKSTRUCT
  {
    public uint vkCode;
    public uint scanCode;
    public uint flags;
    public uint time;
    public IntPtr dwExtraInfo;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct INPUT
  {
    public uint type;
    public INPUTUNION u;
  }

  [StructLayout(LayoutKind.Explicit)]
  internal struct INPUTUNION
  {
    [FieldOffset(0)]
    public KEYBDINPUT ki;
    [FieldOffset(0)]
    public MOUSEINPUT mi;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct MOUSEINPUT
  {
    public int dx;
    public int dy;
    public uint mouseData;
    public uint dwFlags;
    public uint time;
    public IntPtr dwExtraInfo;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct KEYBDINPUT
  {
    public ushort wVk;
    public ushort wScan;
    public uint dwFlags;
    public uint time;
    public IntPtr dwExtraInfo;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct BITMAPINFOHEADER
  {
    public uint biSize;
    public int biWidth;
    public int biHeight;
    public ushort biPlanes;
    public ushort biBitCount;
    public uint biCompression;
    public uint biSizeImage;
    public int biXPelsPerMeter;
    public int biYPelsPerMeter;
    public uint biClrUsed;
    public uint biClrImportant;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct BITMAPINFO
  {
    public BITMAPINFOHEADER bmiHeader;
    public uint bmiColors;
  }
}
