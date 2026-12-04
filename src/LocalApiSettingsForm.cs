using SnipasteOcr.Annotations;

namespace SnipasteOcr;

/// <summary>
/// 本机 API 设置对话框: 启用/知情同意/端口/Token/云端授权, 并显示**实际运行状态**。
///
/// 为什么单独一个 Form 而不塞进翻译设置: 翻译设置已经排满 520×440, 而这是一条
/// 新的数据出口, 需要自己的知情同意文案与 Token 管理; 混在一起会让"允许联网翻译"
/// 与"允许本机程序调用"看起来像同一件事。
///
/// "不骗人"约定 (与开机自启/防休眠一致): 状态栏显示的是服务器真实状态, 由 Program 传入;
/// 保存后启动失败时 Program 会把设置改回未启用并明确提示, 不会只留一个勾选着的复选框。
/// </summary>
public sealed class LocalApiSettingsForm : Form
{
    private readonly CheckBox _enable = new();
    private readonly CheckBox _consent = new();
    private readonly TextBox _portBox = new();
    private readonly Label _portHint = new();
    private readonly TextBox _tokenBox = new();
    private readonly Button _copyToken = new();
    private readonly Button _regenerate = new();
    private readonly CheckBox _allowCloud = new();
    private readonly Label _status = new();
    private readonly Label _example = new();
    private readonly Button _ok;

    /// <summary>明文 Token (只在内存里; 落盘走 DPAPI)</summary>
    private string _token = "";

    /// <summary>Token 是否被改过 (改过才需要重新加密落盘)</summary>
    private bool _tokenDirty;

    // ===== 测试钩子 (仅 InteractiveTests 使用, 生产路径不得调用) =====
    internal string TokenStatusForTest => _tokenBox.Text;
    internal string StatusForTest => _status.Text;
    internal string PortForTest => _portBox.Text;
    internal bool EnableCheckedForTest => _enable.Checked;
    internal string TokenPlainForTest => _token;

