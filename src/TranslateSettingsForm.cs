using SnipasteOcr.Annotations;

namespace SnipasteOcr;

/// <summary>
/// 翻译设置对话框: API Key / 接口地址 / 模型 / 目标语言 / 离线模型包 / 联网同意状态。
///
/// 为什么要单独一个 Form: 托盘菜单是纯 Win32 (TrackPopupMenu), 无法输入文本;
/// <see cref="HotKeyForm"/> 只有按键录制框, 也不能复用。Key 输入必须用真实文本框。
///
/// 两种"不联网"方式都收在这里:
/// - **接口地址**指向用户自己起的 Ollama / LM Studio, 模型由该服务提供, 零体积;
/// - **离线模型包**由本程序下载 OPUS-MT 中↔英 (int8, 约 345MB), 完全不依赖外部服务。
///   包不进 exe: 不用离线翻译的用户不该为它多付几百 MB。
/// </summary>
public sealed class TranslateSettingsForm : Form
{
    private readonly TextBox _keyBox = new();
    private readonly Label _keyStatus = new();
    private readonly Button _clear = new();
    private readonly TextBox _urlBox = new();
    private readonly TextBox _modelBox = new();
    private readonly ComboBox _targetBox = new();
    private readonly CheckBox _offline = new();
    private readonly Label _offlineStatus = new();
    private readonly Label _offlineProgress = new();
    private readonly Button _offlineButton = new();
    private readonly CheckBox _consent = new();
    private readonly Button _okButton;

    private bool _clearPending;
    private bool _downloadInProgress;
    private CancellationTokenSource? _downloadCts;

    // ===== 测试钩子 (仅 InteractiveTests 使用, 生产路径不得调用) =====
    internal string KeyStatusForTest => _keyStatus.Text;
    internal string KeyBoxTextForTest => _keyBox.Text;
    internal string OfflineStatusForTest => _offlineStatus.Text;
    internal void SetKeyTextForTest(string text) => _keyBox.Text = text;

