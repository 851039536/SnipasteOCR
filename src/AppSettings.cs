using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnipasteOcr;

/// <summary>
/// 应用设置模型。字段均为简单类型, 便于 JSON 源生成序列化。
/// 新增字段时必须有默认值, 保证旧配置文件反序列化后仍可用。
/// </summary>
public sealed class AppSettings
{
    /// <summary>
    /// 目标语言为「自动」: 中文原文译成英文, 英文原文译成中文。
    /// 用一个可读字符串存进配置, 用户手改 settings.json 时也能看懂。
    /// </summary>
    public const string AutoTranslateTarget = "自动（中↔英）";

    /// <summary>默认翻译模型名 (与 TranslateClient 共用, 避免两处各写一份)</summary>
    public const string DefaultTranslateModel = "deepseek-flash";

    /// <summary>默认热键: F1 截图识别 (VK_F1 = 0x70)</summary>
    public const int DefaultHotKeyOcr = 0x70;

    /// <summary>
    /// 默认热键: F3 截图标注。
    /// 注意 VK_F1=0x70 起算, 所以 VK_F3 = 0x72 而不是 0x73 —— 0x73 是 F4。
    /// 踩过的坑: 早期版本把 0x73 写成 F3, 于是"F3"实际注册成了 F4:
    /// 用户按 F3 毫无反应, 按 F4 反而触发截图, 且设置界面显示"F3"让人完全摸不着头脑。
    /// </summary>
    public const int DefaultHotKeyImage = 0x72;

    /// <summary>上次选择的识别模型档位</summary>
    public OcrModelProfile ModelProfile { get; set; } = OcrModelProfile.Medium;

    /// <summary>截图并识别热键的虚拟键码</summary>
    public int HotKeyOcr { get; set; } = DefaultHotKeyOcr;

    /// <summary>截图标注热键的虚拟键码</summary>
    public int HotKeyImage { get; set; } = DefaultHotKeyImage;

    /// <summary>截图识别热键的修饰符 (0 = 无; MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8)</summary>
    public int HotKeyModifiers { get; set; }

    /// <summary>
    /// 截图标注热键的修饰符。
    ///
    /// 早期版本两个热键<strong>共用</strong> <see cref="HotKeyModifiers"/>, 但对话框允许分别录制,
    /// 于是出现过"界面显示 F3、实际注册的是 Ctrl+F3"的假显示。现在各自独立。
    ///
    /// 默认 -1 = "配置里还没有这一项", 由 <see cref="SettingsStore.Load"/> 迁移为与识别热键相同 ——
    /// 旧用户升级后行为完全不变, 不会因为反序列化成 0 而悄悄丢掉修饰键。
    /// </summary>
    public int HotKeyImageModifiers { get; set; } = -1;

    /// <summary>OCR 结果是否按阅读顺序 (上→下, 左→右) 重排</summary>
    public bool SortReadingOrder { get; set; } = true;

    /// <summary>
    /// 单击识别结果窗口中的文本块时自动复制该块。
    /// 默认开启 —— 这是用户最常用的动作; 但单击就改写剪贴板是副作用,
    /// 托盘菜单提供开关, 便于只想浏览结果的用户关掉。旧配置没有该字段时靠属性初值得到 true。
    ///
    /// 单击<b>只</b>做这一件事: 翻译曾经也挂在单击上 (ClickToTranslate) 且与复制互斥,
    /// 结果是想复制就得再按一次 Ctrl+C。现在翻译有独立入口 (悬停「译」/ 右键 / T 键),
    /// 互斥设置已删除; 旧配置里残留的 clickToTranslate 字段反序列化时被忽略。
    /// </summary>
    public bool ClickToCopy { get; set; } = true;

    /// <summary>
    /// 翻译 API Key 的 DPAPI 密文 (Base64)。
    ///
    /// 这里只能存密文: <see cref="SettingsJsonContext"/> 会把本类所有属性原样写进
    /// %LOCALAPPDATA%\SnipasteOCR\settings.json, 明文 Key 会被同机其它进程读到。
    /// 解密失败 (换机器/换账户) 时由界面提示重新输入, 绝不回退明文。
    /// </summary>
    public string TranslateApiKeyProtected { get; set; } = "";

    /// <summary>
    /// OpenAI 兼容的接口地址; 留空表示 DeepSeek 官方端点。
    ///
    /// 为什么要这一项: 本机 Ollama / LM Studio 跑小型翻译模型时, 模型不进 exe、
    /// 不占体积也不涉及模型许可, 却能得到完全离线的译文。地址由用户在翻译设置里填写,
    /// 请求/解析/错误映射与云端共用同一份代码。
    /// </summary>
    public string TranslateBaseUrl { get; set; } = "";

