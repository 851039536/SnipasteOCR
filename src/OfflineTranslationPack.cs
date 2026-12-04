using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace SnipasteOcr;

/// <summary>离线翻译包的方向 (每个方向是独立的 OPUS-MT 模型)。</summary>
internal enum OfflineDirection
{
    /// <summary>英文 → 简体中文</summary>
    EnZh,

    /// <summary>简体中文 → 英文</summary>
    ZhEn,
}

/// <summary>模型包里的一个文件: 本地相对路径 / 固定 SHA256 / 精确字节数。</summary>
/// <remarks>
/// 为什么连字节数也写死: 校验前先比大小可以跳过明显损坏的文件, 也便于"是否已安装"做零 IO 判断;
/// SHA256 则只在首次下载完成时校验一次 (每次启动对 170MB × 2 做哈希会让启动白等两秒)。
///
/// <see cref="RemotePath"/> 与 <see cref="RelativePath"/> 分开的原因:
/// 上游 ModelScope 仓库把三个 ONNX 权重放在 <c>onnx/</c> 子目录下, 而本地安装布局必须保持扁平 ——
/// <see cref="MarianTranslator"/> 是按 <c>目录 + 文件名</c> 直接加载的。把两者混成一个字段,
/// 要么下载 404, 要么把推理路径写死在子目录里。
/// </remarks>
internal sealed record OfflinePackFile(
    string RelativePath, string Sha256, long Size, string? RemotePath = null)
{
    /// <summary>下载源里的文件路径; 未单独指定时与本地相对路径相同</summary>
    public string DownloadPath => RemotePath ?? RelativePath;
}

/// <summary>
/// 离线翻译包 (OPUS-MT 中↔英 int8) 的清单、下载与安装状态。
///
/// 关键取舍:
/// - **模型不进 exe**: 两个方向合计约 345 MB, 内嵌会让单文件从 171 MB 涨到 500 MB 以上;
///   改为首次使用时从 ModelScope 下载到 %LOCALAPPDATA%, 不用则完全不占空间。
/// - **只有 ModelScope 一个来源**: huggingface.co 在部分网络下不可达, ModelScope 实测约 5 MB/s;
///   文件与哈希全部写死, 上游改动会显式报"校验失败"而不是让模型悄悄变样。
/// - 下载先写 `.part` 再原子改名, 中途断网/关窗不会留下半个 onnx 让推理崩在奇怪的地方。
/// </summary>
internal static class OfflineTranslationPack
{
    /// <summary>下载来源 (界面提示与知情同意文案共用)</summary>
    public const string Host = "www.modelscope.cn";

    private const string ModelsRoot = "https://www.modelscope.cn/api/v1/models";

    // 两个方向各自 7 个文件。哈希与大小来自 2026-12 实测下载 (int8 量化版)。
    // 三个 ONNX 权重在模型仓库的 onnx/ 子目录下 (2025-07 上游调整); 本地仍按扁平文件名存放,
    // 因为 MarianTranslator 是 "目录 + 文件名" 直接加载的。见 OfflinePackFile 的说明。
    private static readonly OfflinePackFile[] EnZhFiles =
    [
        new("encoder_model_quantized.onnx",
            "d3b7912bf6a9bd27e4c074c2df91d4ff3d5b4bc5f7f6c8d7cc9c805c98fbafee", 52_899_742,
            "onnx/encoder_model_quantized.onnx"),
        new("decoder_model_quantized.onnx",
            "2c66a3981099b40edbb3a0d65e015d05964d42fecb9780f8422776eff5939112", 59_842_102,
            "onnx/decoder_model_quantized.onnx"),
        new("decoder_with_past_model_quantized.onnx",
            "ae0e8420f002b7202ab1d5e1fc4f8843ba65bb99362520527089171f2b3351b5", 56_570_638,
            "onnx/decoder_with_past_model_quantized.onnx"),
        new("vocab.json",
            "22c957348eed495ee925afc40a36da3e387c8a34a734c8486967c2dca271613e", 1_747_795),
        new("source.spm",
            "5775ddc9e3ff2fae91554da56468ad35ff56edaba870fea74447bc7234bfdaa8", 806_435),
        new("target.spm",
            "81dc94efa84e4025ef38d25d5d07429fe41e3eb29d44003f1db6fe98487b0052", 804_600),
        new("config.json",
            "4727d1229a04f95bf6f39abf949d8080615433d99d6ebd85f81c09edd247d5fa", 1_503),
    ];

