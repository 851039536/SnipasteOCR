namespace SnipasteOcr;

/// <summary>一次离线翻译的执行计划: 方向 + 已切好的句子 + 译文拼接方式。</summary>
internal sealed record OfflinePlan(OfflineDirection Direction, IReadOnlyList<string> Sentences, string Joiner);

/// <summary>
/// 本机离线翻译 (OPUS-MT int8 ONNX) 的入口。
///
/// 三个产品层面的规则:
/// - **只有中英互译**: 模型是按方向训练的, 目标语言不是中文/英文时直接报错, 不猜;
/// - **启用后绝不回退云端**: 离线包缺失或方向不支持时返回错误提示, 而不是悄悄把文字发给接口地址
///   —— 用户勾"离线"的本意就是不出本机;
/// - 引擎按方向缓存: 每个方向 3 个 session 约 170MB 内存、首次加载约 1.7 秒, 不能每句重建。
/// </summary>
internal static class LocalTranslation
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly object EngineLock = new();
    private static readonly Dictionary<OfflineDirection, MarianTranslator> Engines = [];

    /// <summary>目标语言是否落在离线包能力范围内</summary>
    public static bool IsSupportedTarget(string target)
    {
        string value = target?.Trim() ?? "";
        return value.Contains('中')
               || value.Contains("English", StringComparison.OrdinalIgnoreCase)
               || value.Contains("英文", StringComparison.Ordinal);
    }

    /// <summary>
    /// 生成执行计划; 失败时 <paramref name="error"/> 是可以直接显示在状态栏的中文提示。
    /// </summary>
    public static bool TryCreatePlan(string text, string target, out OfflinePlan plan, out string? error)
    {
        plan = null!;
        error = null;

        string value = target?.Trim() ?? "";
        bool toChinese;
        OfflineDirection direction;
        if (value.Contains('中'))
        {
            toChinese = true;
            direction = OfflineDirection.EnZh;
        }
        else if (value.Contains("English", StringComparison.OrdinalIgnoreCase) ||
                 value.Contains("英文", StringComparison.Ordinal))
        {
            toChinese = false;
            direction = OfflineDirection.ZhEn;
        }
        else
        {
            error = "离线翻译包只支持中文与英文互译，请在翻译设置里把目标语言设为「自动」或中文/英文。";
            return false;
        }

        if (!OfflineTranslationPack.IsInstalled(direction))
        {
            error = "离线翻译包未安装，请打开托盘「翻译设置…」下载（启用离线模式时不会把文字发到云端）。";
            return false;
        }

        var sentences = MarianText.SplitSentences(text);
        if (sentences.Count == 0)
        {
            error = "没有可翻译的文本。";
            return false;
        }

        // 中文不用空格分隔译句; 英文必须加, 否则相邻句子会粘在一起
        plan = new OfflinePlan(direction, sentences, toChinese ? "" : " ");
        return true;
    }

    /// <summary>按计划逐句翻译并拼接; 任何异常都转成可展示的失败结果</summary>
    public static async Task<TranslateResult> RunAsync(OfflinePlan plan, CancellationToken cancellationToken)
    {
        try
        {
            // 加载包含 3 个 session 的构建, 必须在后台线程: UI 线程同步加载会冻住译文窗口约 2 秒
            var engine = await Task.Run(() => GetEngine(plan.Direction), cancellationToken)
                .ConfigureAwait(false);

            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var parts = new List<string>(plan.Sentences.Count);
                int tokens = 0;
                foreach (string sentence in plan.Sentences)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (text, used) = engine.Translate(sentence);
                    if (text.Length > 0)
                        parts.Add(text);
                    tokens += used;
                }

                string joined = string.Join(plan.Joiner, parts).Trim();
                return joined.Length == 0
                    ? TranslateResult.Fail("离线模型没有返回译文。")
                    : new TranslateResult(true, joined, null, 0, tokens);
            }
            finally
            {
                Gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return TranslateResult.Fail("翻译已取消。");
        }
        catch (Exception ex)
        {
            // 模型文件损坏/内存不足/DirectML 缺失等: 写日志便于排查, 界面只给可操作提示
            AppLog.Write("离线翻译", ex);
            return TranslateResult.Fail($"离线翻译失败：{ex.Message}");
        }
    }

    private static MarianTranslator GetEngine(OfflineDirection direction)
    {
        lock (EngineLock)
        {
            if (!Engines.TryGetValue(direction, out var engine))
            {
                engine = new MarianTranslator(OfflineTranslationPack.DirectoryOf(direction));
                Engines[direction] = engine;
            }
            return engine;
        }
    }

    /// <summary>释放已加载的模型 (设置里删除离线包后调用, 否则 Windows 会锁住目录删不掉)</summary>
    public static void Release()
    {
        lock (EngineLock)
        {
            foreach (var engine in Engines.Values)
                engine.Dispose();
            Engines.Clear();
        }
    }
}
