// 本机 API 的交互校验: 真实窗口 + 真实环回 HTTP。
//
// 与离线自检的分工:
// - 离线自检覆盖字节级解析与鉴权顺序 (不需要桌面);
// - 这里覆盖"设置窗口能正常构造并显示真实状态"以及真实 HttpClient 的端到端调用,
//   并确认停止后端口立刻释放 (改端口/退出程序依赖这一点)。
// 不向真实 API 发翻译请求: 测试里的接口指向本机环回, 不访问外网。
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using SnipasteOcr;

namespace SnipasteOcr.Tests;

internal static class LocalApiInteractionChecks
{
    public static (int Passed, List<string> Failures) Run()
    {
        var runner = new CheckRunner();
        void Check(bool cond, string name) => runner.Check(cond, name);

        Application.EnableVisualStyles();

        string token = "interactive-" + Guid.NewGuid().ToString("N");
        var settings = new AppSettings
        {
            LocalApiEnabled = true,
            LocalApiConsentGiven = true,
            LocalApiPort = 0, // 系统分配, 避免与用户正在运行的 17861 冲突
            LocalApiAllowCloud = false,
            LocalApiTokenProtected = ProtectedKey.Protect(token),
            PreferOfflineTranslation = true,
            TranslateConsentGiven = false,
        };

        using var server = new LocalApiServer(() => settings);
        if (!server.Start(settings, out string? error))
        {
            Check(false, "本机 API 启动失败: " + error);
            return runner.ToResult();
        }

        int port = server.Port;
        var baseUri = new Uri(LocalApiHttp.LoopbackBaseUrl(port));

        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(handler) { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(15) };

        HttpResponseMessage Send(HttpMethod method, string path, string? body = null, bool withAuth = true,
            string? auth = null)
        {
            var request = new HttpRequestMessage(method, path);
            if (withAuth)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth ?? token);
            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            return http.Send(request);
        }

        using (var health = Send(HttpMethod.Get, "/health"))
        {
            string body = health.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            Check((int)health.StatusCode == 200, "真实环回 /health 返回 200");
            Check(body.Contains("\"status\":\"ok\"", StringComparison.Ordinal), "健康检查返回 ok");
        }

        using (var unauthorized = Send(HttpMethod.Get, "/health", auth: "wrong-token"))
            Check((int)unauthorized.StatusCode == 401, "错误 Token 返回 401");

        using (var models = Send(HttpMethod.Get, "/v1/models"))
            Check((int)models.StatusCode == 200, "真实环回 /v1/models 返回 200");

        using (var stream = Send(HttpMethod.Post, "/v1/chat/completions",
                   "{\"model\":\"snipaste-zh\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"Hello\"}]}"))
            Check((int)stream.StatusCode == 400, "真实环回 stream=true 返回 400");

        using (var translate = Send(HttpMethod.Post, "/v1/translate",
                   "{\"text\":\"Hello\",\"target\":\"zh\"}"))
        {
            int status = (int)translate.StatusCode;
            string body = translate.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            bool expected = OfflineTranslationPack.IsInstalled(OfflineDirection.EnZh)
                ? status == 200
                : status == 409 && body.Contains("offline_pack_missing", StringComparison.Ordinal);
            Check(expected, $"翻译接口按离线包状态返回 200/409 (实得 {status})");
        }

        // 设置窗口: 只构造, 不点保存 —— 交互自检不应改写用户真实配置。
        // 状态栏必须显示"实际运行中"与真实端口, 而不是设置文件里写的端口。
        try
        {
            using var form = new LocalApiSettingsForm(server.IsRunning, server.Port, null);
            Check(form.StatusForTest.Contains("运行中", StringComparison.Ordinal),
                $"设置窗口显示运行中 (实得 \"{form.StatusForTest}\")");
            Check(form.StatusForTest.Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal),
                "设置窗口显示真实监听端口");
            Check(form.PortForTest == SettingsStore.Current.LocalApiPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "设置窗口的端口来自当前配置");
            Check(form.EnableCheckedForTest == SettingsStore.Current.LocalApiEnabled,
                "设置窗口的启用勾选来自当前配置");
            Check(!form.TokenStatusForTest.Contains(token, StringComparison.Ordinal),
                "设置窗口不以明文显示 Token");
        }
        catch (Exception ex)
        {
            Check(false, "构成本机 API 设置窗口失败: " + ex.Message);
        }

        // 停止 -> 端口释放 -> 可重新绑定 (改端口/退出程序都依赖这一条)
        server.Stop();
        Check(!server.IsRunning, "停止后服务器状态为未运行");

        bool refused;
        try
        {
            using var probe = new TcpClient();
            probe.Connect(IPAddress.Loopback, port);
            refused = false;
        }
        catch (SocketException)
        {
            refused = true;
        }
        Check(refused, "停止后真实端口不再接受连接");

        var rebound = new TcpListener(IPAddress.Loopback, port);
        try
        {
            rebound.Start();
            Check(true, "停止后端口可被重新绑定");
        }
        catch (SocketException)
        {
            Check(false, "停止后端口可被重新绑定");
        }
        finally
        {
            try { rebound.Stop(); } catch { /* 已停止 */ }
        }

        return runner.ToResult();
    }
}