    private static readonly OfflinePackFile[] ZhEnFiles =
    [
        new("encoder_model_quantized.onnx",
            "84d5e171b626bc8b6b220d022ac58696e9528c25deeacca62b5cbf4364547a99", 52_899_742,
            "onnx/encoder_model_quantized.onnx"),
        new("decoder_model_quantized.onnx",
            "debcc3054b9ff9aaed972bd6e251a459abe1e2f1402da1efa63163dc2f46ef73", 59_842_102,
            "onnx/decoder_model_quantized.onnx"),
        new("decoder_with_past_model_quantized.onnx",
            "fbc484152fad41788c729d184058261b2a55d84eed270efa59f0ece477494e00", 56_570_638,
            "onnx/decoder_with_past_model_quantized.onnx"),
        new("vocab.json",
            "08a119a1defd522fa047cb5e3bfe3e89633e96caa38ced0dc9cee7ef1021a011", 1_747_906),
        new("source.spm",
            "e27a3a1b539f4959ec72ea60e453f49156289f95d4e6000b29332efc45616203", 804_677),
        new("target.spm",
            "6a881f4717cd7265f53fea54fd3dc689c767c05338fac7a4590f3088cb2d7855", 806_530),
        new("config.json",
            "293d318fce41dbf04114eac45037bb88a32d7c4ee21011a75e24a8b98ca45ad1", 1_389),
    ];

    /// <summary>ModelScope 仓库名 (两个方向各一个仓库)</summary>
    private static string RepoOf(OfflineDirection direction)
        => direction == OfflineDirection.EnZh ? "Xenova/opus-mt-en-zh" : "Xenova/opus-mt-zh-en";

    /// <summary>该方向的模型文件清单</summary>
    public static IReadOnlyList<OfflinePackFile> Files(OfflineDirection direction)
        => direction == OfflineDirection.EnZh ? EnZhFiles : ZhEnFiles;

    /// <summary>每个方向的安装目录名</summary>
    public static string NameOf(OfflineDirection direction)
        => direction == OfflineDirection.EnZh ? "en-zh" : "zh-en";

    /// <summary>
    /// 便携目录: exe 同级的 `models\translate`。
    /// 绿色版的预期用法是把 exe 与 models 目录一起拷走, 因此新下载优先落在这里。
    /// </summary>
    internal static string PortableRoot
        => Path.Combine(AppContext.BaseDirectory, "models", "translate");

