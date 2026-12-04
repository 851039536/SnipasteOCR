using System.Runtime.InteropServices;
using System.Diagnostics;
using System.ComponentModel;
using SnipasteOcr.Native;

namespace SnipasteOcr;

/// <summary>
/// 纯 Win32 托盘图标: 自注册窗口类 + Shell_NotifyIcon + TrackPopupMenu。
/// 不依赖 WinForms 消息机制, 与手动消息循环完全兼容。
/// </summary>
public sealed class TrayController : IDisposable
{
    // TrackPopupMenuEx 配 TPM_RETURNCMD 时返回的是选中项的"命令 ID", 0 表示取消/点空白。
    // 因此菜单项 ID 从 0x1000 起编, 避免任何一项与"取消"的 0 撞上。
    private const int CMD_SNIP_OCR = 0x1000;
    private const int CMD_SNIP_IMAGE = 0x1001;
    private const int CMD_EXIT = 0x1002;
    private const int CMD_MODEL_MEDIUM = 0x1003;
    private const int CMD_MODEL_TINY = 0x1004;
    private const int CMD_HOTKEY_SETTINGS = 0x1005;
    private const int CMD_STARTUP = 0x1006;
    private const int CMD_OCR_CLIPBOARD = 0x1007;
    private const int CMD_PREVENT_SLEEP = 0x1008;
    private const int CMD_CLICK_TO_COPY = 0x1009;
    private const int CMD_TRANSLATE_SETTINGS = 0x100A;
    private const int CMD_DELAY_3_OCR = 0x100B;
    private const int CMD_DELAY_3_IMAGE = 0x100C;
    private const int CMD_DELAY_5_OCR = 0x100D;
    private const int CMD_DELAY_5_IMAGE = 0x100E;
    private const int CMD_REPEAT_LAST_OCR = 0x100F;
    private const int CMD_PIN_CLOSE_ALL = 0x1010;
    private const int CMD_PIN_CLEAR_CLICK_THROUGH = 0x1011;
    // 0x1010/0x1011 已被贴图子菜单占用, 本机 API 从 0x1012 起 (计划文档里的 0x1010 已过时)
    private const int CMD_LOCAL_API = 0x1012;
    private static readonly uint TRAY_CALLBACK = User32.WM_APP + 1;

    // 静态持有: 窗口过程委托必须防止被 GC; 单实例引用用于回调
    private static WndProcDelegate _wndProcRef = WndProc;
    private static TrayController? _instance;

    private readonly IntPtr _hwnd;
    private readonly IntPtr _hIcon;
    private readonly IntPtr _hMenu;
    private readonly IntPtr _hModelMenu;
    private readonly IntPtr _hDelayMenu;
    private readonly IntPtr _hPinMenu;
    private Icon? _icon;

    /// <summary>宿主窗口句柄 (热键也注册在这里)</summary>
    public IntPtr WindowHandle => _hwnd;

    public event Action? SnipOcrRequested;
    public event Action? SnipImageRequested;
    public event Action? ExitRequested;
    /// <summary>用户选择了模型档位 (由 Program 转交 OcrService.SetProfile)</summary>
    public event Action<OcrModelProfile>? ModelProfileRequested;
    /// <summary>用户要求修改热键设置</summary>
    public event Action? HotKeyChangeRequested;
    /// <summary>用户要求识别剪贴板中的图片</summary>
    public event Action? OcrClipboardRequested;

    /// <summary>用户要求重复上一次 OCR 的屏幕区域</summary>
    public event Action? RepeatLastOcrRequested;

    /// <summary>用户要求关闭全部贴图</summary>
    public event Action? PinCloseAllRequested;