    public TranslateSettingsForm()
    {
        var settings = SettingsStore.Current;

        Text = "SnipasteOCR - 翻译设置";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        ClientSize = new Size(520, 440);
        Font = UiFont.Create(12f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        DialogTheme.StyleForm(this);

        // 提示里的主机必须是"实际会收到文字"的那一个: 填了本机地址却写 DeepSeek 会骗人
        string host = TranslateClient.DisplayHost(settings.TranslateBaseUrl);

        var tip = new Label
        {
            Text = $"翻译会把识别出的文字发送到 {host}，不上传截图；识别本身仍全程离线。",
            Location = new Point(18, 10),
            Size = new Size(484, 46),
        };
        DialogTheme.StyleMuted(tip);

        var keyLabel = new Label
        {
            Text = "API Key：",
            Location = new Point(18, 66),
            Size = new Size(90, 24),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        DialogTheme.StyleLabel(keyLabel);
        _keyBox.Location = new Point(112, 64);
        _keyBox.Size = new Size(256, 28);
        _keyBox.UseSystemPasswordChar = true;
        _keyBox.PlaceholderText = "留空表示不修改";
        DialogTheme.StyleTextBox(_keyBox);
        _keyBox.TextChanged += (_, _) =>
        {
            if (_keyBox.TextLength > 0)
            {
                _clearPending = false;
                _clear.Text = "清除已保存的 Key";
                _keyStatus.Text = $"将保存：{ProtectedKey.MaskTail(_keyBox.Text.Trim())}";
            }
            else
            {
                RefreshKeyStatus();
            }
        };

        _clear.Location = new Point(376, 64);
        _clear.Size = new Size(126, 28);
        _clear.Text = "清除已保存的 Key";
        _clear.Enabled = settings.TranslateApiKeyProtected.Length > 0;
        DialogTheme.StyleButton(_clear);
        _clear.Click += (_, _) =>
        {
            _clearPending = !_clearPending;
            if (_clearPending)
            {
                _keyBox.Clear();
                _clear.Text = "撤销清除";
            }
            else
            {
                _clear.Text = "清除已保存的 Key";
            }
            RefreshKeyStatus();
        };

        _keyStatus.Location = new Point(112, 96);
        _keyStatus.Size = new Size(390, 20);
        DialogTheme.StyleMuted(_keyStatus);

        var urlLabel = new Label
        {
            Text = "接口地址：",
            Location = new Point(18, 124),
            Size = new Size(90, 24),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        DialogTheme.StyleLabel(urlLabel);

        // 留空 = 官方端点; 填本机地址即可让文字不出本机 (模型由用户自己的服务提供)
        _urlBox.Location = new Point(112, 122);
        _urlBox.Size = new Size(390, 28);
        _urlBox.Text = settings.TranslateBaseUrl;
        _urlBox.PlaceholderText = "留空 = DeepSeek 官方；本机例 http://127.0.0.1:11434/v1";
        DialogTheme.StyleTextBox(_urlBox);
        _urlBox.TextChanged += (_, _) => RefreshModelPlaceholder();

        var modelLabel = new Label
        {
            Text = "模型：",
            Location = new Point(18, 160),
            Size = new Size(90, 24),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        DialogTheme.StyleLabel(modelLabel);
        _modelBox.Location = new Point(112, 158);
        _modelBox.Size = new Size(390, 28);
        _modelBox.Text = settings.TranslateModel;
        _modelBox.PlaceholderText = TranslateClient.DefaultModel;
        DialogTheme.StyleTextBox(_modelBox);
        RefreshModelPlaceholder();

        var targetLabel = new Label
        {
            Text = "目标语言：",
            Location = new Point(18, 198),
            Size = new Size(90, 24),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        DialogTheme.StyleLabel(targetLabel);
        _targetBox.Location = new Point(112, 196);
        _targetBox.Size = new Size(390, 28);
        _targetBox.DropDownStyle = ComboBoxStyle.DropDown;
        _targetBox.Items.AddRange([
            AppSettings.AutoTranslateTarget, "English", "简体中文", "日本語", "한국어",
        ]);
        _targetBox.Text = string.IsNullOrWhiteSpace(settings.TranslateTargetLanguage)
            ? AppSettings.AutoTranslateTarget
            : settings.TranslateTargetLanguage;
        DialogTheme.StyleComboBox(_targetBox);

        // ===== 离线模型包 =====
        _offline.Location = new Point(18, 232);
        _offline.Size = new Size(484, 24);
        _offline.Text = "使用本机离线翻译模型（中↔英，不联网）";
        _offline.Checked = settings.PreferOfflineTranslation;
        DialogTheme.StyleCheckBox(_offline);

        _offlineStatus.Location = new Point(18, 258);
        _offlineStatus.Size = new Size(340, 24);
        DialogTheme.StyleMuted(_offlineStatus);

        _offlineButton.Location = new Point(376, 256);
        _offlineButton.Size = new Size(126, 28);
        DialogTheme.StyleButton(_offlineButton);
        _offlineButton.Click += OnOfflineButtonClick;

        _offlineProgress.Location = new Point(18, 286);
        _offlineProgress.Size = new Size(484, 20);
        _offlineProgress.AutoEllipsis = true;   // 模型目录可能很长, 超出时显示省略号而不是截断成半个路径
        DialogTheme.StyleMuted(_offlineProgress);
        _offlineProgress.Text = $"下载约 {PackMegabytes} MB，只需一次；下载后翻译完全离线。";

        _consent.Location = new Point(18, 314);
        _consent.Size = new Size(484, 26);
        _consent.Text = $"允许把识别出的文字发送到 {host} 进行翻译";
        _consent.Checked = settings.TranslateConsentGiven;
        DialogTheme.StyleCheckBox(_consent);

        // 用法只在这里说一次: 结果窗口里"单击=复制"不会变, 翻译靠悬停按钮/右键/T,
        // 用户不必再去设置里二选一。
        var usage = new Label
        {
            Text = "用法：鼠标移到识别结果中的文字块，点右侧「译」；也可右键菜单或按 T。",
            Location = new Point(18, 344),
            Size = new Size(484, 22),
        };
        DialogTheme.StyleMuted(usage);

        var keyHint = new Label
        {
            Text = "Key 只保存在本机（DPAPI 加密）；本机模型/离线模型通常不需要 Key。",
            Location = new Point(18, 368),
            Size = new Size(484, 22),
        };
        DialogTheme.StyleMuted(keyHint);

        var ok = new Button
        {
            Text = "保存",
            DialogResult = DialogResult.OK,
            Location = new Point(320, 400),
            Size = new Size(80, 30),
        };
        _okButton = ok;
        var cancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Location = new Point(410, 400),
            Size = new Size(80, 30),
        };
        ok.Click += (_, _) => SaveSettings();
        DialogTheme.StyleButton(ok, primary: true);
        DialogTheme.StyleButton(cancel);

        Controls.AddRange([
            tip, keyLabel, _keyBox, _clear, _keyStatus, urlLabel, _urlBox,
            modelLabel, _modelBox, targetLabel, _targetBox,
            _offline, _offlineStatus, _offlineButton, _offlineProgress,
            _consent, usage, keyHint, ok, cancel,
        ]);
        AcceptButton = ok;
        CancelButton = cancel;

        // 关窗即取消下载: 否则后台还在往模型目录写文件, 下一次打开设置会看到"半个包"
        FormClosed += (_, _) => _downloadCts?.Cancel();

        RefreshKeyStatus();
        RefreshOfflineStatus();
    }

    /// <summary>离线包体积 (MB, 界面文案与确认框共用一份换算)</summary>
    private static long PackMegabytes => OfflineTranslationPack.TotalDownloadBytes / (1024 * 1024);

    /// <summary>下载 / 删除 二选一 (按当前安装状态决定)</summary>
    private async void OnOfflineButtonClick(object? sender, EventArgs e)
    {
        if (_downloadInProgress)
            return;

        if (OfflineTranslationPack.IsFullyInstalled)
        {
            var confirmDelete = MessageBox.Show(this,
                "删除后离线翻译不可用，需要时可重新下载（约 330 MB）。是否删除？",
                "SnipasteOCR", MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);
            if (confirmDelete != DialogResult.OK)
                return;

            // 先释放已加载的 session, 否则 Windows 会锁住 onnx 文件导致删不掉
            LocalTranslation.Release();
            OfflineTranslationPack.Delete();
            _offline.Checked = false;
            _offlineProgress.Text = "已删除，可随时重新下载。";
            RefreshOfflineStatus();
            return;
        }

        var confirm = MessageBox.Show(this,
            $"将从 {OfflineTranslationPack.Host} 下载约 {PackMegabytes} MB 的翻译模型（中↔英），" +
            "只下载一次并保存在本机；下载完成后翻译不需要联网，也不需要 API Key。\n\n" +
            "是否继续？",
            "下载离线翻译包", MessageBoxButtons.OKCancel, MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button1);
        if (confirm != DialogResult.OK)
            return;

        _downloadInProgress = true;
        _downloadCts = new CancellationTokenSource();
        _offlineButton.Enabled = false;
        _offlineButton.Text = "下载中…";
        _okButton.Enabled = false;
        _offlineProgress.Text = "准备下载…";

        var progress = new Progress<double>(value =>
            _offlineProgress.Text = $"下载中 {value:P0}…  （可关闭窗口取消）");

        try
        {
            await OfflineTranslationPack.DownloadAsync(progress, _downloadCts.Token);
            _offline.Checked = true;
            _offlineProgress.Text = "下载完成，保存后即可离线翻译。";
        }
        catch (OperationCanceledException)
        {
            _offlineProgress.Text = "下载已取消（已完成的文件会保留，重试时继续）。";
        }
        catch (Exception ex)
        {
            AppLog.Write("离线翻译包下载", ex);
            _offlineProgress.Text = "下载失败，请检查网络后重试。";
            MessageBox.Show(this, "下载失败：" + ex.Message,
                "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _downloadInProgress = false;
            _downloadCts?.Dispose();
            _downloadCts = null;
            _offlineButton.Enabled = true;
            _okButton.Enabled = true;
            RefreshOfflineStatus();
        }
    }

    /// <summary>保存设置; 校验失败时保持对话框打开, 不让本次输入丢失</summary>
    private void SaveSettings()
    {
        string baseUrl = _urlBox.Text.Trim();
        if (baseUrl.Length > 0 && !TranslateClient.TryResolveEndpoint(baseUrl, out _))
        {
            // 非法地址不能放行: 运行期会直接失败, 不如在这里说清楚
            MessageBox.Show(this,
                "接口地址需以 http:// 或 https:// 开头；留空则使用 DeepSeek 官方端点。",
                "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }

        bool custom = TranslateClient.IsCustomEndpoint(baseUrl);
        string model = _modelBox.Text.Trim();
        if (custom && model.Length == 0)
        {
            // 本机服务的模型名必须由用户给出; 回退成 deepseek-flash 只会得到 404
            MessageBox.Show(this,
                "使用本机模型时请填写模型名（例如 qwen3:4b），不能留空。",
                "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }
        if (model.Length == 0)
            model = TranslateClient.DefaultModel;

        string target = _targetBox.Text.Trim();
        if (target.Length == 0)
            target = AppSettings.AutoTranslateTarget;

        if (_offline.Checked && !OfflineTranslationPack.IsFullyInstalled)
        {
            // 勾了离线却没有模型时, 运行时不会回退云端, 只会报错; 不如现在说清楚
            MessageBox.Show(this,
                "已勾选离线翻译，但离线包还没下载完成，请先点「下载」。",
                "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }

        if (_offline.Checked && !LocalTranslation.IsSupportedTarget(target))
        {
            MessageBox.Show(this,
                "离线模型只支持中文与英文互译，请把目标语言改为「自动」/English/简体中文，" +
                "或取消勾选离线翻译。",
                "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }

        string protectedKey = _clearPending ? "" : SettingsStore.Current.TranslateApiKeyProtected;

        string typed = _keyBox.Text.Trim();
        if (typed.Length > 0)
        {
            protectedKey = ProtectedKey.Protect(typed);
            if (protectedKey.Length == 0)
            {
                MessageBox.Show(this,
                    "无法安全保存 API Key（系统加密接口不可用），请稍后重试。",
                    "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
                return;
            }
        }

        SettingsStore.Update(s =>
        {
            s.TranslateApiKeyProtected = protectedKey;
            s.TranslateBaseUrl = baseUrl;
            s.TranslateModel = model;
            s.TranslateTargetLanguage = target;
            s.PreferOfflineTranslation = _offline.Checked;
            s.TranslateConsentGiven = _consent.Checked;
        });

        DialogResult = DialogResult.OK;
    }

    /// <summary>离线包状态 + 按钮文案 (下载/删除) 一起刷新, 避免出现"已下载但仍显示下载"</summary>
    private void RefreshOfflineStatus()
    {
        bool installed = OfflineTranslationPack.IsFullyInstalled;
        _offlineStatus.Text = installed
            ? "离线包：已下载"
            : "离线包：未下载";
        _offlineButton.Text = installed ? "删除" : "下载";

        if (_downloadInProgress)
            return;

        // 已安装时显示真实落点 (便携目录或 AppData), 免得用户找不到那 330MB
        _offlineProgress.Text = installed
            ? "模型目录：" + OfflineTranslationPack.DirectoryOf(OfflineDirection.EnZh)
            : $"下载约 {PackMegabytes} MB，只需一次；下载后翻译完全离线。";
    }

    /// <summary>模型名占位符跟随接口地址: 本机服务不可能叫 deepseek-flash, 照着填必然失败</summary>
    private void RefreshModelPlaceholder()
        => _modelBox.PlaceholderText = TranslateClient.IsCustomEndpoint(_urlBox.Text)
            ? "如 qwen3:4b（本机服务里的模型名）"
            : TranslateClient.DefaultModel;

    /// <summary>显示 Key 的真实保存状态: 已保存/未配置/换账户后无法解密</summary>
    private void RefreshKeyStatus()
    {
        if (_clearPending)
        {
            _keyStatus.Text = "保存后将清除已保存的 Key";
            return;
        }

        string stored = SettingsStore.Current.TranslateApiKeyProtected;
        if (stored.Length == 0)
        {
            _keyStatus.Text = "未配置";
            return;
        }

        _keyStatus.Text = ProtectedKey.TryUnprotect(stored, out string plain)
            ? $"已保存：{ProtectedKey.MaskTail(plain)}"
            : "已保存但无法解密（换机器/账户），请重新输入";
    }
}
