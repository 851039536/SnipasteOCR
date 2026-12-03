using System.Reflection;
using System.Runtime.InteropServices;

namespace SnipasteOcr;

/// <summary>
/// 把 ONNX Runtime 的原生 DLL 从嵌入资源释放出来并注册到 P/Invoke 解析链。
///
/// 为什么需要这一层: NativeAOT 发布不认识 ONNX Runtime 的 `runtimes/win-x64/native/*` 资产,
/// 会把 `onnxruntime.dll` 直接摆到 exe 旁边 —— 发布目录就不再是"一个 exe"。
/// csproj 里把该 DLL 收进嵌入资源、并从发布清单剔除, 这里在首次推理前解压到
/// `%LOCALAPPDATA%\SnipasteOCR\native\`, 再用 <see cref="NativeLibrary"/> 加载。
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
            _loaded = true;

            var assembly = typeof(OnnxNativeLoader).Assembly;
            using var resource = assembly.GetManifestResourceStream(ResourceName);
            if (resource is null)
                return;   // 非单文件发布: 原生库就在输出目录, 交给默认解析

            string path = Extract(resource);
            if (path.Length == 0)
                return;

            _handle = NativeLibrary.Load(path);
            NativeLibrary.SetDllImportResolver(assembly, Resolve);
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
            // 目录只读/被杀软占用: 退回默认解析 (若发布了独立 DLL 仍可用)
            return "";
        }
    }
}