    /// <param name="running">服务器当前是否在运行</param>
    /// <param name="activePort">实际监听端口 (未运行时为 0)</param>
    /// <param name="lastError">最近一次启动失败原因</param>
    public LocalApiSettingsForm(bool running, int activePort, string? lastError)
    {
        var settings = SettingsStore.Current;

        Text = "SnipasteOCR - 本机 API";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        ClientSize = new Size(540, 452);
        Font = UiFont.Create(12f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        DialogTheme.StyleForm(this);

        var tip = new Label
        {
            Text = "本机 API 只监听 127.0.0.1，其它电脑无法访问；但本机任何程序拿到 Token 后" +
                   "都能让它翻译文本。默认关闭，开启需单独同意。",
            Location = new Point(18, 10),
            Size = new Size(504, 44),
        };
        DialogTheme.StyleMuted(tip);

        _enable.Location = new Point(18, 58);
        _enable.Size = new Size(504, 24);
        _enable.Text = "启用本机 API（仅 127.0.0.1）";
        _enable.Checked = settings.LocalApiEnabled;
        DialogTheme.StyleCheckBox(_enable);

        _consent.Location = new Point(18, 84);
        _consent.Size = new Size(504, 24);
        _consent.Text = "我了解本机其它程序可以调用翻译";
        _consent.Checked = settings.LocalApiConsentGiven;
        DialogTheme.StyleCheckBox(_consent);

        var portLabel = new Label
        {
            Text = "端口：",
            Location = new Point(18, 118),
            Size = new Size(56, 24),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        DialogTheme.StyleLabel(portLabel);

        _portBox.Location = new Point(76, 116);
        _portBox.Size = new Size(84, 28);
        _portBox.Text = settings.LocalApiPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        DialogTheme.StyleTextBox(_portBox);

        _portHint.Location = new Point(170, 118);
        _portHint.Size = new Size(352, 24);
        _portHint.Text = "1024–65535；改端口或 Token 会重启服务";
        DialogTheme.StyleMuted(_portHint);

        var tokenLabel = new Label
        {
            Text = "Token：",
            Location = new Point(18, 154),
            Size = new Size(56, 24),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        DialogTheme.StyleLabel(tokenLabel);

        if (ProtectedKey.TryUnprotect(settings.LocalApiTokenProtected, out string existing))
            _token = existing;

        _tokenBox.Location = new Point(76, 152);
        _tokenBox.Size = new Size(250, 28);
        _tokenBox.ReadOnly = true;
        _tokenBox.TabStop = true;
        DialogTheme.StyleTextBox(_tokenBox);

        _copyToken.Location = new Point(334, 152);
        _copyToken.Size = new Size(64, 28);
        _copyToken.Text = "复制";
        DialogTheme.StyleButton(_copyToken);
        _copyToken.Click += (_, _) => CopyToken();

        _regenerate.Location = new Point(404, 152);
        _regenerate.Size = new Size(118, 28);
        _regenerate.Text = "重新生成";
        DialogTheme.StyleButton(_regenerate);
        _regenerate.Click += (_, _) => Regenerate();

        var tokenHint = new Label
        {
            Text = "请求需带 Authorization: Bearer <token>；Token 加密保存在本机。",
            Location = new Point(76, 182),
            Size = new Size(446, 22),
        };
        DialogTheme.StyleMuted(tokenHint);

        _allowCloud.Location = new Point(18, 212);
        _allowCloud.Size = new Size(504, 26);
        _allowCloud.Checked = settings.LocalApiAllowCloud;
        _allowCloud.Text = $"允许本机应用使用云端翻译（{TranslateClient.DisplayHost(settings.TranslateBaseUrl)}）";
        DialogTheme.StyleCheckBox(_allowCloud);

        var cloudHint = new Label
        {
            Text = "离线模型与自建本机接口不受此开关限制；离线模式永不回退云端。",
            Location = new Point(36, 238),
            Size = new Size(486, 22),
        };
        DialogTheme.StyleMuted(cloudHint);

        _status.Location = new Point(18, 268);
        _status.Size = new Size(504, 24);
        _status.AutoEllipsis = true;
        DialogTheme.StyleMuted(_status);

        _example.Location = new Point(18, 300);
        _example.Size = new Size(504, 86);
        _example.Font = UiFont.Create(10f);
        DialogTheme.StyleMuted(_example);

        _ok = new Button
        {
            Text = "保存",
            DialogResult = DialogResult.OK,
            Location = new Point(330, 406),
            Size = new Size(84, 30),
        };
        var cancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Location = new Point(420, 406),
            Size = new Size(84, 30),
        };
        _ok.Click += (_, _) => SaveSettings();
        DialogTheme.StyleButton(_ok, primary: true);
        DialogTheme.StyleButton(cancel);

        Controls.AddRange([
            tip, _enable, _consent, portLabel, _portBox, _portHint,
            tokenLabel, _tokenBox, _copyToken, _regenerate, tokenHint,
            _allowCloud, cloudHint, _status, _example, _ok, cancel,
        ]);
        AcceptButton = _ok;
        CancelButton = cancel;

        _portBox.TextChanged += (_, _) => RefreshExample();
        RefreshTokenStatus();
        RefreshStatus(running, activePort, lastError);
        RefreshExample();
    }

    /// <summary>状态栏只讲事实: 运行中显示真实端口, 失败显示原因</summary>
    private void RefreshStatus(bool running, int activePort, string? lastError)
    {
        if (running)
        {
            _status.Text = $"状态：运行中 · {LocalApiHttp.LoopbackHostText(activePort)}";
            return;
        }

        // 已明确关闭时不要再展示上一次的启动失败原因 —— 那会让人以为现在仍然失败
        if (!_enable.Checked)
        {
            _status.Text = "状态：已停止";
            return;
        }

        _status.Text = string.IsNullOrWhiteSpace(lastError)
            ? "状态：已停止（尚未启动）"
            : "状态：启动失败 · " + lastError;
    }

    private void RefreshTokenStatus()
        => _tokenBox.Text = _token.Length == 0 ? "未生成（保存时自动生成）" : ProtectedKey.MaskTail(_token);

    /// <summary>示例跟随端口; 端口非法时仍显示默认值, 不让示例变成空链接</summary>
    private void RefreshExample()
    {
        int port = int.TryParse(_portBox.Text.Trim(), out int parsed) && parsed is >= 1024 and <= 65535
            ? parsed
            : AppSettings.DefaultLocalApiPort;

        _example.Text =
            "示例（PowerShell）：\n" +
            $"curl.exe -H \"Authorization: Bearer <token>\" {LocalApiHttp.LoopbackBaseUrl(port)}/health\n" +
            $"curl.exe -H \"Authorization: Bearer <token>\" -H \"Content-Type: application/json\" " +
            $"-d '{{\"text\":\"Hello\",\"target\":\"zh\"}}' {LocalApiHttp.LoopbackBaseUrl(port)}/v1/translate";
    }

    private void CopyToken()
    {
        if (_token.Length == 0)
        {
            GenerateToken();
            _status.Text = "状态：已生成新 Token（保存后生效）";
        }

        try
        {
            Clipboard.SetText(_token);
            _status.Text = "已复制 Token 到剪贴板";
        }
        catch
        {
            // 剪贴板被占用: 如实提示, 不假装复制成功
            _status.Text = "复制失败：剪贴板正被其它程序占用";
        }
    }

    private void Regenerate()
    {
        var confirm = MessageBox.Show(this,
            "重新生成后，正在使用旧 Token 的脚本会立即失效（返回 401）。是否继续？",
            "重新生成 Token", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.OK)
            return;

        GenerateToken();
        _status.Text = "状态：已生成新 Token（保存后生效）";
    }

    private void GenerateToken()
    {
        string token = LocalApiServer.GenerateToken();
        _token = token;
        _tokenDirty = true;
        RefreshTokenStatus();
    }

    /// <summary>保存设置; 校验失败时保持对话框打开, 不让本次输入丢失</summary>
    private void SaveSettings()
    {
        if (!int.TryParse(_portBox.Text.Trim(), out int port) || port is < 1024 or > 65535)
        {
            MessageBox.Show(this, "端口必须是 1024–65535 之间的整数。",
                "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }

        if (_enable.Checked && !_consent.Checked)
        {
            // 启用本机 API 会让后台程序把文本交给本程序; 没有知情同意就不放行
            MessageBox.Show(this,
                "启用本机 API 前，请先勾选“我了解本机其它程序可以调用翻译”。",
                "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }

        var settings = SettingsStore.Current;
        if (_allowCloud.Checked && !TranslateClient.IsCustomEndpoint(settings.TranslateBaseUrl) &&
            !settings.TranslateConsentGiven)
        {
            MessageBox.Show(this,
                "云端翻译还需要先在「翻译设置…」里同意联网。",
                "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }

        string protectedToken = settings.LocalApiTokenProtected;
        if (_enable.Checked && _token.Length == 0)
            GenerateToken();

        if (_tokenDirty)
        {
            protectedToken = ProtectedKey.Protect(_token);
            if (protectedToken.Length == 0)
            {
                MessageBox.Show(this,
                    "无法安全保存 Token（系统加密接口不可用），请稍后重试。",
                    "SnipasteOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
                return;
            }
        }

        SettingsStore.Update(s =>
        {
            s.LocalApiEnabled = _enable.Checked;
            s.LocalApiConsentGiven = _consent.Checked;
            s.LocalApiPort = port;
            s.LocalApiAllowCloud = _allowCloud.Checked;
            s.LocalApiTokenProtected = protectedToken;
        });

        DialogResult = DialogResult.OK;
    }
}