    /// <summary>旧版/回退目录: %LOCALAPPDATA%\SnipasteOCR\models\translate</summary>
    internal static string AppDataRoot
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "SnipasteOCR", "models", "translate");
        }
    }

    /// <summary>
    /// 新下载的落点: 便携目录可写就用它, 否则回退 AppData。
    /// 为什么不是无条件便携: 程序被放进 Program Files 时该目录只读, 写模型会失败;
    /// 这就是"绿色版"与"安装版"共存的唯一分叉点。
    /// </summary>
    internal static string WriteRoot
    {
        get
        {
            if (_writeRoot is null)
                _writeRoot = CanWrite(PortableRoot) ? PortableRoot : AppDataRoot;
            return _writeRoot;
        }
    }

    private static string? _writeRoot;

    /// <summary>旧下载位置也算已安装: 用户升级后不必为已有模型重新下载 330MB</summary>
    public static string DirectoryOf(OfflineDirection direction)
    {
        string portable = Path.Combine(PortableRoot, NameOf(direction));
        if (IsInstalledIn(portable, direction))
            return portable;

        string legacy = Path.Combine(AppDataRoot, NameOf(direction));
        if (IsInstalledIn(legacy, direction))
            return legacy;

        return Path.Combine(WriteRoot, NameOf(direction));
    }

    /// <summary>两个方向合计的下载体积 (界面文案用)</summary>
    public static long TotalDownloadBytes => EnZhFiles.Sum(f => f.Size) + ZhEnFiles.Sum(f => f.Size);

    /// <summary>
    /// 是否已安装: 只比对文件是否存在与字节数。
    /// 启动路径上不对 330MB 做哈希 —— 下载完成时已经校验过一次, 这里再算只会白等两秒。
    ///
    /// 只读检查两个已知位置, **不经过 <see cref="WriteRoot"/>**: 后者会创建目录 + 写探针文件,
    /// 而本方法会被本机 API 的 /health 高频调用, 不能每次请求都写盘。
    /// (WriteRoot 只可能是 PortableRoot 或 AppDataRoot, 两个位置都已覆盖。)
    /// </summary>
    public static bool IsInstalled(OfflineDirection direction)
        => IsInstalledIn(Path.Combine(PortableRoot, NameOf(direction)), direction)
           || IsInstalledIn(Path.Combine(AppDataRoot, NameOf(direction)), direction);

    private static bool IsInstalledIn(string directory, OfflineDirection direction)
    {
        try
        {
            foreach (var file in Files(direction))
            {
                var path = Path.Combine(directory, file.RelativePath);
                if (!File.Exists(path) || new FileInfo(path).Length != file.Size)
                    return false;
            }
            return true;
        }
        catch
        {
            // 无权限/路径异常一律按"未安装"处理, 让界面提示重新下载而不是崩溃
            return false;
        }
    }

    /// <summary>两个方向是否都已安装 (设置界面与"包已就绪"的唯一判据)</summary>
    public static bool IsFullyInstalled
        => IsInstalled(OfflineDirection.EnZh) && IsInstalled(OfflineDirection.ZhEn);

    /// <summary>删除已下载的模型 (便携目录与旧 AppData 目录都清掉, 忽略失败)</summary>
    public static void Delete()
    {
        foreach (string root in (string[])[PortableRoot, AppDataRoot])
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 文件被占用 (正在翻译) 时删不掉, 不影响本次运行
            }
        }
    }

    /// <summary>目录可写判定: 创建目录并落一个探针文件; 任意一步失败都回退 AppData</summary>
    private static bool CanWrite(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string probe = Path.Combine(directory, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 下载 URL: ModelScope 的 openapi 文件接口, 已验证可直接 GET 二进制。
    /// <paramref name="relativePath"/> 是**本地**文件名; 真正的下载路径由清单里的
    /// <see cref="OfflinePackFile.DownloadPath"/> 决定 (ONNX 权重在 onnx/ 子目录)。
    /// </summary>
    internal static string FileUrl(OfflineDirection direction, string relativePath)
    {
        var file = Files(direction).FirstOrDefault(
            f => string.Equals(f.RelativePath, relativePath, StringComparison.Ordinal));
        string remote = file?.DownloadPath ?? relativePath;
        return $"{ModelsRoot}/{RepoOf(direction)}/repo?Revision=master&FilePath={remote}";
    }

    // 下载串行化: 设置窗口连点"下载"不应该并发写同一批 .part 文件
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);

    private static readonly HttpClient Http = CreateHttpClient();

    /// <summary>
    /// 下载用的 HttpClient。
    ///
    /// **必须显式带 User-Agent**: ModelScope 的文件接口会 302 到 CDN, 而 CDN 对空 UA 直接返回
    /// 403 (实测: `curl -A ""` → 403; 任意 UA → 200/206)。HttpClient 默认不发 UA,
    /// 于是用户只会看到"下载失败（HTTP 403）"。
    /// </summary>
    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SnipasteOCR/1.0");
        return client;
    }

    /// <summary>
    /// 下载并安装两个方向的模型。
    /// <paramref name="progress"/> 报告 0..1 的总体进度; 单文件失败会删除它的 .part 并抛异常,
    /// 已完成的文件保留 (重试时跳过), 因此重试是增量而不是从头再来。
    /// </summary>
    public static async Task DownloadAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await DownloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long total = TotalDownloadBytes;
            long done = 0;

            foreach (var direction in (OfflineDirection[])[OfflineDirection.EnZh, OfflineDirection.ZhEn])
            {
                string dir = DirectoryOf(direction);
                Directory.CreateDirectory(dir);

                foreach (var file in Files(direction))
                {
                    string target = Path.Combine(dir, file.RelativePath);
                    if (File.Exists(target) && new FileInfo(target).Length == file.Size)
                    {
                        done += file.Size;
                        progress?.Report((double)done / total);
                        continue;
                    }

                    await DownloadFileAsync(direction, file, target, total, done,
                        bytes => progress?.Report((double)(done + bytes) / total),
                        cancellationToken).ConfigureAwait(false);

                    done += file.Size;
                    progress?.Report((double)done / total);
                }
            }
        }
        finally
        {
            DownloadGate.Release();
        }
    }

    private static async Task DownloadFileAsync(
        OfflineDirection direction, OfflinePackFile file, string target, long total, long done,
        Action<long> report, CancellationToken cancellationToken)
    {
        string part = target + ".part";
        DeleteFileQuiet(part);

        using (var response = await Http.GetAsync(
                   FileUrl(direction, file.RelativePath), HttpCompletionOption.ResponseHeadersRead,
                   cancellationToken).ConfigureAwait(false))
        {
            // 不用 EnsureSuccessStatusCode: 它的英文异常会原样弹给用户 (只有 "404 (Not Found)"),
            // 既不说哪个文件, 也不说该做什么。
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                DeleteFileQuiet(part);
                throw new InvalidDataException(
                    $"下载源上找不到离线翻译模型文件（HTTP 404：{file.DownloadPath}）。" +
                    "上游仓库可能调整了目录结构，请更新程序后重试。");
            }

            if (!response.IsSuccessStatusCode)
            {
                DeleteFileQuiet(part);
                throw new InvalidDataException(
                    $"下载离线翻译模型失败（HTTP {(int)response.StatusCode}：{file.DownloadPath}），" +
                    "请稍后重试或检查网络代理。");
            }

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var sink = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 1 << 16, useAsync: true);

            var buffer = new byte[1 << 16];
            long received = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await sink.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                report(received);
            }
        }

        // 大小与哈希都对不上时不覆盖原文件: 宁可让"未安装"继续显示, 也不让坏模型进推理
        var info = new FileInfo(part);
        if (info.Length != file.Size || !string.Equals(ComputeSha256(part), file.Sha256, StringComparison.Ordinal))
        {
            DeleteFileQuiet(part);
            throw new InvalidDataException(
                $"离线翻译模型校验失败（{file.RelativePath}），请重试或检查网络代理。");
        }

        File.Move(part, target, overwrite: true);
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void DeleteFileQuiet(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 删不掉就留着, 下次还会覆盖写
        }
    }
}
