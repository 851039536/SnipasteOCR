using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace SnipasteOcr;

/// <summary>Marian (OPUS-MT) 超参: 全部来自 config.json, 不要写死。</summary>
internal sealed class MarianConfig
{
    /// <summary>句末 id (Marian 通常为 0); 具体值由 config.json 覆盖</summary>
    public int EosId { get; init; }
    public int PadId { get; init; } = 65_000;
    public int DecoderStartId { get; init; } = 65_000;
    public int VocabSize { get; init; } = 65_001;
    public int DecoderHeads { get; init; } = 8;
    public int DModel { get; init; } = 512;

    /// <summary>bad_words_ids (本模型是 &lt;pad&gt;): 贪心时手动屏蔽, 否则偶发把 pad 当译文吐出来</summary>
    public HashSet<int> BadWords { get; } = [];

    public static MarianConfig Load(string directory)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "config.json")));
        var root = doc.RootElement;
        int GetInt(string name, int fallback)
            => root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt32() : fallback;

        var config = new MarianConfig
        {
            EosId = GetInt("eos_token_id", 0),
            PadId = GetInt("pad_token_id", 65_000),
            DecoderStartId = GetInt("decoder_start_token_id", 65_000),
            VocabSize = GetInt("vocab_size", 65_001),
            DecoderHeads = GetInt("decoder_attention_heads", 8),
            DModel = GetInt("d_model", 512),
        };

        if (root.TryGetProperty("bad_words_ids", out var bad) && bad.ValueKind == JsonValueKind.Array)
            foreach (var group in bad.EnumerateArray())
                foreach (var id in group.EnumerateArray())
                    config.BadWords.Add(id.GetInt32());
        return config;
    }
}

/// <summary>
/// spm id 与模型 id 的桥。
///
/// 这是本功能最重要的一处"静默错误源": config.vocab_size = 65001, 而 source.spm / target.spm
/// 只有约 32000 片; 模型真正的 id 空间是仓库里的 vocab.json (65001 条)。
/// 例: "▁你好" 在 target.spm 里是 2550, 在 vocab.json 里是 5359; "&lt;/s&gt;" 在 spm 是 2, 在模型里是 0。
/// 直接把 spm id 喂进模型不会抛异常, 只会得到"和 大 大说和;"这类通顺但完全不相关的译文 ——
/// 所以编码走 spm → 片名 → vocab.json id, 解码反向映射回 spm 再交给 spm.Decode。
/// </summary>
internal sealed class VocabBridge
{
    private readonly Dictionary<string, int> _pieceToModel;
    private readonly Dictionary<int, string> _modelToPiece;
    private readonly Dictionary<string, int> _pieceToSpm = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _spmToPiece = new();

    public VocabBridge(string directory, SentencePieceTokenizer spm)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "vocab.json")));
        int count = doc.RootElement.GetPropertyCount();
        _pieceToModel = new Dictionary<string, int>(count, StringComparer.Ordinal);
        _modelToPiece = new Dictionary<int, string>(count);
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            int id = property.Value.GetInt32();
            _pieceToModel[property.Name] = id;
            _modelToPiece[id] = property.Name;
        }

        if (spm.Vocabulary is { } vocabulary)
            foreach (var (piece, id) in vocabulary)
            {
                _pieceToSpm[piece] = id;
                _spmToPiece[id] = piece;
            }
    }

    public string PieceOf(int modelId) => _modelToPiece.TryGetValue(modelId, out var piece) ? piece : $"<{modelId}?>";

    /// <summary>spm id → 模型 id; 对不上的片退回 unk=1 (与 SentencePiece 自身行为一致)</summary>
    public int ToModelId(int spmId)
        => _spmToPiece.TryGetValue(spmId, out var piece) && _pieceToModel.TryGetValue(piece, out int modelId)
            ? modelId
            : 1;

    /// <summary>模型 id → 文本: 先映射回 spm id 再让 spm 解码, ▁ 与 byte-fallback 规则才一致</summary>
    public string Decode(IReadOnlyList<int> modelIds, SentencePieceTokenizer spm)
    {
        var spmIds = new List<int>(modelIds.Count);
        var unmatched = new StringBuilder();
        foreach (int id in modelIds)
        {
            if (!_modelToPiece.TryGetValue(id, out var piece))
                continue;
            if (_pieceToSpm.TryGetValue(piece, out int spmId))
                spmIds.Add(spmId);
            else
                unmatched.Append(piece.Replace('▁', ' '));   // 目标 spm 里没有的片只能原样拼
        }

        string text = spmIds.Count > 0 ? spm.Decode(spmIds, considerSpecialTokens: false) : "";
        return (text + unmatched).Replace('▁', ' ').Trim();
    }
}

