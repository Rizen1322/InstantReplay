using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using Aura.Core.Interop;
using Aura.Core.Logging;
using Aura.Core.Settings;
using static Aura.Core.Interop.NativeMethods;

namespace Aura.Core.Hotkeys;

/// <summary>
/// Глобальные горячие клавиши через низкоуровневый хук WH_KEYBOARD_LL.
/// В отличие от RegisterHotKey, хук стоит В НАЧАЛЕ цепочки обработки ввода —
/// комбинация ловится системно, ДО того как её увидит игра (в т.ч. fullscreen
/// с raw input). Хук живёт в собственном потоке со своей message loop, колбэк
/// отрабатывает за микросекунды (только сверка комбинации), поэтому задержек
/// ввода в играх не создаёт.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    public event Action<HotkeyAction>? HotkeyPressed;

    /// <summary>
    /// Режим захвата новой комбинации в UI: хук временно пропускает всё.
    /// Задаётся с таймаутом-страховкой: если UI забудет снять флаг (ушли со страницы
    /// «Клавиши» с открытым полем захвата), хоткеи не должны умереть навсегда.
    /// </summary>
    private long _suspendUntilTicks;

    public bool Suspended
    {
        get => Environment.TickCount64 < Interlocked.Read(ref _suspendUntilTicks);
        set
        {
            Interlocked.Exchange(ref _suspendUntilTicks, value ? Environment.TickCount64 + 15_000 : 0);
            if (value) lock (_mapLock) ReleasePushToTalk();
        }
    }

    private readonly SettingsManager _settings;
    private Thread? _thread;
    private uint _threadId;
    private volatile bool _disposed;
    private IntPtr _hook;
    private IntPtr _mouseHook;
    private HookProc? _hookProc;      // держим делегаты, чтобы GC их не собрал
    private HookProc? _mouseHookProc;

    // Скомпилированные комбинации: (vk, ctrl, shift, alt, win) → действие
    private readonly Dictionary<(uint vk, bool ctrl, bool shift, bool alt, bool win), HotkeyAction> _map = new();
    private readonly object _mapLock = new();

    // WH_KEYBOARD_LL присылает WM_KEYDOWN снова и снова, пока клавишу держат.
    // Для действия нужен только переход «отпущена → нажата»; отдельно запоминаем
    // съеденные клавиши, чтобы не отдавать игре их повторы и одинокий KEYUP.
    private readonly HashSet<uint> _keysDown = [];

    /// <summary>
    /// Push-to-talk включается по нажатию основной кнопки с нужными модификаторами.
    /// Лишние модификаторы разрешены, например Shift для бега в игре. Нажатие
    /// передаём дальше, чтобы его также получили игра и Discord.
    /// </summary>
    private (uint vk, bool ctrl, bool shift, bool alt, bool win)? _pushToTalk;
    private bool _pushToTalkHeld;

    /// <summary>Push-to-talk зажата или отпущена; второй аргумент — время в тиках QPC (100 нс).</summary>
    public event Action<bool, long>? PushToTalkChanged;

    private static long NowTicks() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() *
                                             (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

    private readonly Func<int, bool> _isKeyDown;

    internal void TrackPushToTalk(uint vk, bool down)
    {
        lock (_mapLock)
        {
            if (_disposed || Suspended || _pushToTalk is not { } key) return;
            if (down)
            {
                if (vk == key.vk && !_pushToTalkHeld && ModifiersHeld(key)) SetPushToTalk(true);
                return;
            }
            if (!_pushToTalkHeld) return;
            bool modifier = vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5;
            if (vk == key.vk || (modifier && !ModifiersHeld(key, vk))) ReleasePushToTalk();
        }
    }

    private bool ModifiersHeld((uint vk, bool ctrl, bool shift, bool alt, bool win) key, uint releasing = 0)
    {
        // WH_KEYBOARD_LL приходит раньше смены физического состояния клавиши.
        // При отпускании одной стороны читаем только противоположную.
        bool Held(int generic, int left, int right)
        {
            if (releasing == left) return _isKeyDown(right);
            if (releasing == right) return _isKeyDown(left);
            if (generic == 0) return _isKeyDown(left) || _isKeyDown(right);
            return releasing != generic && _isKeyDown(generic);
        }
        return (!key.ctrl  || Held(0x11, 0xA2, 0xA3)) &&
               (!key.shift || Held(0x10, 0xA0, 0xA1)) &&
               (!key.alt   || Held(0x12, 0xA4, 0xA5)) &&
               (!key.win   || Held(0, 0x5B, 0x5C));
    }

    private void ReleasePushToTalk()
    {
        if (_pushToTalkHeld) SetPushToTalk(false);
    }

    private void SetPushToTalk(bool held)
    {
        _pushToTalkHeld = held;
        // Прямо из хука, а не через пул потоков: там нажатие и отпускание могли
        // выполниться в обратном порядке, и микрофон остался бы открытым. Обработчик
        // только кладёт отметку в список под замком, это микросекунды.
        try { PushToTalkChanged?.Invoke(_pushToTalkHeld, NowTicks()); }
        catch (Exception ex) { Log.Warn("Hotkeys", $"Push-to-talk: {ex.Message}"); }
    }
    private readonly HashSet<uint> _consumedKeys = [];

    public HotkeyService(SettingsManager settings) : this(settings, key => (GetAsyncKeyState(key) & 0x8000) != 0) { }

    internal HotkeyService(SettingsManager settings, Func<int, bool> isKeyDown)
    {
        _settings = settings;
        _isKeyDown = isKeyDown;
        _settings.Changed += SettingsChanged;
        RebuildMap();
    }

    private void SettingsChanged(string group) { if (group is "" or "hotkeys") RebuildMap(); }

    [SupportedOSPlatform("windows")]
    public void Start()
    {
        if (_disposed || _thread is not null) return;
        _thread = new Thread(HookThread) { IsBackground = true, Name = "HotkeyHook" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void HookThread()
    {
        PeekMessageW(out _, IntPtr.Zero, 0, 0, 0);
        _threadId = GetCurrentThreadIdNative(); // нативный id нужен для PostThreadMessage

        _hookProc = HookCallback;
        _hook = SetWindowsHookExW(WH_KEYBOARD_LL, _hookProc, IntPtr.Zero, 0);
        if (_hook == IntPtr.Zero)
        {
            Log.Error("Hotkeys", $"SetWindowsHookEx failed: {Marshal.GetLastWin32Error()}");
        }

        // Хук мыши живёт на ТОМ ЖЕ потоке и обслуживается тем же циклом сообщений.
        // Ставим его ТОЛЬКО когда на кнопку мыши назначено действие: низкоуровневый
        // хук мыши получает каждое её движение (игровые мыши — до 8000 событий в
        // секунду), и каждое проходит через управляемый колбэк. Пауза сборщика мусора
        // в этот момент задерживает курсор во всей системе, то есть в игре. Без
        // назначенных кнопок платить за это незачем.
        UpdateMouseHook();

        Log.Info("Hotkeys", "Глобальный хук клавиатуры установлен" +
                            (_mouseHook != IntPtr.Zero ? " (и мыши)" : ""));

        _lastKeyboardEvent = Environment.TickCount64;
        using var watchdog = new System.Threading.Timer(_ =>
        {
            if (_threadId != 0) PostThreadMessageW(_threadId, WmCheckHook, IntPtr.Zero, IntPtr.Zero);
        }, null, 250, 250);

        while (!_disposed && GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WmUpdateMouseHook)
            {
                // Старое удержание уже закрыто атомарно при перестройке карты.
                // Запоздалое сообщение не должно прерывать новое нажатие.
                UpdateMouseHook();
                continue;
            }
            if (msg.message == WmCheckHook) { CheckHookAlive(); continue; }
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
        if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _threadId = 0;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out MSG message, IntPtr window, uint min, uint max, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")]
    private static extern uint GetCurrentThreadIdNative();

    /// <summary>Своё сообщение потоку хука: проверить, не снят ли хук системой.</summary>
    private const uint WmCheckHook = 0x8000 + 0x52; // WM_APP + 0x52

    /// <summary>Когда хук клавиатуры последний раз получал событие (TickCount64).</summary>
    private long _lastKeyboardEvent;
    private long _lastReinstall;

    /// <summary>
    /// Закрыть зажатую push-to-talk, если клавиша физически уже отпущена: отпускание
    /// мог не увидеть хук (передний план у приложения с более высокими правами — его
    /// ввод низкоуровневому хуку не приходит, или хук в этот момент переустанавливался).
    /// Без этой сверки микрофон оставался бы открытым навсегда.
    /// </summary>
    internal void ResetStuckPushToTalk()
    {
        lock (_mapLock)
        {
            if (!_pushToTalkHeld) return;
            if (_pushToTalk is { } key)
            {
                if (_isKeyDown((int)key.vk))
                {
                    if (ModifiersHeld(key)) return;
                }
                else
                {
                    // Пропущен KEYUP. Следующее настоящее нажатие не автоповтор.
                    _keysDown.Remove(key.vk);
                    _consumedKeys.Remove(key.vk);
                }
            }
            ReleasePushToTalk();
        }
    }

    /// <summary>Compare physical keyboard/button state with events received by our hooks.</summary>
    private void CheckHookAlive()
    {
        // Раньше всего: зажатая push-to-talk — единственное состояние хука, которое само
        // не восстановится, а ошибка стоит постоянно открытого микрофона.
        ResetStuckPushToTalk();
        long now = Environment.TickCount64;
        if (_mouseBound && _mouseHook == IntPtr.Zero) UpdateMouseHook();
        if (now - _lastReinstall < 1000) return;
        bool missedPress = false;
        if (now - _lastKeyboardEvent >= 250)
            for (uint vk = 8; vk < 256; vk++)
                if (vk is not 0x10 and not 0x11 and not 0x12 &&
                    (GetAsyncKeyState((int)vk) & 0x8000) != 0 && !_keysDown.Contains(vk))
                { missedPress = true; break; }
        if (_hook != IntPtr.Zero && !missedPress) return;
        // shortcut: a lost hook is detected on held input; use Raw Input if sub-250ms recovery is required.
        _lastReinstall = now;
        IntPtr fresh = SetWindowsHookExW(WH_KEYBOARD_LL, _hookProc!, IntPtr.Zero, 0);
        if (fresh == IntPtr.Zero)
        {
            Log.Warn("Hotkeys", $"Переустановка хука клавиатуры не удалась: {Marshal.GetLastWin32Error()}");
            return;
        }
        IntPtr old = _hook;
        _hook = fresh;
        if (old != IntPtr.Zero) UnhookWindowsHookEx(old);
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
            UpdateMouseHook();
        }
        // Keep held/consumed keys across reinstalls; only discard keys released while the hook was missing.
        _keysDown.RemoveWhere(vk => (GetAsyncKeyState((int)vk) & 0x8000) == 0);
        _consumedKeys.RemoveWhere(vk => (GetAsyncKeyState((int)vk) & 0x8000) == 0);
        if (Interlocked.Increment(ref _reinstalls) is 1 or 10 or 100)
            Log.Info("Hotkeys", $"Хук клавиатуры восстановлен ({_reinstalls}-й раз)");
    }

    private long _reinstalls;

    /// <summary>Своё сообщение потоку хука: пересмотреть, нужен ли хук мыши.</summary>
    private const uint WmUpdateMouseHook = 0x8000 + 0x51; // WM_APP + 0x51

    /// <summary>Есть ли среди назначенных комбинаций кнопка мыши.</summary>
    private volatile bool _mouseBound;

    /// <summary>
    /// Поставить или снять хук мыши по текущим назначениям. Зовётся ТОЛЬКО на потоке
    /// хука: хук принадлежит потоку, который его поставил, и обслуживается его циклом
    /// сообщений.
    /// </summary>
    private void UpdateMouseHook()
    {
        if (_mouseBound && _mouseHook == IntPtr.Zero)
        {
            _mouseHookProc ??= MouseHookCallback;
            _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseHookProc, IntPtr.Zero, 0);
            if (_mouseHook == IntPtr.Zero)
                Log.Warn("Hotkeys", $"Хук мыши не установлен ({Marshal.GetLastWin32Error()}) — " +
                                    "кнопки мыши работать не будут");
            else if (_hook != IntPtr.Zero)
                Log.Info("Hotkeys", "Хук мыши установлен: на кнопку мыши назначено действие");
        }
        else if (!_mouseBound && _mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
            Log.Info("Hotkeys", "Хук мыши снят: кнопки мыши не назначены");
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            // Читаем ТОЛЬКО vkCode — он лежит первым полем KBDLLHOOKSTRUCT.
            // Разбор всей структуры через PtrToStructure давал объект в куче на
            // каждое нажатие клавиши, а этот колбэк обязан возвращаться за <1 мс.
            uint vk = (uint)Marshal.ReadInt32(lParam);
            _lastKeyboardEvent = Environment.TickCount64;

            if (wParam == WM_KEYUP || wParam == WM_SYSKEYUP)
            {
                TrackPushToTalk(vk, down: false);
                _keysDown.Remove(vk);
                if (_consumedKeys.Remove(vk)) return new IntPtr(1);
            }
            else if (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN)
            {
                // Уже нажата — это автоповтор Windows. Если первый DOWN был нашим,
                // повтор тоже съедаем, но действие второй раз не запускаем.
                if (!_keysDown.Add(vk))
                    return _consumedKeys.Contains(vk)
                        ? new IntPtr(1)
                        : CallNextHookEx(_hook, nCode, wParam, lParam);
                TrackPushToTalk(vk, down: true);

                if (!Suspended && TryFire(vk))
                {
                    _consumedKeys.Add(vk);
                    return new IntPtr(1); // комбинацию съедаем, в игру она не попадёт
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>
    /// Низкоуровневый хук мыши.
    ///
    /// ВАЖНО ПРО СКОРОСТЬ: сюда прилетает КАЖДОЕ движение мыши, а в игре это сотни
    /// событий в секунду. Поэтому первым делом — грубый отбор по типу сообщения, и
    /// только для нажатий средней и боковых кнопок мы вообще что-то читаем из памяти
    /// хука. Всё остальное уходит дальше по цепочке немедленно.
    /// </summary>
    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        int message = (int)wParam;
        if (nCode >= 0 && message is WM_MBUTTONDOWN or WM_MBUTTONUP or WM_XBUTTONDOWN or WM_XBUTTONUP)
        {
            uint vk = 0x04;
            if (message is WM_XBUTTONDOWN or WM_XBUTTONUP)
            {
                uint button = (uint)Marshal.ReadInt32(lParam, MouseDataOffset) >> 16;
                vk = button == XBUTTON1 ? 0x05u : button == XBUTTON2 ? 0x06u : 0u;
            }
            bool down = message is WM_MBUTTONDOWN or WM_XBUTTONDOWN;
            TrackPushToTalk(vk, down);
            if (!down)
            {
                _keysDown.Remove(vk);
                if (_consumedKeys.Remove(vk)) return new IntPtr(1);
            }
            else if (vk != 0 && _keysDown.Add(vk) && !Suspended && TryFire(vk))
            {
                _consumedKeys.Add(vk);
                return new IntPtr(1);
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    /// <summary>
    /// Найти действие по коду и модификаторам и запустить его. true — сочетание наше,
    /// событие дальше не пойдёт.
    ///
    /// Модификаторы читаются здесь для обоих хуков одинаково: Alt+боковая кнопка
    /// должно работать так же, как Alt+F10.
    /// </summary>
    private bool TryFire(uint vk)
    {
        if (_disposed) return false;
        bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
        bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
        bool alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
        bool win = ((GetAsyncKeyState(0x5B) | GetAsyncKeyState(0x5C)) & 0x8000) != 0;

        HotkeyAction action;
        lock (_mapLock)
            if (!_map.TryGetValue((vk, ctrl, shift, alt, win), out action)) return false;

        if (alt || win)
            SendInput((uint)MenuMask.Length, MenuMask, Marshal.SizeOf<KeyboardInput>());
        // Обработку уводим из хука мгновенно — колбэк должен вернуться за <1 мс
        ThreadPool.QueueUserWorkItem(_ => { if (!_disposed) HotkeyPressed?.Invoke(action); });
        return true;
    }

    // VK_E8 is unassigned: mark Alt/Win as used so releasing them does not open menus.
    private static readonly KeyboardInput[] MenuMask =
    [
        new() { Type = 1, VirtualKey = 0xE8 },
        new() { Type = 1, VirtualKey = 0xE8, Flags = 2 }
    ];

    [StructLayout(LayoutKind.Explicit, Size = 40)] // x64 INPUT
    private struct KeyboardInput
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort VirtualKey;
        [FieldOffset(12)] public uint Flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, KeyboardInput[] inputs, int size);

    private void RebuildMap()
    {
        var s = _settings.Current;
        lock (_mapLock)
        {
            _map.Clear();
            TryAdd(s.HotkeySaveReplay, HotkeyAction.SaveReplay);
            TryAdd(s.HotkeySaveLast30, HotkeyAction.SaveLast30);
            TryAdd(s.HotkeyStartRecording, HotkeyAction.StartRecording);
            TryAdd(s.HotkeyStopRecording, HotkeyAction.StopRecording);
            TryAdd(s.HotkeyToggleInstantReplay, HotkeyAction.ToggleInstantReplay);
            TryAdd(s.HotkeyScreenshot, HotkeyAction.Screenshot);
            TryAdd(s.HotkeyScreenshotRegion, HotkeyAction.ScreenshotRegion);
            TryAdd(s.HotkeyOpenFolder, HotkeyAction.OpenFolder);
            ReleasePushToTalk();
            _pushToTalk = HotkeyParser.TryParse(s.HotkeyPushToTalk, out var ptt) ? ptt : null;
            _mouseBound = _map.Keys.Any(k => HotkeyParser.IsMouseButton(k.vk)) ||
                          _pushToTalk is { } p && HotkeyParser.IsMouseButton(p.vk);
        }
        // Поток хука мог ещё не стартовать — тогда он сам спросит при запуске
        if (_threadId != 0) PostThreadMessageW(_threadId, WmUpdateMouseHook, IntPtr.Zero, IntPtr.Zero);
    }

    private void TryAdd(string combo, HotkeyAction action)
    {
        // Пустой бинд — действие намеренно без горячей клавиши, это не ошибка
        if (string.IsNullOrWhiteSpace(combo)) return;
        if (HotkeyParser.TryParse(combo, out var key))
        {
            if (!_map.TryAdd(key, action))
                Log.Warn("Hotkeys", $"Сочетание {combo} уже занято действием {_map[key]}, пропускаю {action}");
        }
        else
            Log.Warn("Hotkeys", $"Не удалось разобрать комбинацию '{combo}' для {action}");
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_mapLock) ReleasePushToTalk();
        _settings.Changed -= SettingsChanged;
        if (_threadId != 0) PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        if (_thread is not null && !_thread.Join(2000))
            Log.Warn("Hotkeys", "Поток хука не завершился за 2 секунды");
    }
}

// HotkeyParser вынесен в отдельный файл (Core/Hotkeys/HotkeyParser.cs): им пользуются
// ещё и проверка конфликтов, и тесты, которым WinUI-часть проекта не нужна.