    /// <summary>
    /// 翻译模型名。默认值跟随 DeepSeek 官方当前模型, 但官方会调整/合并模型名,
    /// 因此放进配置而不是写死在请求代码或界面文案里。
    /// </summary>
    public string TranslateModel { get; set; } = DefaultTranslateModel;

    /// <summary>
    /// 翻译目标语言。默认自动判断方向 (中文→英文 / 英文→中文);
    /// 也可固定为 English / 简体中文 / 日本語 / 한국어 或自定义语言名。
    /// </summary>
    public string TranslateTargetLanguage { get; set; } = AutoTranslateTarget;

    /// <summary>
    /// 是否已同意把识别文字发送到当前接口地址 (默认 DeepSeek, 可改为本机模型) 翻译。
    /// 默认 false: 首次点「翻译」时明确告知并询问, 拒绝则不发请求。
    /// </summary>
    public bool TranslateConsentGiven { get; set; }

    /// <summary>
    /// 翻译时优先使用本机离线模型 (OPUS-MT 中↔英, 首次使用需下载约 345MB)。
    ///
    /// 默认 false: 大部分用户只需要云端翻译, 不该被迫下载几百 MB 模型。
    /// 开启后**不允许回退到云端** —— 见 <see cref="LocalTranslation"/> 的说明。
    /// </summary>
    public bool PreferOfflineTranslation { get; set; }

    /// <summary>跟随系统的开机自启</summary>
    public bool RunAtStartup { get; set; }

    /// <summary>
    /// 防止电脑休眠/息屏 (SetThreadExecutionState)。默认关闭 ——
    /// 默认值必须是"不改变系统原有电源行为", 不能替用户做主把机器变成永不睡眠。
    /// 新增字段给了默认值, 旧的 settings.json 反序列化后仍然可用。
    /// </summary>
    public bool PreventSleep { get; set; }

    // ===== 本机 API (只监听 127.0.0.1) =====
    //
    // 这是一条**新的数据出口**: 本机任意程序都能把文本交给本程序翻译。
    // 因此默认关闭, 且启用需要单独的知情同意 (LocalApiConsentGiven), 与"允许联网翻译"
    // 不是同一件事 —— 用户同意翻译窗口发请求, 不等于同意后台脚本随意调用。

    /// <summary>是否启用本机 API。默认 false: 不开端口, 不产生任何监听。</summary>
    public bool LocalApiEnabled { get; set; }

    /// <summary>监听端口 (仅 127.0.0.1; 1024–65535)。0 只在自检里表示"由系统分配"。</summary>
    public int LocalApiPort { get; set; } = DefaultLocalApiPort;

    /// <summary>
    /// 本机 API Token 的 DPAPI 密文 (Base64)。
    /// 与翻译 Key 同样不能明文落盘: settings.json 在同机其它进程可读的目录里。
    /// </summary>
    public string LocalApiTokenProtected { get; set; } = "";

    /// <summary>是否已单独同意"本机其它程序可调用本 API" (默认 false)</summary>
    public bool LocalApiConsentGiven { get; set; }

    /// <summary>
    /// 是否允许本机 API 使用云端翻译 (默认 false)。
    /// 只对官方端点有意义: 自定义接口地址是用户显式配置的本机服务, 不受此开关约束。
    /// 离线模式下该开关完全不参与判断 —— 离线绝不回退云端。
    /// </summary>
    public bool LocalApiAllowCloud { get; set; }

    /// <summary>默认监听端口 (文档与界面文案共用)</summary>
    public const int DefaultLocalApiPort = 17861;
}

/// <summary>
/// NativeAOT 下的 JSON 源生成上下文。
/// 关键: NativeAOT 会裁剪掉基于反射的序列化, 必须用源生成,
/// 否则运行时抛 NotSupportedException / 裁剪告警。
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 设置的加载/保存 (落盘到 %LOCALAPPDATA%\SnipasteOCR\settings.json)。
/// 所有异常都被吞掉并回退默认值 —— 设置读写失败绝不能让程序崩溃或无法启动。
/// </summary>
public static class SettingsStore
{
    private static readonly object _gate = new();
    private static AppSettings? _current;