/// <summary>
/// OPUS-MT (Marian) 的 ONNX 推理: 编码 + 贪心解码 (beam=1)。
///
/// 三个必须遵守的实测结论:
/// 1. 用拆分版 `decoder_model` + `decoder_with_past_model`, **不要用 merged** ——
///    merged 的 If 分支在 ORT 上会把 encoder past 透传出坏形状, 或直接报零维 Reshape;
/// 2. `Run` 返回的张量底层随结果集释放而失效, 当作下一轮输入前必须拷贝;
/// 3. 输入输出一律按名字找, 不能按下标 —— decoder 的输入顺序是
///    [encoder_attention_mask, input_ids, encoder_hidden_states], 与直觉顺序不同。
/// </summary>
internal sealed class MarianTranslator : IDisposable
{
    private const int MaxNewTokens = 128;

    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoderFirst;
    private readonly InferenceSession _decoderPast;
    private readonly SentencePieceTokenizer _source;
    private readonly SentencePieceTokenizer _target;
    private readonly VocabBridge _sourceVocab;
    private readonly VocabBridge _targetVocab;
    private readonly MarianConfig _config;

    private readonly string _encoderInputIds;
    private readonly string _encoderMask;
    private readonly string _encoderOutput;
    private readonly string[] _firstPresent;
    private readonly string[] _pastNames;
    private readonly string[] _pastPresent;
    private readonly string _logitsName;

    public MarianTranslator(string directory)
    {
        // 必须在创建任何 ORT 类型之前: 单文件发布下原生库要由我们从嵌入资源解压并注册解析器
        OnnxNativeLoader.EnsureLoaded();

        _config = MarianConfig.Load(directory);

        // 线程数取一半: ONNX 默认吃满所有核, 会和 UI 线程抢 CPU 导致拖动卡顿
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
        };
        _encoder = new InferenceSession(Path.Combine(directory, "encoder_model_quantized.onnx"), options);
        _decoderFirst = new InferenceSession(Path.Combine(directory, "decoder_model_quantized.onnx"), options);
        _decoderPast = new InferenceSession(Path.Combine(directory, "decoder_with_past_model_quantized.onnx"), options);

        _source = SpmLoader.Open(Path.Combine(directory, "source.spm"));
        _target = SpmLoader.Open(Path.Combine(directory, "target.spm"));
        _sourceVocab = new VocabBridge(directory, _source);
        _targetVocab = new VocabBridge(directory, _target);

        var encoderInputs = _encoder.InputMetadata.Keys.ToArray();
        _encoderInputIds = encoderInputs.First(n => n == "input_ids");
        _encoderMask = encoderInputs.First(n => n.EndsWith("attention_mask", StringComparison.Ordinal));
        _encoderOutput = _encoder.OutputMetadata.Keys.First(n => n.Contains("hidden", StringComparison.Ordinal));

