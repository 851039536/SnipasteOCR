using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SnipasteOcr;

/// <summary>
/// 把 ONNX Runtime 的原生 DLL 从嵌入资源释放出来并注册到 P/Invoke 解析链。
///
/// 为什么需要这一层: NativeAOT 发布不认识 ONNX Runtime 的 `runtimes/win-x64/native/*` 资产,
/// 会把 `onnxruntime.dll` 直接摆到 exe 旁边 —— 发布目录就不再是"一个 exe"。
/// csproj 里把该 DLL 收进嵌入资源、并从发布清单剔除, 这里在首次推理前解压到
/// `%LOCALAPPDATA%\SnipasteOCR\native\`, 再用 <see cref="NativeLibrary"/> 加载并注册解析器。
///
/// 两个必须知道的细节 (都实测踩过):
/// 1. **解析器要注册在 Microsoft.ML.OnnxRuntime 程序集上**, 不是本程序集 ——
///    `[DllImport("onnxruntime")]` 写在 OnnxRuntime 的原生封装里, 注册到错误程序集等于没注册。
/// 2. **不能让默认解析兜底**: Windows 的 DLL 搜索会命中 `C:\Windows\System32\onnxruntime.dll`
///    (其它软件装的版本), 它能被加载但缺少 `OrtGetApiBase`, 报错是
///    "Unable to find an entry point named 'OrtGetApiBase'" —— 与"没装模型"毫无关系, 极难排查。
///    因此在 AOT 单文件下没有嵌入资源时必须直接抛出明确错误。
///
/// 非 AOT (Debug/测试工程) 下没有这个资源, 方法直接返回, 由默认 DllImport 解析 bin 目录里的副本。
/// 解压按字节数判断是否已是最新: 升级包后大小变化会重写, 不会拿旧版本 DLL 跑新托管封装。
/// </summary>
internal static class OnnxNativeLoader
{
    /// <summary>与 csproj 里 EmbeddedResource 的 LogicalName 一致</summary>
    private const string ResourceName = "SnipasteOcr.Native.OnnxRuntime.dll";

    private const string LibraryName = "onnxruntime";

    private static readonly object Gate = new();
    private static bool _loaded;

    private static IntPtr _handle;

    public static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded)
                return;

            var assembly = typeof(OnnxNativeLoader).Assembly;
            using var resource = assembly.GetManifestResourceStream(ResourceName);
            if (resource is null)
            {
                // 测试/调试: 原生库在输出目录, 默认解析可用 (这里可以置位, 省掉每次翻译的白查)
                if (RuntimeFeature.IsDynamicCodeSupported)
                {
                    _loaded = true;
                    return;
                }

                // AOT 单文件: 没有本地副本, 默认解析只会找到 System32 里的同名 DLL 并抛入口点错误。
                // 失败**不置位**: 否则第二次翻译会静默走默认解析, 又变回那条 OrtGetApiBase 错误,
                // 把本次修复的明确提示吞掉; 用户装好/修好之后也应该有机会重试。
                throw new InvalidOperationException(
                    "发布产物缺少内嵌的 onnxruntime.dll（NativeAOT 资源未打包），离线翻译不可用。");
            }

            string path = Extract(resource);
            if (path.Length == 0)
            {
                // 同上: 目录只读/杀软占用往往是暂时的, 不能让一次失败把整个进程的离线翻译钉死
                throw new InvalidOperationException(
                    "无法释放 onnxruntime.dll（目录只读或被安全软件拦截），离线翻译不可用。");
            }

            _handle = NativeLibrary.Load(path);

            // 关键: DllImport 位于 Microsoft.ML.OnnxRuntime 程序集, 解析器必须注册在它上面
            var onnxAssembly = typeof(Microsoft.ML.OnnxRuntime.SessionOptions).Assembly;
            NativeLibrary.SetDllImportResolver(onnxAssembly, Resolve);

            // 只有解析器真的注册成功才算"已加载": 置位后再抛异常会让后续调用误以为可以用
            _loaded = true;
        }
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
        => name == LibraryName && _handle != IntPtr.Zero ? _handle : IntPtr.Zero;

    /// <summary>释放到本机目录 (不放 temp: temp 可能被清理, 且每次启动重写 20MB 无意义)</summary>
    private static string Extract(Stream resource)
    {
        string directory;
        try
        {
            directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SnipasteOCR", "native");
            Directory.CreateDirectory(directory);
        }
        catch
        {
            return "";
        }

        string target = Path.Combine(directory, "onnxruntime.dll");
        try
        {
            long expected = resource.Length;
            if (File.Exists(target) && new FileInfo(target).Length == expected)
                return target;

            string temporary = target + "." + Environment.ProcessId + ".tmp";
            using (var sink = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                resource.CopyTo(sink);

            File.Move(temporary, target, overwrite: true);
            return target;
        }
        catch
        {
            // 目录只读/被杀软占用: 调用方会把它转成可展示的错误
            return "";
        }
    }
}