    /// <summary>配置文件路径</summary>
    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SnipasteOCR",
        "settings.json");

    /// <summary>当前设置 (首次访问时从磁盘加载, 失败则用默认值)</summary>
    public static AppSettings Current
    {
        get
        {
            lock (_gate)
            {
                return _current ??= Load();
            }
        }
    }

    /// <summary>从磁盘读取设置; 任何失败都回退到默认值</summary>
    private static AppSettings Load()
    {
        AppSettings loaded;
        try
        {
            if (!File.Exists(FilePath))
                return Normalize(new AppSettings());

            string json = File.ReadAllText(FilePath);
            loaded = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)
                     ?? new AppSettings();
        }
        catch
        {
            // 文件损坏 / 无权限 / 反序列化失败: 用默认值, 不影响启动
            return Normalize(new AppSettings());
        }

        Normalize(loaded);

        // 一次性迁移: 早期版本把"F3"错写成 0x73 (实为 F4), 该错误默认值已经落盘到用户配置里。
        // 若只改代码里的默认值, 老用户按 F3 仍然没反应 —— 必须把已存盘的错误值也纠正过来。
        //
        // 判据刻意收得很窄: 只有"整组值恰好等于旧版默认组合"才迁移。
        // 用户若主动改过 OCR 热键或加过修饰键, 说明这份配置被手工调过, 此时 0x73 很可能是
        // 他真的想用 F4, 就应当尊重原意、不动它 (误迁移比不迁移更糟: 会悄悄改掉用户的选择)。
        if (loaded.HotKeyOcr == 0x70 && loaded.HotKeyImage == 0x73 && loaded.HotKeyModifiers == 0)
        {
            loaded.HotKeyImage = 0x72;   // 0x73(F4) -> 0x72(F3)

            // 立即落盘, 让修正固化下来 (只做一次, 之后不再命中该分支)。
            // 这里刻意不走 Save(): Save() 依赖 _current, 而此刻 _current 尚未赋值,
            // 直接写文件才是正确的时机, 也避免在锁内再进锁。
            try
            {
                File.WriteAllText(FilePath,
                    JsonSerializer.Serialize(loaded, SettingsJsonContext.Default.AppSettings));
            }
            catch
            {
                // 写不进去(只读/占用)也不影响本次运行: 内存里已经是正确值,
                // 下次启动会再次尝试迁移, 行为幂等。
            }
        }

        return loaded;
    }

    /// <summary>
    /// 补齐"配置里没有"的新字段。所有加载路径 (文件 / 首次运行 / 损坏回退) 都必须经过这里,
    /// 否则未归一化的哨兵值 (-1) 会被当成修饰符位掩码传给 RegisterHotKey。
    /// </summary>
    private static AppSettings Normalize(AppSettings s)
    {
        // -1 = 旧配置没有这一项。当年两个热键共用修饰键, 继承即可, 升级后行为完全不变;
        // 用户显式存过的 0 (确实不要修饰键) 不受影响。
        if (s.HotKeyImageModifiers < 0)
            s.HotKeyImageModifiers = s.HotKeyModifiers;

        // JSON 里显式写 null 不会被反序列化拒绝 (默认不支持 nullable 注解校验),
        // 这里必须兜底: 否则托盘打开翻译设置时 .Length 会抛 NullReferenceException。
        if (string.IsNullOrEmpty(s.TranslateApiKeyProtected))
            s.TranslateApiKeyProtected = "";
        // 显式写 null 的接口地址会让界面 .Length / Trim 抛异常, 统一归一成空串 (= 官方端点)
        s.TranslateBaseUrl = s.TranslateBaseUrl?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(s.TranslateModel))
            s.TranslateModel = AppSettings.DefaultTranslateModel;
        if (string.IsNullOrWhiteSpace(s.TranslateTargetLanguage))
            s.TranslateTargetLanguage = AppSettings.AutoTranslateTarget;

        // 端口越界 (或旧配置写成 0) 一律回默认值: 0 会让 TcpListener 随机选端口,
        // 而用户落盘的 0 大概率是配置损坏, 不是"随便给我一个"。
        // 只在越界时改写, 显式保存过的合法端口原样保留。
        if (s.LocalApiPort is < 1024 or > 65535)
            s.LocalApiPort = AppSettings.DefaultLocalApiPort;

        // 显式 null 会让 Start 里的 DPAPI 调用抛 NullReferenceException
        s.LocalApiTokenProtected ??= "";

        return s;
    }

    /// <summary>把当前设置写回磁盘; 失败静默忽略</summary>
    public static void Save()
    {
        lock (_gate)
        {
            if (_current is null)
                return;
            try
            {
                string? dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                File.WriteAllText(FilePath, JsonSerializer.Serialize(_current, SettingsJsonContext.Default.AppSettings));
            }
            catch
            {
                // 磁盘只读 / 被占用: 忽略, 仅本次不持久化
            }
        }
    }

    /// <summary>就地修改设置并立即保存</summary>
    public static void Update(Action<AppSettings> mutate)
    {
        lock (_gate)
        {
            mutate(Current);
        }
        Save();
    }
}