        _firstPresent = _decoderFirst.OutputMetadata.Keys
            .Where(n => n.StartsWith("present", StringComparison.Ordinal)).ToArray();
        _pastNames = _decoderPast.InputMetadata.Keys
            .Where(n => n.StartsWith("past_key_values", StringComparison.Ordinal)).ToArray();
        _pastPresent = _decoderPast.OutputMetadata.Keys
            .Where(n => n.StartsWith("present", StringComparison.Ordinal)).ToArray();
        _logitsName = _decoderPast.OutputMetadata.Keys.First(n => n.Contains("logits", StringComparison.Ordinal));
    }

    /// <summary>翻译一句 (调用方负责按句切分与串行化)</summary>
    public (string Text, int Tokens) Translate(string text)
    {
        var sourceIds = _source.EncodeToIds(text).Select(id => (long)_sourceVocab.ToModelId(id)).ToArray();
        if (sourceIds.Length == 0)
            return ("", 0);

        int length = sourceIds.Length;
        var mask = new DenseTensor<long>(Enumerable.Repeat(1L, length).ToArray(), [1, length]);

        using var encoded = _encoder.Run(
        [
            NamedOnnxValue.CreateFromTensor(_encoderInputIds, new DenseTensor<long>(sourceIds, [1, length])),
            NamedOnnxValue.CreateFromTensor(_encoderMask, mask),
        ], [_encoderOutput]);

        var hidden = NamedOnnxValue.CreateFromTensor(
            "encoder_hidden_states", Clone(encoded.First(r => r.Name == _encoderOutput).AsTensor<float>()));

        var generated = GreedyDecode(hidden, mask);
        return (_targetVocab.Decode(generated, _target), generated.Count);
    }

    private List<int> GreedyDecode(NamedOnnxValue hidden, DenseTensor<long> maskTensor)
    {
        var generated = new List<int>();
        var mask = NamedOnnxValue.CreateFromTensor("encoder_attention_mask", maskTensor);

        // 首轮: decoder 只吃一个 decoder_start token (= pad)
        int next;
        List<NamedOnnxValue> past;
        using (var first = _decoderFirst.Run(
        [
            NamedOnnxValue.CreateFromTensor("input_ids",
                new DenseTensor<long>(new[] { (long)_config.DecoderStartId }, [1, 1])),
            hidden,
            mask,
        ], _firstPresent.Prepend(_logitsName).ToArray()))
        {
            next = ArgMax(first.First(r => r.Name == _logitsName).AsTensor<float>());
            past = _pastNames
                .Select(n => NamedOnnxValue.CreateFromTensor(
                    n, Clone(Find(first, "present" + n["past_key_values".Length..]))))
                .ToList();
        }

        if (next == _config.EosId)
            return generated;
        generated.Add(next);

        // 交叉注意力的 K/V 只依赖 encoder 输出: 首轮算完就固定复用 (with_past 也不再输出它们)
        var encoderPast = new Dictionary<string, NamedOnnxValue>();
        for (int i = 0; i < _pastNames.Length; i++)
            if (_pastNames[i].Contains(".encoder.", StringComparison.Ordinal))
                encoderPast[_pastNames[i]] = past[i];

        var outNames = _pastPresent.Prepend(_logitsName).ToArray();
        while (generated.Count < MaxNewTokens)
        {
            var inputs = new List<NamedOnnxValue>(2 + past.Count)
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(new[] { (long)next }, [1, 1])),
                mask,
            };
            inputs.AddRange(past);

            using var step = _decoderPast.Run(inputs, outNames);
            next = ArgMax(step.First(r => r.Name == _logitsName).AsTensor<float>());
            if (next == _config.EosId)
                break;
            generated.Add(next);

            var nextPast = new List<NamedOnnxValue>(_pastNames.Length);
            foreach (var name in _pastNames)
                nextPast.Add(encoderPast.TryGetValue(name, out var cached)
                    ? cached
                    : NamedOnnxValue.CreateFromTensor(
                        name, Clone(Find(step, "present" + name["past_key_values".Length..]))));
            past = nextPast;
        }

        return generated;
    }

    private static Tensor<float> Find(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results, string name)
        => results.First(r => r.Name == name).AsTensor<float>();

    /// <summary>ORT 1.32 的结果张量是 OrtValueTensor, 直接当下一轮输入会抛 ArgumentOutOfRangeException</summary>
    private static DenseTensor<float> Clone(Tensor<float> tensor)
        => new(tensor.ToArray(), tensor.Dimensions.ToArray());

    /// <summary>logits 形状 [1, L, vocab], 取最后一个位置做 argmax, 并屏蔽 bad_words</summary>
    private int ArgMax(Tensor<float> logits)
    {
        int vocab = (int)logits.Dimensions[^1];
        int offset = ((int)logits.Length / vocab - 1) * vocab;
        int best = 0;
        float bestValue = float.NegativeInfinity;
        for (int i = 0; i < vocab; i++)
        {
            if (_config.BadWords.Contains(i))
                continue;
            float value = logits.GetValue(offset + i);
            if (value > bestValue)
            {
                bestValue = value;
                best = i;
            }
        }
        return best;
    }

    public void Dispose()
    {
        _encoder.Dispose();
        _decoderFirst.Dispose();
        _decoderPast.Dispose();
    }
}

