using System.Runtime.InteropServices;

namespace Aura.Core.Interop;

internal static partial class NativeMethods
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DISPLAY_DEVICE
    {
        public uint cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumDisplayDevicesW(string device, uint index, ref DISPLAY_DEVICE display, uint flags);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenProcessToken(IntPtr process, uint access,
        out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);

    // ---------------- user32 ----------------
    [LibraryImport("user32.dll")] internal static partial IntPtr GetForegroundWindow();
    [LibraryImport("user32.dll")] internal static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [LibraryImport("user32.dll")] internal static partial IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetCursorInfo(ref CURSORINFO cursorInfo);
    [LibraryImport("user32.dll")] internal static partial IntPtr CopyIcon(IntPtr icon);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DestroyIcon(IntPtr icon);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetIconInfo(IntPtr icon, out ICONINFO iconInfo);
    [LibraryImport("user32.dll")] internal static partial IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetClientRect(IntPtr hwnd, out RECT rect);
    /// <summary>Прямоугольник окна с тенью; для «на каком мониторе окно» этого хватает.</summary>
    [LibraryImport("user32.dll", EntryPoint = "GetWindowRect")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetWindowRectRaw(IntPtr hwnd, out RECT rect);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ClientToScreen(IntPtr hwnd, ref POINT point);
    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [LibraryImport("user32.dll")] internal static partial IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UnhookWindowsHookEx(IntPtr hhk);
    [LibraryImport("user32.dll")] internal static partial short GetAsyncKeyState(int vKey);
    [LibraryImport("user32.dll")] internal static partial IntPtr GetShellWindow();
    [LibraryImport("user32.dll")] internal static partial IntPtr OpenInputDesktop(uint dwFlags, [MarshalAs(UnmanagedType.Bool)] bool fInherit, uint dwDesiredAccess);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseDesktop(IntPtr hDesktop);
    [LibraryImport("user32.dll", EntryPoint = "GetUserObjectInformationW")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool GetUserObjectInformation(IntPtr hObj, int nIndex, char* pvInfo, uint nLength, out uint lpnLengthNeeded);
    internal const int UOI_NAME = 2;
    internal const uint DESKTOP_READOBJECTS = 0x0001;

    // ---------------- Тождество файла (защита обновления от подмены каталога) ----------------

    /// <summary>
    /// Уникальный идентификатор файла в пределах тома. Пара «том + идентификатор»
    /// не меняется при переименовании ни файла, ни любой папки над ним, поэтому
    /// по ней видно, тот ли это файл, который мы проверяли и держим открытым.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct FILE_ID_INFO
    {
        internal ulong VolumeSerialNumber;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        internal byte[] FileId;
    }

    internal const int FileIdInfo = 18;   // FILE_INFO_BY_HANDLE_CLASS.FileIdInfo

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandleEx(
        IntPtr hFile, int infoClass, out FILE_ID_INFO info, uint size);

    // ---------------- Перечисление окон (снап оверлея выделения) ----------------
    internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindowVisible(IntPtr hWnd);

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsIconic(IntPtr hWnd);

    /// <summary>
    /// Настоящие видимые границы окна. GetWindowRect врёт: у окон с тенью он
    /// возвращает прямоугольник вместе с невидимыми полями, и рамка выделения
    /// оказывается заметно больше самого окна.
    /// </summary>
    [LibraryImport("dwmapi.dll")]
    internal static partial int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);

    internal const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    internal const int DWMWA_CLOAKED = 14;

    /// <summary>Скрытые окна UWP остаются «видимыми» для user32 — их выдаёт только DWM.</summary>
    [LibraryImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    internal static partial int DwmGetWindowAttributeInt(IntPtr hwnd, int attribute, out int value, int size);
    [LibraryImport("user32.dll")]
    internal static partial int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [LibraryImport("user32.dll")] internal static partial IntPtr DispatchMessageW(ref MSG lpMsg);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool TranslateMessage(ref MSG lpMsg);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    // Границы монитора и его масштаб: оверлею выделения области нужно лечь ровно на
    // тот монитор, с которого снят кадр. WPF работает в аппаратно-независимых
    // пикселях, DXGI отдаёт физические — без DPI монитора одно в другое не перевести.
    [StructLayout(LayoutKind.Sequential)]
    internal struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CURSORINFO
    {
        internal int cbSize;
        internal uint flags;
        internal IntPtr hCursor;
        internal POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ICONINFO
    {
        internal int fIcon;
        internal uint xHotspot;
        internal uint yHotspot;
        internal IntPtr hbmMask;
        internal IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAP
    {
        internal int bmType;
        internal int bmWidth;
        internal int bmHeight;
        internal int bmWidthBytes;
        internal ushort bmPlanes;
        internal ushort bmBitsPixel;
        internal IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFOHEADER
    {
        internal uint biSize;
        internal int biWidth;
        internal int biHeight;
        internal ushort biPlanes;
        internal ushort biBitCount;
        internal uint biCompression;
        internal uint biSizeImage;
        internal int biXPelsPerMeter;
        internal int biYPelsPerMeter;
        internal uint biClrUsed;
        internal uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFO
    {
        internal BITMAPINFOHEADER bmiHeader;
        internal uint bmiColors;
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int GetObjectW(IntPtr handle, int size, out BITMAP bitmap);
    [DllImport("gdi32.dll")]
    internal static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeleteObject(IntPtr handle);
    [DllImport("gdi32.dll")]
    internal static extern int GetDIBits(
        IntPtr dc,
        IntPtr bitmap,
        uint startScan,
        uint scanLines,
        [Out] byte[] bits,
        ref BITMAPINFO bitmapInfo,
        uint usage);

    internal const uint CURSOR_SHOWING = 1;
    internal const uint BI_RGB = 0;
    internal const uint DIB_RGB_COLORS = 0;

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    // POINT объявлена ниже, рядом с MINMAXINFO
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetCursorPos(out POINT lpPoint);

    /// <summary>MDT_EFFECTIVE_DPI = 0 — тот масштаб, который видит пользователь.</summary>
    [LibraryImport("shcore.dll")]
    internal static partial int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial int GetWindowLongW(IntPtr hWnd, int nIndex);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetWindowDisplayAffinity(IntPtr hWnd, out uint affinity);
    internal const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetLayeredWindowAttributes(IntPtr hWnd, uint key, byte alpha, uint flags);
    internal const uint LWA_ALPHA = 2;
    [StructLayout(LayoutKind.Sequential)]
    internal struct STYLESTRUCT { public int Old, New; }
    internal const int WM_STYLECHANGING = 0x007c;
    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    // Вывод окна на передний план, когда его просит показать вторая копия приложения:
    // Activate() у скрытого окна оставляет его позади активного (обычно позади игры).
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetForegroundWindow(IntPtr hWnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool BringWindowToTop(IntPtr hWnd);
    [LibraryImport("kernel32.dll")] internal static partial uint GetCurrentThreadId();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);
    internal const int SW_RESTORE = 9;

    [StructLayout(LayoutKind.Sequential)]
    internal struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int ptX; public int ptY; }

    internal delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    internal const int WH_KEYBOARD_LL = 13;
    internal const int WH_MOUSE_LL = 14;
    internal const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101,
                       WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105, WM_QUIT = 0x0012;

    // Кнопки мыши, которые можно назначать на действия. Левой и правой здесь нет
    // намеренно: перехватить их значило бы отобрать у человека мышь.
    internal const int WM_MBUTTONDOWN = 0x0207, WM_XBUTTONDOWN = 0x020B;
    internal const int WM_MBUTTONUP = 0x0208, WM_XBUTTONUP = 0x020C;

    /// <summary>Какая боковая кнопка нажата — лежит в старшем слове mouseData.</summary>
    internal const uint XBUTTON1 = 0x0001, XBUTTON2 = 0x0002;
    internal const uint MONITOR_DEFAULTTOPRIMARY = 1;
    internal const uint MONITOR_DEFAULTTONEAREST = 2;
    internal const uint GA_ROOTOWNER = 3;

    internal const int GWL_EXSTYLE = -20;
    internal const int WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000,
                       WS_EX_TRANSPARENT = 0x00000020, WS_EX_LAYERED = 0x00080000, WS_EX_TOPMOST = 0x00000008;
    internal static readonly IntPtr HWND_TOPMOST = new(-1);
    internal const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    internal struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr dwExtraInfo; }

    /// <summary>
    /// Смещение поля mouseData в MSLLHOOKSTRUCT: перед ним лежит POINT из двух int.
    /// Читаем поле напрямую, а не разбираем структуру целиком — низкоуровневый хук
    /// мыши вызывается на каждое движение, и объект в куче там непозволителен.
    /// </summary>
    internal const int MouseDataOffset = 8;

    // ---------------- субклассинг окна (минимальный размер через WM_GETMINMAXINFO) ----------------
    internal const int GWLP_WNDPROC = -4;
    internal const uint WM_GETMINMAXINFO = 0x0024;

    internal delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MINMAXINFO
    {
        public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    internal static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    internal static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, WndProcDelegate newProc);
    [DllImport("user32.dll")]
    internal static extern IntPtr CallWindowProcW(IntPtr prevProc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    internal static extern uint GetDpiForWindow(IntPtr hWnd);

    // ---------------- GPU-приоритет процесса (как «GPU priority» у OBS) ----------------
    // Под 100% загрузкой GPU игрой наши Blt/Copy/NVENC-команды иначе стоят в общей
    // очереди планировщика — кадры записи опаздывают и дропаются.
    internal const int D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH = 4;
    internal const int D3DKMT_SCHEDULINGPRIORITYCLASS_REALTIME = 5;

    [DllImport("gdi32.dll")]
    internal static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr hProcess, int priorityClass);
    [DllImport("kernel32.dll")]
    internal static extern IntPtr GetCurrentProcess();

    // Режим эффективности (EcoQoS): ProcessPowerThrottling = 4, EXECUTION_SPEED = 1
    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESS_POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetProcessInformation(IntPtr hProcess, int infoClass,
        ref PROCESS_POWER_THROTTLING_STATE info, int size);

    // ---------------- Фоновый режим потока (низкий приоритет ввода-вывода) ----------------
    // THREAD_MODE_BACKGROUND_BEGIN опускает потоку и процессорный приоритет, и приоритет
    // ДИСКОВЫХ операций. Именно это нужно потоку сохранения клипа, пока идёт игра:
    // сотни мегабайт уходят на диск «по остаточному принципу» и не отбирают ввод-вывод
    // у игры. Обычный ThreadPriority.BelowNormal на дисковую очередь не влияет.
    internal const int THREAD_MODE_BACKGROUND_BEGIN = 0x00010000;
    internal const int THREAD_MODE_BACKGROUND_END = 0x00020000;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetThreadPriority(IntPtr hThread, int nPriority);
    [DllImport("kernel32.dll")]
    internal static extern IntPtr GetCurrentThread();

    // ---------------- winmm (разрешение системного таймера) ----------------
    // Без timeBeginPeriod(1) Thread.Sleep квантуется по 15.6 мс — аудио-микшер и
    // конвейер записи получают рваный темп (так же делают OBS/ShadowPlay).
    [LibraryImport("winmm.dll")] internal static partial uint timeBeginPeriod(uint uPeriod);
    [LibraryImport("winmm.dll")] internal static partial uint timeEndPeriod(uint uPeriod);

    // ---------------- display (текущий режим экрана: разрешение + герцовка) ----------------
    internal const int ENUM_CURRENT_SETTINGS = -1;
    /// <summary>
    /// Режим, сохранённый в реестре, то есть выбранный пользователем для рабочего
    /// стола. Игра, переключающая экран на время полноэкранного режима, делает это
    /// через ChangeDisplaySettings без записи в реестр, поэтому здесь её режим не
    /// виден — ровно то, что нужно.
    /// </summary>
    internal const int ENUM_REGISTRY_SETTINGS = -2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    // ---------------- dwmapi ----------------
    // ГЛАВНЫЙ фикс белой рамки уведомления: DWMWA_BORDER_COLOR = DWMWA_COLOR_NONE
    internal const int DWMWA_BORDER_COLOR = 34;
    internal const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    internal const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;
    internal const int DWMWCP_ROUND = 2;

    [LibraryImport("dwmapi.dll")]
    internal static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint value, int size);
    [LibraryImport("dwmapi.dll")]
    internal static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [StructLayout(LayoutKind.Sequential)]
    internal struct MARGINS { public int Left, Right, Top, Bottom; }
    [LibraryImport("dwmapi.dll")]
    internal static partial int DwmExtendFrameIntoClientArea(IntPtr hwnd, in MARGINS margins);

    // ---------------- combase (WinRT activation) ----------------
    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int WindowsCreateString(string src, int len, out IntPtr hstring);
    [LibraryImport("combase.dll")]
    internal static partial int WindowsDeleteString(IntPtr hstring);
    [LibraryImport("combase.dll")]
    internal static partial int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    // ---------------- d3d11 (WinRT Direct3D interop) ----------------
    [LibraryImport("d3d11.dll")]
    internal static partial int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    // ---------------- kernel32 (карта адресного пространства) ----------------
    /// <summary>Описание области адресного пространства (см. MEMORY_BASIC_INFORMATION).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public uint Alignment1;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
        public uint Alignment2;
    }

    internal const uint MemCommit = 0x1000;
    internal const uint MemPrivate = 0x20000;
    internal const uint MemMapped = 0x40000;
    internal const uint MemImage = 0x1000000;

    [LibraryImport("kernel32.dll")]
    internal static partial nuint VirtualQuery(IntPtr address, out MemoryBasicInformation buffer, nuint length);

    // ---------------- Питание и состояние экрана ----------------
    //
    // Состояние экрана берём по GUID_CONSOLE_DISPLAY_STATE, а не по устаревшему
    // GUID_MONITOR_POWER_ON: Microsoft прямо просит новые приложения использовать
    // первый, он есть начиная с Windows 8 и различает три состояния вместо двух.

    internal static readonly Guid GuidConsoleDisplayState =
        new("6fe69556-704a-47a0-8f24-c28d936fda47");

    internal const int WM_POWERBROADCAST = 0x0218;
    internal const int PBT_POWERSETTINGCHANGE = 0x8013;
    internal const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

    /// <summary>Значения Data для GUID_CONSOLE_DISPLAY_STATE.</summary>
    internal const byte DisplayStateOff = 0;
    internal const byte DisplayStateOn = 1;
    internal const byte DisplayStateDimmed = 2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct PowerBroadcastSetting
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;   // читаем только первый байт: у состояния экрана он один
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial IntPtr RegisterPowerSettingNotification(
        IntPtr recipient, in Guid powerSettingGuid, int flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UnregisterPowerSettingNotification(IntPtr handle);

    // ---------------- Состояние сеанса Windows (WTS) ----------------
    //
    // При автозапуске через ARSO (Automatic Restart Sign-On) Windows заранее
    // поднимает сеанс пользователя и сразу запирает его. OpenInputDesktop при этом
    // не всегда достаточен сам по себе, поэтому дополнительно спрашиваем WTS:
    // WTSSessionInfoEx отдаёт SessionFlags (WTS_SESSIONSTATE_LOCK / UNLOCK).
    // В 64-битном WTSINFOEXW между Level (4 байта) и Data (WTSINFOEX_LEVEL1_W,
    // содержащим LARGE_INTEGER) компилятор вставляет 4 байта выравнивания, поэтому
    // поля заголовка заданы явными смещениями (проверено по wtsapi32.h и на живой ОС).

    internal static readonly IntPtr WTS_CURRENT_SERVER_HANDLE = IntPtr.Zero;
    internal const int WTS_CURRENT_SESSION = -1;
    internal const int WTSSessionInfoEx = 25;
    internal const int WTS_ACTIVE = 0;
    internal const int WTS_SESSIONSTATE_LOCK = 0;
    internal const int WTS_SESSIONSTATE_UNLOCK = 1;
    internal const int WTS_SESSIONSTATE_UNKNOWN = -1;

    [StructLayout(LayoutKind.Explicit)]
    internal struct WTSINFOEX_HEADER
    {
        [FieldOffset(0)] public uint Level;
        [FieldOffset(8)] public uint SessionId;
        [FieldOffset(12)] public int SessionState;
        [FieldOffset(16)] public int SessionFlags;
    }

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WTSQuerySessionInformationW(
        IntPtr hServer, int sessionId, int wtsInfoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [LibraryImport("wtsapi32.dll")]
    internal static partial void WTSFreeMemory(IntPtr pMemory);

}