    /// <summary>
    /// 用户要求取消全部贴图的鼠标穿透。
    /// 穿透后窗口收不到任何鼠标消息, 这是唯一的"逃生口"。
    /// </summary>
    public event Action? PinClearClickThroughRequested;
    /// <summary>
    /// 用户切换"开机自动启动" (参数为期望的新状态)。
    /// 实际写注册表由 Program 处理, 并回读真实结果后回调 <see cref="SyncStartupCheck"/> 纠正勾选,
    /// 因为注册表写入可能失败 (策略锁定/无权限) —— 不能让勾选状态骗人。
    /// </summary>
    public event Action<bool>? StartupToggleRequested;

    /// <summary>
    /// 用户切换"防止电脑休眠" (参数为期望的新状态)。
    /// 与 <see cref="StartupToggleRequested"/> 同样由 Program 处理并回读真实结果,
    /// API 调用失败时勾选会回到未勾选, 不骗人。
    /// </summary>
    public event Action<bool>? PreventSleepToggleRequested;

    /// <summary>
    /// 用户切换"单击复制识别结果" (参数为期望的新状态)。
    /// 由 Program 落盘; 结果窗口在每次单击时读取设置, 因此打开中的窗口也会立即响应。
    /// </summary>
    public event Action<bool>? ClickToCopyToggleRequested;

    /// <summary>用户要求打开翻译设置 (API Key / 模型 / 目标语言 / 联网同意)</summary>
    public event Action? TranslateSettingsRequested;

    /// <summary>用户要求打开本机 API 设置 (启用/端口/Token/云端授权)</summary>
    public event Action? LocalApiSettingsRequested;

    /// <summary>
    /// 用户要求延时截图: 参数为模式与秒数。
    /// 单独做成动作而不是全局设置 —— 截菜单/下拉框只是偶发需求,
    /// 让每次 F1/F3 都等 3 秒会毁掉日常框选的即时性。
    /// </summary>
    public event Action<SnipMode, int>? DelayedSnipRequested;