/// <summary>sentencepiece 加载 (Marian 的 spm 是 unigram; 不添加 BOS, 源句末尾补 &lt;/s&gt;)</summary>
internal static class SpmLoader
{
    public static SentencePieceTokenizer Open(string path)
    {
        using var stream = File.OpenRead(path);
        return SentencePieceTokenizer.Create(
            stream, addBeginningOfSentence: false, addEndOfSentence: true, specialTokens: null);
    }
}

/// <summary>
/// 把一段 OCR 文本切成适合 NMT 的句子 (纯函数, 供离线断言)。
///
/// 为什么必须切: OPUS-MT 的训练与位置编码上限都在 512 token 级别, 整屏文字一次喂进去
/// 后段会被截断; 而且长句的译文质量明显差于逐句翻译。
/// 规则刻意保守: 只在明确的句末标点后切, 不切小数点/英文缩写里的点,
/// 单句超过 maxChars 时退化为按空格/长度硬切。
/// </summary>
internal static class MarianText
{
    public const int DefaultMaxChars = 240;

    public static IReadOnlyList<string> SplitSentences(string text, int maxChars = DefaultMaxChars)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            return result;

        foreach (string rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            var current = new StringBuilder();
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                current.Append(c);

                if (!IsSentenceEnd(c))
                    continue;
                if (c == '.' && !IsDotSentenceEnd(line, i))
                    continue;

                // 句末标点后面紧跟的收尾引号/括号属于同一句
                while (i + 1 < line.Length && IsClosing(line[i + 1]))
                {
                    current.Append(line[++i]);
                }

                Flush(result, current, maxChars);
            }

            Flush(result, current, maxChars);
        }

        return result;
    }

    private static bool IsSentenceEnd(char c)
        => c is '。' or '！' or '？' or '；' or '…' or '!' or '?' or ';' or '.';

    private static bool IsClosing(char c) => c is '"' or '\'' or '”' or '’' or '」' or '』' or ')' or '）' or '】';

    /// <summary>英文句点: 后面必须是空白/结束, 且紧邻的不是数字 (避开 3.14 与 v1.2)</summary>
    private static bool IsDotSentenceEnd(string line, int index)
    {
        if (index + 1 < line.Length && !char.IsWhiteSpace(line[index + 1]))
            return false;
        if (index > 0 && char.IsDigit(line[index - 1]))
            return false;
        return true;
    }

    private static void Flush(List<string> result, StringBuilder current, int maxChars)
    {
        string piece = current.ToString().Trim();
        current.Clear();
        if (piece.Length == 0)
            return;

        foreach (string chunk in Chunk(piece, maxChars))
            result.Add(chunk);
    }

    /// <summary>超长句退化为按空白切, 再不行就按长度硬切 (宁可断在词中, 也不能整段被模型截断)</summary>
    private static IEnumerable<string> Chunk(string piece, int maxChars)
    {
        if (piece.Length <= maxChars)
        {
            yield return piece;
            yield break;
        }

        int start = 0;
        while (start < piece.Length)
        {
            int length = Math.Min(maxChars, piece.Length - start);
            if (start + length < piece.Length)
            {
                int space = piece.LastIndexOf(' ', start + length - 1, length);
                if (space > start)
                    length = space - start + 1;
            }

            string chunk = piece.Substring(start, length).Trim();
            if (chunk.Length > 0)
                yield return chunk;
            start += length;
        }
    }
}
