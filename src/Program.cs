using System.Runtime.InteropServices;
using SnipasteOcr.Native;

namespace SnipasteOcr;

/// <summary>
/// 应用入口: 托盘 + 全局热键 + 手动消息循环 (NativeAOT 下 MessageLoop.Run 不可用)。
/// 未处理异常与启动失败写入 <see cref="AppLog"/> (last-error.log), 正常路径不写盘。
/// </summary>
internal static class Program
{
    private static Mutex? _singleInstanceMutex;

    /// <summary>
    /// 程序入口: 单实例检查 -> 托盘/热键初始化 -> 手动消息循环
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            ApplicationConfiguration.Initialize();
            // WinForms 全局初始化 (DPI 感知/默认控件行为)

            // 崩溃兜底: 未处理异常至少留下一条现场, 而不是"托盘图标突然消失"。
            // CatchException 下记录后继续运行 (托盘工具静默退出比弹窗更糟);
            // AppDomain.UnhandledException 只能记录, 无法阻止进程终止, 因此不弹窗。
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) =>
            {
                AppLog.Write("UI 线程未处理异常", e.Exception);
                MessageBox.Show(
                    "程序遇到未处理的错误，已记录到日志：\n" + AppLog.FilePath,
                    "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                AppLog.Write("后台线程未处理异常", e.ExceptionObject as Exception);

            _singleInstanceMutex = new Mutex(true, @"Local\SnipasteOcr.SingleInstance", out bool createdNew);
            // 命名 Mutex 防多开: 已存在则提示后退出
            if (!createdNew)
            {
                MessageBox.Show("SnipasteOCR 已在运行（请查看系统托盘）。", "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }

            // 恢复上次选择的模型档位 (设置读取失败时自动回退默认值, 不影响启动)
            OcrService.Instance.SetProfile(SettingsStore.Current.ModelProfile);

            // 让注册表与设置文件一致: 只有明确开启过才写自启项。
            // 注意方向 —— 这里是"以设置文件为准去修注册表", 不是反过来,
            // 否则用户手工删掉注册表项后设置文件仍写着 true, 两边长期不一致。
            if (StartupRegistration.IsEnabled() != SettingsStore.Current.RunAtStartup)
                StartupRegistration.SetEnabled(SettingsStore.Current.RunAtStartup);

            // 恢复"防止电脑休眠"。必须在这个常驻线程 (Main) 上调用 ——
            // SetThreadExecutionState 的状态是线程级的, 换到临时线程里调用会在该线程退出时失效。
            // 调用可能失败 (老系统/安全策略), 此时把设置改回 false, 保证设置文件与真实状态一致。
            if (SettingsStore.Current.PreventSleep && !SleepPreventer.Restore(true))
                SettingsStore.Update(s => s.PreventSleep = false);

            using var tray = new TrayController();
            // 托盘图标 + 不可见宿主窗口; 全局热键也注册在该窗口上

            // 本机 API: 与托盘同生命周期。声明在 tray 之后, 退出时先停 API 再销毁托盘。
            using var localApi = new LocalApiServer();
            tray.LocalApiSettingsRequested += () => ShowLocalApiSettings(localApi, tray);
            tray.SnipOcrRequested += () => SnipCoordinator.Start(SnipMode.Ocr);
            tray.SnipImageRequested += () => SnipCoordinator.Start(SnipMode.Image);
            // 模型档位切换: 只登记请求, 真正的加载发生在下一次识别时 (后台线程)
            tray.ModelProfileRequested += p =>
            {
                OcrService.Instance.SetProfile(p);
                SettingsStore.Update(s => s.ModelProfile = p);   // 记住选择
            };

            // 识别剪贴板图片: 按"没图 / 被占用 / 其它失败"分别提示, 不把三种原因说成一句
            tray.OcrClipboardRequested += () =>
            {
                switch (SnipCoordinator.StartFromClipboard())
                {
                    case ClipboardImageStatus.NoImage:
                        MessageBox.Show(
                            "剪贴板里没有图片。\n\n请先复制一张图片（或用 F3 截图），再试。",
                            "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        break;

                    case ClipboardImageStatus.Busy:
                        MessageBox.Show(
                            "剪贴板正被其它程序占用，暂时读不到图片。\n\n请稍等一秒再试，或先用 F3 截图。",
                            "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        break;

                    case ClipboardImageStatus.Failed:
                        MessageBox.Show(
                            "读取剪贴板图片失败，已记录到日志：\n" + AppLog.FilePath,
                            "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        break;
                }
            };

            // 重复上次 OCR 区域: 没识别过 / 布局变了 / 抓屏失败分别提示, 不静默也不误导
            tray.RepeatLastOcrRequested += () =>
            {
                switch (SnipCoordinator.RepeatLastOcr())
                {
                    case RepeatOcrStatus.NoRegion:
                        MessageBox.Show(
                            "还没有可重复的识别区域。\n\n请先用 F1 框选识别一次，再使用「重复上次识别」。",
                            "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        break;

                    case RepeatOcrStatus.LayoutChanged:
                        MessageBox.Show(
                            "上次识别的区域已不在当前屏幕内。\n\n换过显示器或分辨率后，请重新框选。",
                            "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        break;

                    case RepeatOcrStatus.CaptureFailed:
                        MessageBox.Show(
                            "截取上次区域失败（可能是副屏休眠、锁屏或远程会话切换）。\n\n已记录到日志：\n" + AppLog.FilePath,
                            "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        break;
                }
            };

            // 贴图管理: 关闭全部 / 取消鼠标穿透。
            // 穿透后窗口收不到任何鼠标消息, 这个菜单项是用户唯一的"逃生口"。
            tray.PinCloseAllRequested += () => PinnedRegistry.CloseAll();
            tray.PinClearClickThroughRequested += () =>
            {
                int restored = PinnedRegistry.ClearClickThrough();
                if (restored == 0)
                    tray.ShowBalloon("SnipasteOCR", "没有处于鼠标穿透状态的贴图。");
            };

            // 延时截图: 给用户时间先打开要截的菜单/下拉框; 气泡提示倒计时开始
            tray.DelayedSnipRequested += (mode, seconds) =>
            {
                tray.ShowBalloon("SnipasteOCR",
                    $"{seconds} 秒后截图，请先打开要截的菜单。");
                SnipCoordinator.StartDelayed(mode, seconds);
            };

            // 开机自启: 写注册表可能失败 (策略锁定/无权限), 失败要如实告知而不是假装成功
            tray.StartupToggleRequested += want =>
            {
                if (!StartupRegistration.SetEnabled(want))
                {
                    MessageBox.Show(
                        "无法修改开机自启设置 (注册表可能被安全策略锁定)。",
                        "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                // 回读真实状态落盘, 保证设置文件与注册表一致
                SettingsStore.Update(s => s.RunAtStartup = StartupRegistration.IsEnabled());
            };

            // 防止电脑休眠: 失败要如实告知并把勾选纠正回去 (与开机自启同一套"不骗人"约定)
            tray.PreventSleepToggleRequested += want =>
            {
                bool actual = SleepPreventer.Set(want);
                if (want && !actual)
                {
                    MessageBox.Show(
                        "无法开启防休眠 (系统可能不支持该接口或被安全策略拦截)。",
                        "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }

                // 落盘的是"实际生效"的状态, 而不是用户点选的意图
                SettingsStore.Update(s => s.PreventSleep = actual);
            };

            // 单击复制识别结果: 纯设置项, 落盘即可; 结果窗口每次单击都读取当前设置。
            // 单击现在只负责复制, 翻译有独立入口 (悬停「译」/ 右键 / T), 不再需要互斥收敛。
            tray.ClickToCopyToggleRequested += want =>
                SettingsStore.Update(s => s.ClickToCopy = want);

            // 翻译设置: 纯 Win32 菜单无法输入 Key, 必须弹真实对话框。
            // 这里只保存配置; 真正发请求发生在用户点结果窗口的「翻译」/悬停「译」时。
            tray.TranslateSettingsRequested += () =>
            {
                using var dlg = new TranslateSettingsForm();
                dlg.ShowDialog();
            };

            IntPtr hwnd = tray.WindowHandle;

            // 热键来自设置 (默认 F1 / F3), 支持运行期更换; 两个热键各自带修饰键
            var settings = SettingsStore.Current;
            using var hotKeys = new HotKeyManager(hwnd);
            var failures = hotKeys.RegisterAll(
                settings.HotKeyOcr, settings.HotKeyImage,
                settings.HotKeyModifiers, settings.HotKeyImageModifiers);

            // 托盘菜单与悬停提示里的按键文案必须跟着配置走 (写死 F1/F3 会在改键后骗人)
            tray.SyncHotKeyLabels(
                settings.HotKeyOcr, settings.HotKeyModifiers,
                settings.HotKeyImage, settings.HotKeyImageModifiers);

            if (failures.Count > 0)
            {
                string hint = settings.HotKeyModifiers == 0
                    ? "\n\n提示：可右键托盘图标 → 热键设置，改绑到其它按键（如 Ctrl+Alt+Q）。"
                    : "\n\n可右键托盘图标 → 热键设置 改绑其它组合键。";
                MessageBox.Show(
                    "以下热键注册失败（可能被浏览器/IDE/其它截图工具占用）：\n  " +
                    string.Join("\n  ", failures) + hint +
                    "\n\n仍可右键系统托盘图标操作。",
                    "SnipasteOCR - 热键冲突", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            // 本机 API: 默认关闭。只在"启用 + 单独知情同意"都成立时启动;
            // 启动失败 (端口被占/Token 损坏) 必须把设置改回 false —— 复选框不能骗人。
            // 配置被外部改成"启用但未同意"时同样先收回, 不留下一个永远不会启动的勾选。
            if (SettingsStore.Current.LocalApiEnabled && !SettingsStore.Current.LocalApiConsentGiven)
                SettingsStore.Update(s => s.LocalApiEnabled = false);

            if (SettingsStore.Current.LocalApiEnabled && SettingsStore.Current.LocalApiConsentGiven &&
                !StartLocalApi(localApi, out string? apiStartError))
            {
                SettingsStore.Update(s => s.LocalApiEnabled = false);
                tray.ShowBalloon("SnipasteOCR - 本机 API 未启动", apiStartError ?? "启动失败，已关闭。");
            }

            // 托盘菜单里更换热键
            tray.HotKeyChangeRequested += () =>
            {
                using var dlg = new HotKeyForm(
                    settings.HotKeyOcr, settings.HotKeyModifiers,
                    settings.HotKeyImage, settings.HotKeyImageModifiers);
                if (dlg.ShowDialog() != DialogResult.OK)
                    return;

                var newFailures = hotKeys.RegisterAll(
                    dlg.OcrKey, dlg.ImageKey, dlg.OcrModifiers, dlg.ImageModifiers);
                if (newFailures.Count > 0)
                {
                    MessageBox.Show(
                        "新热键注册失败，已保留原热键：\n  " + string.Join("\n  ", newFailures),
                        "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                settings.HotKeyOcr = dlg.OcrKey;
                settings.HotKeyImage = dlg.ImageKey;
                settings.HotKeyModifiers = dlg.OcrModifiers;
                settings.HotKeyImageModifiers = dlg.ImageModifiers;
                SettingsStore.Save();

                // 改键成功后同步托盘菜单与提示, 否则界面仍显示旧键
                tray.SyncHotKeyLabels(
                    settings.HotKeyOcr, settings.HotKeyModifiers,
                    settings.HotKeyImage, settings.HotKeyImageModifiers);

                MessageBox.Show(
                    $"热键已更新：\n  截图识别 = {HotKeyManager.Describe((uint)dlg.OcrModifiers, (uint)dlg.OcrKey)}\n" +
                    $"  截图标注 = {HotKeyManager.Describe((uint)dlg.ImageModifiers, (uint)dlg.ImageKey)}",
                    "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };

            // 退出走协作式: 只置标志, 让循环自然结束, finally 才能还原休眠/释放引擎。
            // 原先的 Environment.Exit(0) 会跳过 finally, 防休眠状态与 SIMD 缓冲都留在进程外。
            bool exitRequested = false;
            int exitCode = 0;
            int consecutiveFailures = 0;
            tray.ExitRequested += () => exitRequested = true;

            while (!exitRequested)
            {
                try
                {
                    // 手动消息泵: 泵空消息队列, 空闲时睡 1ms (NativeAOT 下无 MessageLoop.Run)
                    while (User32.PeekMessage(out var msg, IntPtr.Zero, 0, 0, User32.PM_REMOVE))
                    {
                        if (msg.message == User32.WM_HOTKEY)
                        {
                            int id = msg.wParam.ToInt32();
                            if (hotKeys.TryResolve(id, out var action))
                                SnipCoordinator.Start(action == HotKeyManager.Action.SnipOcr ? SnipMode.Ocr : SnipMode.Image);
                        }

                        User32.TranslateMessage(ref msg);
                        User32.DispatchMessage(ref msg);
                    }
                    consecutiveFailures = 0;
                    Thread.Sleep(1);
                }
                catch (Exception ex)
                {
                    consecutiveFailures++;
                    AppLog.Write($"消息循环异常 (连续 {consecutiveFailures} 次)", ex);

                    if (consecutiveFailures >= 5)
                    {
                        exitCode = 2;
                        MessageBox.Show(
                            "程序的消息循环连续出现异常，即将退出。\n\n详情已记录到：\n" + AppLog.FilePath,
                            "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        break;
                    }

                    // 单次异常不致命: 降速后继续派发剩余消息, 避免死循环空转
                    Thread.Sleep(100);
                }
            }

            return exitCode;
        }
        catch (Exception ex)
        {
            AppLog.Write("启动失败", ex);
            MessageBox.Show("启动失败：\n" + ex, "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            // 退出前还原系统正常休眠行为。
            // 严格来说线程退出后该状态本就自动失效, 但这里显式清除有两个好处:
            // 一是语义明确 (谁开启谁负责关闭), 二是覆盖"异常路径退出"的情况, 不留隐患。
            SleepPreventer.Set(false);

            // 退出前释放 OCR 引擎 (SIMD 内存缓冲)
            OcrService.Instance.Dispose();
        }

        // 打开本机 API 设置并应用结果。
        // 端口/Token 变化都要重启服务; 新端口启动失败时回滚旧端口,
        // 避免"改一个被占用的端口, 整个 API 就没了"。
        static void ShowLocalApiSettings(LocalApiServer server, TrayController ownerTray)
        {
            // 旧端口只在"改端口失败"时用于回滚; 未运行时用设置里的值 (同样是用户当前的配置)
            int previousPort = server.IsRunning ? server.Port : SettingsStore.Current.LocalApiPort;

            using var dialog = new LocalApiSettingsForm(server.IsRunning, server.Port, server.LastError);
            if (dialog.ShowDialog() != DialogResult.OK)
                return;

            if (!SettingsStore.Current.LocalApiEnabled)
            {
                server.Stop();
                ownerTray.ShowBalloon("SnipasteOCR", "本机 API 已停止。");
                return;
            }

            if (StartLocalApi(server, out string? error))
            {
                ownerTray.ShowBalloon("SnipasteOCR", "本机 API 已启动 " + LocalApiHttp.LoopbackHostText(server.Port));
                return;
            }

            int newPort = SettingsStore.Current.LocalApiPort;
            if (newPort != previousPort && previousPort is >= 1024 and <= 65535)
            {
                SettingsStore.Update(s => s.LocalApiPort = previousPort);
                if (StartLocalApi(server, out _))
                {
                    MessageBox.Show(
                        "新端口启动失败：\n" + error + "\n\n已恢复原端口 " + previousPort + " 继续运行。",
                        "SnipasteOCR - 本机 API", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }

            // 启动不了就如实关闭, 不留下一个"勾选着但没在跑"的设置
            SettingsStore.Update(s => s.LocalApiEnabled = false);
            MessageBox.Show(
                "本机 API 启动失败：\n" + error + "\n\n已在设置里关闭本机 API。",
                "SnipasteOCR - 本机 API", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // 按当前设置启动本机 API; 缺 Token 时生成并落盘
        static bool StartLocalApi(LocalApiServer server, out string? error)
        {
            var current = SettingsStore.Current;
            if (!current.LocalApiEnabled || !current.LocalApiConsentGiven)
            {
                error = "未启用本机 API 或未同意本机调用。";
                return false;
            }

            // Token 缺失/换机器无法解密时自动生成: 宁可让旧脚本收到 401, 也不开一个无鉴权端口
            if (LocalApiServer.EnsureToken(current).Length == 0)
            {
                error = "无法生成或加密 Token（系统加密接口不可用）。";
                return false;
            }

            SettingsStore.Save();
            return server.Start(current, out error);
        }
    }

}