    /// <summary>注册窗口类与宿主窗口, 创建右键菜单和托盘图标; 任一步失败抛 Win32Exception</summary>
    public TrayController()
    {
        _instance = this;

        _hIcon = CreateIcon();
        _icon = Icon.FromHandle(_hIcon);

        // 1. 窗口类 + 不可见宿主窗口
        var wc = new User32.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<User32.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcRef),
            hInstance = Kernel32.GetModuleHandle(null),
            lpszClassName = "SnipasteOcr.Host",
        };
        ushort atom = User32.RegisterClassEx(ref wc);
        if (atom == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassEx 失败");

        // 可见但移到屏幕外: TrackPopupMenu 需要 SetForegroundWindow 成功, 而隐藏窗口无法设为前台。
        //
        // 这里**不能**加 WS_EX_NOACTIVATE: 不可激活的窗口无法成为前台窗口, 右键菜单会弹出后立刻消失。
        // 旧代码传的是 0x0800 (并非任何有效的 WS_EX 位), 所以"碰巧"没生效; 常量修正为
        // 0x08000000 之后若继续传它就会真的禁用激活 —— 因此这里显式只传 TOOLWINDOW。
        _hwnd = User32.CreateWindowEx(
            User32.WS_EX_TOOLWINDOW, "SnipasteOcr.Host", "SnipasteOcr", 0,
            -20000, -20000, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx 失败");

        // 2. 弹出菜单
        _hMenu = User32.CreatePopupMenu();

        if (_hMenu == IntPtr.Zero)
        {
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                "CreatePopupMenu 失败");
        }
        // 模型档位子菜单 (单选: Medium / Tiny)
        _hModelMenu = User32.CreatePopupMenu();
        if (_hModelMenu == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePopupMenu(模型) 失败");
        // 显示名统一由 OcrService.DisplayName 提供 (与状态栏文案同源, 避免两处各写一份)
        User32.AppendMenu(_hModelMenu, User32.MF_STRING, (IntPtr)CMD_MODEL_MEDIUM,
            OcrService.DisplayName(OcrModelProfile.Medium));
        User32.AppendMenu(_hModelMenu, User32.MF_STRING, (IntPtr)CMD_MODEL_TINY,
            OcrService.DisplayName(OcrModelProfile.Tiny));

        // 延时截图子菜单: 截菜单/下拉框时, 点完托盘后系统菜单会立刻收起,
        // 必须先延时再抓屏。识别与标注各给 3/5 秒两档, 覆盖大多数场景。
        _hDelayMenu = User32.CreatePopupMenu();
        if (_hDelayMenu == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePopupMenu(延时截图) 失败");
        User32.AppendMenu(_hDelayMenu, User32.MF_STRING, (IntPtr)CMD_DELAY_3_OCR, "3 秒后截图识别");
        User32.AppendMenu(_hDelayMenu, User32.MF_STRING, (IntPtr)CMD_DELAY_3_IMAGE, "3 秒后截图标注");
        User32.AppendMenu(_hDelayMenu, User32.MF_SEPARATOR, IntPtr.Zero, null);
        User32.AppendMenu(_hDelayMenu, User32.MF_STRING, (IntPtr)CMD_DELAY_5_OCR, "5 秒后截图识别");
        User32.AppendMenu(_hDelayMenu, User32.MF_STRING, (IntPtr)CMD_DELAY_5_IMAGE, "5 秒后截图标注");

        // 贴图子菜单。为什么必须有托盘入口:
        // 贴图是置顶无边框窗口, 没有这个入口用户只能一个个右键关;
        // 而"鼠标穿透"开启后窗口连右键都收不到, 只能从这里恢复。
        _hPinMenu = User32.CreatePopupMenu();
        if (_hPinMenu == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePopupMenu(贴图) 失败");
        User32.AppendMenu(_hPinMenu, User32.MF_STRING, (IntPtr)CMD_PIN_CLOSE_ALL, "关闭全部贴图");
        User32.AppendMenu(_hPinMenu, User32.MF_STRING, (IntPtr)CMD_PIN_CLEAR_CLICK_THROUGH, "取消全部鼠标穿透");

        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_SNIP_OCR, "截图识别 (F1)");
        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_SNIP_IMAGE, "截图标注 (F3)");
        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_OCR_CLIPBOARD, "识别剪贴板图片");
        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_REPEAT_LAST_OCR, "重复上次识别");
        User32.AppendMenu(_hMenu, User32.MF_SEPARATOR, IntPtr.Zero, null);
        User32.AppendMenu(_hMenu, User32.MF_STRING | User32.MF_POPUP, _hPinMenu, "贴图");
        User32.AppendMenu(_hMenu, User32.MF_STRING | User32.MF_POPUP, _hModelMenu, "识别模型");
        User32.AppendMenu(_hMenu, User32.MF_STRING | User32.MF_POPUP, _hDelayMenu, "延时截图");
        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_HOTKEY_SETTINGS, "热键设置…");
        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_TRANSLATE_SETTINGS, "翻译设置…");
        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_LOCAL_API, "本机 API…");
        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_STARTUP, "开机自动启动");
        // 文案用"防止电脑休眠"而非"保持屏幕常亮": 本机制阻止的是空闲触发的休眠/息屏,
        // 合盖、按电源键、屏保锁屏都拦不住, 文案不能给出做不到的承诺。
        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_PREVENT_SLEEP, "防止电脑休眠");
        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_CLICK_TO_COPY, "单击复制识别结果");
        User32.AppendMenu(_hMenu, User32.MF_SEPARATOR, IntPtr.Zero, null);
        User32.AppendMenu(_hMenu, User32.MF_STRING, (IntPtr)CMD_EXIT, "退出");

        SyncModelChecks();
        SyncStartupCheck();
        SyncPreventSleepCheck();
        SyncClickToCopyCheck();

        // 3. 托盘图标
        var nid = new Shell32.NOTIFYICONDATA
        {
            cbSize = (int)Marshal.SizeOf<Shell32.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = Shell32.NIF_MESSAGE | Shell32.NIF_ICON | Shell32.NIF_TIP | Shell32.NIF_VERSION | Shell32.NIF_SHOWTIP,
            uCallbackMessage = TRAY_CALLBACK,
            hIcon = _hIcon,
            szTip = "SnipasteOCR - F1 截图识别 / F3 截图标注",
            uVersion = 4,
        };
        Shell32.Shell_NotifyIcon(Shell32.NIM_SETVERSION, ref nid);
        if (!Shell32.Shell_NotifyIcon(Shell32.NIM_ADD, ref nid))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Shell_NotifyIcon 失败");
    }

    /// <summary>宿主窗口过程: 处理托盘回调 (双击=截图识别, 右键=弹菜单), 其余走默认处理</summary>
    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == TRAY_CALLBACK)
        {
            // Shell_NotifyIcon 回调约定: wParam=图标ID, lParam=鼠标消息, 坐标用 GetCursorPos
            int trayMsg = (int)lParam.ToInt32();
            if (trayMsg == (int)User32.WM_LBUTTONDBLCLK)
            {
                _instance?.SnipOcrRequested?.Invoke();
                return IntPtr.Zero;
            }
            if (trayMsg == (int)User32.WM_RBUTTONUP)
            {
                CursorPos.GetCursorPos(out var pt);
                var inst = _instance;
                if (inst != null) inst.ShowMenu(hWnd, pt.x, pt.y);
                return IntPtr.Zero;
            }
            return IntPtr.Zero;
        }

        return User32.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>在光标处弹出右键菜单并执行选中项 (弹菜单前需挂接前台线程)</summary>
    private void ShowMenu(IntPtr hWnd, int x, int y)
    {
        // 标准序列: 挂接前台线程 -> 置顶窗口 -> 弹菜单 -> 自身收 WM_NULL -> 解挂
        IntPtr fg = Foreground.GetForegroundWindow();
        uint fgThread = Foreground.GetWindowThreadProcessId(fg, IntPtr.Zero);
        uint curThread = Kernel32.GetCurrentThreadId();
        bool attached = fgThread != curThread && Foreground.AttachThreadInput(curThread, fgThread, true);

        User32.SetForegroundWindow(hWnd);

        int cmd = User32.TrackPopupMenuEx(
            _hMenu,
            User32.TPM_LEFTALIGN |
            User32.TPM_TOPALIGN |
            User32.TPM_RIGHTBUTTON |
            User32.TPM_RETURNCMD,
            x,
            y,
            _hwnd,
            IntPtr.Zero);

        // 文档要求: 菜单所属窗口收到 WM_NULL 并处理掉 (交给主循环, 不在此嵌套泵消息)
        User32.PostMessage(hWnd, Foreground.WM_NULL, IntPtr.Zero, IntPtr.Zero);

        if (attached)
            Foreground.AttachThreadInput(curThread, fgThread, false);

        // cmd 已经是菜单项的命令 ID (0 = 取消/点空白), 可直接与 CMD_* 比较

        switch (cmd)
        {
            case CMD_SNIP_OCR: _instance?.SnipOcrRequested?.Invoke(); break;
            case CMD_SNIP_IMAGE: _instance?.SnipImageRequested?.Invoke(); break;
            case CMD_MODEL_MEDIUM:
                _instance?.ModelProfileRequested?.Invoke(OcrModelProfile.Medium);
                _instance?.SyncModelChecks();
                break;
            case CMD_MODEL_TINY:
                _instance?.ModelProfileRequested?.Invoke(OcrModelProfile.Tiny);
                _instance?.SyncModelChecks();
                break;
            case CMD_HOTKEY_SETTINGS:
                _instance?.HotKeyChangeRequested?.Invoke();
                break;
            case CMD_TRANSLATE_SETTINGS:
                _instance?.TranslateSettingsRequested?.Invoke();
                break;
            case CMD_LOCAL_API:
                _instance?.LocalApiSettingsRequested?.Invoke();
                break;
            case CMD_OCR_CLIPBOARD:
                _instance?.OcrClipboardRequested?.Invoke();
                break;
            case CMD_REPEAT_LAST_OCR:
                _instance?.RepeatLastOcrRequested?.Invoke();
                break;
            case CMD_PIN_CLOSE_ALL:
                _instance?.PinCloseAllRequested?.Invoke();
                break;
            case CMD_PIN_CLEAR_CLICK_THROUGH:
                _instance?.PinClearClickThroughRequested?.Invoke();
                break;
            case CMD_DELAY_3_OCR:
                _instance?.DelayedSnipRequested?.Invoke(SnipMode.Ocr, 3);
                break;
            case CMD_DELAY_3_IMAGE:
                _instance?.DelayedSnipRequested?.Invoke(SnipMode.Image, 3);
                break;
            case CMD_DELAY_5_OCR:
                _instance?.DelayedSnipRequested?.Invoke(SnipMode.Ocr, 5);
                break;
            case CMD_DELAY_5_IMAGE:
                _instance?.DelayedSnipRequested?.Invoke(SnipMode.Image, 5);
                break;
            case CMD_STARTUP:
                // 传"取反后的当前真实状态": 勾选状态以注册表为准, 不靠菜单自己的勾号推断
                _instance?.StartupToggleRequested?.Invoke(!StartupRegistration.IsEnabled());
                _instance?.SyncStartupCheck();
                break;
            case CMD_PREVENT_SLEEP:
                // 与开机自启同理: 传"取反后的当前真实状态", 不靠菜单自己的勾号推断
                _instance?.PreventSleepToggleRequested?.Invoke(!SleepPreventer.IsActive);
                _instance?.SyncPreventSleepCheck();
                break;
            case CMD_CLICK_TO_COPY:
                _instance?.ClickToCopyToggleRequested?.Invoke(!SettingsStore.Current.ClickToCopy);
                _instance?.SyncClickToCopyCheck();
                break;
            case CMD_EXIT: _instance?.ExitRequested?.Invoke(); break;
        }
    }

    /// <summary>
    /// 弹一条托盘气泡提示 (延时截图开始倒计时时告知用户, 免得以为点了没反应)。
    /// 气泡被系统勿扰模式/通知策略抑制时静默失败, 不影响截图本身。
    /// </summary>
    public void ShowBalloon(string title, string text)
    {
        try
        {
            var nid = new Shell32.NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<Shell32.NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = Shell32.NIF_INFO,
                szTip = "",
                szInfo = text,
                szInfoTitle = title,
                dwInfoFlags = Shell32.NIIF_INFO,
            };
            Shell32.Shell_NotifyIcon(Shell32.NIM_MODIFY, ref nid);
        }
        catch
        {
            // 托盘气泡只是辅助提示, 失败不影响延时截图
        }
    }

    /// <summary>
    /// 按当前生效的热键刷新菜单两项文本与托盘悬停提示。
    ///
    /// 为什么必须动态生成: 热键可在对话框里改, 菜单与提示若写死 "F1/F3", 改键后界面就与事实不符。
    /// 用 <c>ModifyMenu</c> 按命令 ID 改文本, 不重建菜单 —— `ShowMenu` 依赖菜单项 ID 稳定来还原命令。
    /// </summary>
    public void SyncHotKeyLabels(int ocrVk, int ocrMods, int imageVk, int imageMods)
    {
        string ocr = HotKeyManager.Describe((uint)ocrMods, (uint)ocrVk);
        string image = HotKeyManager.Describe((uint)imageMods, (uint)imageVk);

        User32.ModifyMenu(_hMenu, (uint)CMD_SNIP_OCR, User32.MF_BYCOMMAND | User32.MF_STRING,
            (IntPtr)CMD_SNIP_OCR, $"截图识别 ({ocr})");
        User32.ModifyMenu(_hMenu, (uint)CMD_SNIP_IMAGE, User32.MF_BYCOMMAND | User32.MF_STRING,
            (IntPtr)CMD_SNIP_IMAGE, $"截图标注 ({image})");

        var nid = new Shell32.NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<Shell32.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = Shell32.NIF_TIP,
            szTip = $"SnipasteOCR - {ocr} 截图识别 / {image} 截图标注",
        };
        Shell32.Shell_NotifyIcon(Shell32.NIM_MODIFY, ref nid);
    }

    /// <summary>
    /// 按当前档位刷新子菜单的单选圆点。
    /// CheckMenuRadioItem 需要「命令 ID 连续」的区间, 这里两个 ID 是连续的。
    /// </summary>
    private void SyncModelChecks()
    {
        if (_hModelMenu == IntPtr.Zero)
            return;

        var current = OcrService.Instance.RequestedProfile;
        uint checkId = (uint)(current == OcrModelProfile.Tiny ? CMD_MODEL_TINY : CMD_MODEL_MEDIUM);

        User32.CheckMenuRadioItem(
            _hModelMenu,
            (uint)CMD_MODEL_MEDIUM,
            (uint)CMD_MODEL_TINY,
            checkId,
            User32.MF_BYCOMMAND);
    }

    /// <summary>
    /// 按注册表真实状态刷新"开机自动启动"的勾选。
    /// 以注册表为准而非以设置文件为准 —— 二者不一致时(如用户手工删了注册表项),
    /// 显示的应是"实际会不会自启"。
    /// </summary>
    private void SyncStartupCheck()
    {
        User32.CheckMenuItem(
            _hMenu,
            (uint)CMD_STARTUP,
            User32.MF_BYCOMMAND | (StartupRegistration.IsEnabled() ? User32.MF_CHECKED : User32.MF_UNCHECKED));
    }

    public void SyncPreventSleepCheck()
    {
        User32.CheckMenuItem(
            _hMenu,
            (uint)CMD_PREVENT_SLEEP,
            User32.MF_BYCOMMAND | (SleepPreventer.IsActive ? User32.MF_CHECKED : User32.MF_UNCHECKED));
    }

    /// <summary>
    /// 按设置刷新「单击复制识别结果」的勾选 (纯设置项, 无外部真实状态需要回读)。
    /// 翻译设置对话框可能改动该开关, 关闭后由 Program 调用本方法同步勾选。
    /// </summary>
    public void SyncClickToCopyCheck()
    {
        User32.CheckMenuItem(
            _hMenu,
            (uint)CMD_CLICK_TO_COPY,
            User32.MF_BYCOMMAND | (SettingsStore.Current.ClickToCopy ? User32.MF_CHECKED : User32.MF_UNCHECKED));
    }

    /// <summary>从嵌入 PNG 资源生成 32x32 托盘图标; 资源缺失时用蓝色方块占位</summary>
    private static IntPtr CreateIcon()
    {
        // 从嵌入资源加载应用图标 (32x32, 托盘清晰且省内存)
        var asm = typeof(TrayController).Assembly;
        using var stream = asm.GetManifestResourceStream("SnipasteOcr.appicon.png");
        if (stream != null)
        {
            using var full = new Bitmap(stream);
            using var bmp = new Bitmap(full, new Size(32, 32));
            return bmp.GetHicon();
        }
        // 资源缺失时回退: 蓝色方块占位
        using var fb = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(fb))
            g.Clear(Color.FromArgb(255, 40, 98, 190));
        return fb.GetHicon();
    }

    /// <summary>移除托盘图标, 销毁菜单/窗口/图标资源</summary>
    public void Dispose()
    {
        var nid = new Shell32.NOTIFYICONDATA
        {
            cbSize = (int)Marshal.SizeOf<Shell32.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
        };
        Shell32.Shell_NotifyIcon(Shell32.NIM_DELETE, ref nid);
        // 子菜单句柄由 DestroyMenu(主菜单) 递归销毁, 无需单独调用
        User32.DestroyMenu(_hMenu);
        if (_hwnd != IntPtr.Zero)
            User32.DestroyWindow(_hwnd);
        _icon?.Dispose();
        User32.DestroyIcon(_hIcon);
        _instance = null;
    }
}
