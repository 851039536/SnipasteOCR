// 本机 API 的离线校验: HTTP 解析 / Host 与 Token 校验 / JSON 契约 / 路由决策 / 环回集成。
//
// 为什么要真起一个 TcpListener: 这套防线的 bug 大多藏在"字节边界"和"真实 HTTP 客户端行为"里
// (Content-Length、Host 头、chunked、401 先于 400 的顺序)。只测纯函数会漏掉它们,
// 而环回连接不需要外网、不需要桌面会话, 可以在离线自检里跑。
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SnipasteOcr;

namespace SnipasteOcr.Tests;

internal static class LocalApiCheck
{
    public static (int Passed, List<string> Failures) Run()
    {
        var runner = new CheckRunner();
        void Check(bool cond, string name) => runner.Check(cond, name);

        CheckHttpParsing(Check);
        CheckHostAndToken(Check);
        CheckResponses(Check);
        CheckJson(Check);
        CheckSettings(Check);
        CheckRouting(Check);
        CheckLoopbackIntegration(Check);

        return runner.ToResult();
    }

    // ===== 1. 请求行 / 头 / Content-Length =====

    private static void CheckHttpParsing(Action<bool, string> check)
    {
        byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

        bool Parse(string raw, out LocalApiRequestHead? head, out LocalApiFailure failure)
        {
            byte[] bytes = Bytes(raw);
            int end = LocalApiHttp.FindHeaderEnd(bytes, bytes.Length);
            return LocalApiHttp.TryParseHead(bytes, end > 0 ? end : bytes.Length, out head, out failure);
        }

        check(LocalApiHttp.FindHeaderEnd(Bytes("GET / HTTP/1.1\r\n"), 16) < 0, "未结束的请求头找不到空行");
        check(LocalApiHttp.FindHeaderEnd(Bytes("GET / HTTP/1.1\r\n\r\n"), 18) == 18, "找到请求头结束位置");

        check(Parse("GET /health HTTP/1.1\r\nHost: 127.0.0.1:17861\r\n\r\n", out var get, out _),
            "合法 GET 请求可解析");
        check(get is { Method: "GET", Path: "/health", ContentLength: 0 }, "GET 的路径与长度正确");
        check(get?.Header("host") == "127.0.0.1:17861", "请求头名称大小写不敏感");

        check(Parse("POST /v1/translate HTTP/1.1\r\nContent-Length: 42\r\nContent-Type: application/json\r\n\r\n",
                out var post, out _) && post!.ContentLength == 42,
            "POST 的 Content-Length 被读取");

        check(Parse("GET /v1/models?x=1 HTTP/1.1\r\nHost: localhost:17861\r\n\r\n", out var query, out _)
              && query!.Path == "/v1/models",
            "查询串从路径里去掉");

        check(Parse("GET /health/ HTTP/1.1\r\nHost: localhost:17861\r\n\r\n", out var slash, out _)
              && slash!.Path == "/health",
            "尾部斜杠被归一");

        check(Parse("GET http://127.0.0.1:17861/health HTTP/1.1\r\nHost: 127.0.0.1:17861\r\n\r\n",
                out var absolute, out _) && absolute!.Path == "/health",
            "absolute-form 请求目标也能解析");

        // chunked 必须明确拒绝: 猜长度会让调用方"永远等不到响应"
        check(!Parse("POST /v1/translate HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n",
                out _, out var chunked) && chunked.Status == 400 &&
              chunked.Code == "chunked_not_supported",
            "chunked 请求返回 400 与稳定错误码");

        check(!Parse("POST /v1/translate HTTP/1.1\r\nContent-Type: application/json\r\n\r\n",
                out _, out var missing) && missing.Code == "missing_content_length",
            "POST 缺 Content-Length 返回 400");

        check(!Parse("POST /v1/translate HTTP/1.1\r\nContent-Length: 999999999\r\n\r\n",
                out _, out var oversized) && oversized.Status == 413,
            "超大 Content-Length 直接 413 (不读体)");

        check(!Parse("GET /health HTTP/2\r\nHost: localhost\r\n\r\n", out _, out var version) &&
              version.Status == 400,
            "不支持的 HTTP 版本返回 400");

        check(!Parse("GET /health HTTP/1.1\r\nBrokenHeader\r\n\r\n", out _, out var badHeader) &&
              badHeader.Status == 400,
            "缺少冒号的请求头返回 400");

        check(!Parse("nonsense\r\n\r\n", out _, out var badLine) && badLine.Status == 400,
            "非法请求行返回 400");

        check(LocalApiHttp.Route("/v1/chat/completions") == LocalApiRoute.ChatCompletions,
            "chat/completions 路由命中");
        check(LocalApiHttp.Route("/v1/translate") == LocalApiRoute.Translate, "translate 路由命中");
        check(LocalApiHttp.Route("/nope") == LocalApiRoute.NotFound, "未知路径落到 NotFound");
        check(LocalApiHttp.IsMethodAllowed(LocalApiRoute.Translate, "POST", out string allow) && allow == "POST",
            "translate 只接受 POST");
        check(!LocalApiHttp.IsMethodAllowed(LocalApiRoute.Translate, "GET", out _), "GET translate 不被允许");
        check(LocalApiHttp.IsMethodAllowed(LocalApiRoute.Health, "GET", out _), "health 接受 GET");
    }

    // ===== 2. Host / Token =====

    private static void CheckHostAndToken(Action<bool, string> check)
    {
        check(LocalApiHttp.IsLoopbackHost("127.0.0.1:17861", 17861), "127.0.0.1 同端口通过 Host 校验");
        check(LocalApiHttp.IsLoopbackHost("localhost:17861", 17861), "localhost 同端口通过 Host 校验");
        check(LocalApiHttp.IsLoopbackHost("[::1]:17861", 17861), "[::1] 同端口通过 Host 校验");
        check(!LocalApiHttp.IsLoopbackHost("127.0.0.1:17862", 17861), "端口不一致被拒绝");
        check(!LocalApiHttp.IsLoopbackHost("evil.example:17861", 17861), "外部域名被拒绝 (防 DNS rebinding)");
        check(!LocalApiHttp.IsLoopbackHost("127.0.0.1", 17861), "缺端口的 Host 被拒绝");
        check(!LocalApiHttp.IsLoopbackHost(null, 17861), "缺 Host 头被拒绝");
        check(!LocalApiHttp.IsLoopbackHost("127.0.0.1:abc", 17861), "非法端口被拒绝");

        check(LocalApiHttp.TryReadBearer("Bearer abc123", out string token) && token == "abc123",
            "Bearer Token 正常解析");
        check(LocalApiHttp.TryReadBearer("bearer abc123", out string lower) && lower == "abc123",
            "Bearer 方案名大小写不敏感");
        check(!LocalApiHttp.TryReadBearer("Basic abc123", out _), "非 Bearer 方案被拒绝");
        check(!LocalApiHttp.TryReadBearer("Bearer ", out _), "空 Token 被拒绝");
        check(!LocalApiHttp.TryReadBearer(null, out _), "缺 Authorization 头被拒绝");

        check(LocalApiHttp.TokenMatches("same-token", "same-token"), "相同 Token 通过常量时间比较");
        check(!LocalApiHttp.TokenMatches("same-token", "other-token"), "不同 Token 被拒绝");
        check(!LocalApiHttp.TokenMatches("", ""), "空 Token 永不通过");
    }

    // ===== 3. 响应构造 =====

    private static void CheckResponses(Action<bool, string> check)
    {
        byte[] bytes = LocalApiHttp.BuildResponse(200, "{\"a\":1}");
        string text = Encoding.UTF8.GetString(bytes);

        check(text.StartsWith("HTTP/1.1 200 OK\r\n", StringComparison.Ordinal), "响应状态行正确");
        check(text.Contains("Content-Type: application/json; charset=utf-8\r\n", StringComparison.Ordinal),
            "响应声明 UTF-8 JSON");
        check(text.Contains("Content-Length: 7\r\n", StringComparison.Ordinal),
            "Content-Length 按 UTF-8 字节数计算");
        check(text.Contains("Cache-Control: no-store\r\n", StringComparison.Ordinal),
            "响应禁止缓存");
        check(text.EndsWith("{\"a\":1}", StringComparison.Ordinal), "响应体在头之后原样输出");

        string allow = Encoding.UTF8.GetString(
            LocalApiHttp.BuildResponse(405, "{}", ("Allow", "POST")));
        check(allow.Contains("Allow: POST\r\n", StringComparison.Ordinal), "405 可附加 Allow 头");

        const string chineseBody = "{\"m\":\"中文\"}";
        string chinese = Encoding.UTF8.GetString(LocalApiHttp.BuildResponse(400, chineseBody));
        check(chinese.Contains($"Content-Length: {Encoding.UTF8.GetByteCount(chineseBody)}\r\n", StringComparison.Ordinal),
            "中文响应体按字节而非字符计算长度");

        check(LocalApiHttp.ReasonPhrase(429) == "Too Many Requests", "429 原因短语正确");
        check(LocalApiHttp.ErrorTypeFor(401) == "authentication_error", "401 错误类型正确");
    }

    // ===== 4. JSON 契约 =====

    private static void CheckJson(Action<bool, string> check)
    {
        string error = LocalApiJson.Error(409, "离线翻译包未安装。", "offline_pack_missing");
        using (var doc = JsonDocument.Parse(error))
        {
            var root = doc.RootElement.GetProperty("error");
            check(root.GetProperty("code").GetString() == "offline_pack_missing", "错误体带稳定错误码");
            check(root.GetProperty("message").GetString() == "离线翻译包未安装。", "错误体带中文提示");
            check(root.GetProperty("type").GetString() == "not_ready", "错误体带错误类型");
        }

        string health = LocalApiJson.Health(new LocalApiHealthResponse
        {
            Version = "3.0.0",
            Engine = "offline-opus-mt",
            OfflineInstalled = false,
            CloudAllowed = false,
            Port = 17861,
        });
        using (var doc = JsonDocument.Parse(health))
        {
            var root = doc.RootElement;
            check(root.GetProperty("status").GetString() == "ok", "健康检查 status=ok");
            check(root.GetProperty("api").GetString() == LocalApiHttp.ApiName, "健康检查带 API 标识");
            check(root.GetProperty("port").GetInt32() == 17861, "健康检查带端口");
            check(root.GetProperty("offlineInstalled").GetBoolean() == false, "健康检查报告离线包状态");
        }

        string translate = LocalApiJson.Translate(new LocalApiTranslateResponse
        {
            Translation = "你好",
            Target = "简体中文",
            Engine = "offline-opus-mt",
            Tokens = 3,
        });
        using (var doc = JsonDocument.Parse(translate))
        {
            var root = doc.RootElement;
            check(root.GetProperty("translation").GetString() == "你好", "翻译响应字段为 translation");
            check(root.GetProperty("truncated").GetBoolean() == false, "翻译响应带 truncated");
            check(!root.TryGetProperty("echo", out _), "echo=false 时不输出该字段");
        }

        string chat = LocalApiJson.Chat(new LocalApiChatResponse
        {
            Id = "chatcmpl-local-1",
            Created = 1760000000,
            Model = "snipaste-zh",
            Choices =
            [
                new LocalApiChatChoice
                {
                    Message = new LocalApiChatMessage { Role = "assistant", Content = "你好" },
                    FinishReason = "stop",
                },
            ],
            Usage = new LocalApiChatUsage { CompletionTokens = 2, TotalTokens = 2 },
        });
        using (var doc = JsonDocument.Parse(chat))
        {
            var root = doc.RootElement;
            check(root.GetProperty("object").GetString() == "chat.completion", "chat 响应 object 正确");
            check(root.GetProperty("choices")[0].GetProperty("finish_reason").GetString() == "stop",
                "chat 响应使用 finish_reason (snake_case)");
            check(root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() == "你好",
                "chat 响应带 assistant 内容");
            check(root.GetProperty("usage").GetProperty("completion_tokens").GetInt32() == 2,
                "chat 响应使用 completion_tokens");
        }

        var request = LocalApiJson.TryReadTranslate("{\"text\":\"Hello\",\"target\":\"zh\",\"unknown\":1}",
            out string? ignoredError);
        check(request is { Text: "Hello", Target: "zh" } && ignoredError is null,
            "翻译请求解析并忽略未知字段");
        check(LocalApiJson.TryReadTranslate("not-json", out string? syntaxError) is null &&
              syntaxError == "请求体不是合法的 JSON。",
            "非法 JSON 返回 null 与语法错误说明, 而不是抛异常");

        // OpenAI 兼容客户端会把 content 写成数组: 那是合法 JSON, 一律回"不是合法的 JSON"会把人
        // 带去检查自己的 JSON 格式。这里要求说明具体字段路径。
        check(LocalApiJson.TryReadChat(
                  "{\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"hi\"}]}]}",
                  out string? fieldError) is null &&
              fieldError is not null &&
              fieldError.Contains("$.messages[0].content", StringComparison.Ordinal),
            "字段类型不符合约定时说明具体路径 (content 必须是字符串)");

        var chatRequest = LocalApiJson.TryReadChat("{\"model\":\"snipaste-en\",\"stream\":true," +
                                                   "\"messages\":[{\"role\":\"user\",\"content\":\"你好\"}]}",
            out _);
        check(chatRequest is { Stream: true, Messages.Length: 1 }, "chat 请求解析 (含 stream)");

        string models = LocalApiJson.Models(new LocalApiModelList
        {
            Data =
            [
                new LocalApiModelInfo { Id = "snipaste-translate" },
                new LocalApiModelInfo { Id = "snipaste-en" },
                new LocalApiModelInfo { Id = "snipaste-zh" },
            ],
        });
        using (var doc = JsonDocument.Parse(models))
        {
            var data = doc.RootElement.GetProperty("data");
            check(data.GetArrayLength() == 3, "模型列表有 3 个别名");
            check(data[0].GetProperty("owned_by").GetString() == "snipasteocr",
                "模型列表使用 owned_by (snake_case)");
        }
    }

    // ===== 5. 设置字段与归一化 =====

    private static void CheckSettings(Action<bool, string> check)
    {
        var normalize = typeof(SettingsStore).GetMethod("Normalize",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        AppSettings Normalize(AppSettings value) => (AppSettings)normalize.Invoke(null, [value])!;

        check(Normalize(new AppSettings { LocalApiPort = 0 }).LocalApiPort == AppSettings.DefaultLocalApiPort,
            "端口 0 归一为默认端口");
        check(Normalize(new AppSettings { LocalApiPort = 80 }).LocalApiPort == AppSettings.DefaultLocalApiPort,
            "越界端口归一为默认端口");
        check(Normalize(new AppSettings { LocalApiPort = 18888 }).LocalApiPort == 18888,
            "合法端口原样保留");
        check(Normalize(new AppSettings { LocalApiTokenProtected = null! }).LocalApiTokenProtected == "",
            "Token 显式 null 归一为空串");

        const string legacy = """{ "hotKeyOcr": 81, "clickToCopy": true }""";
        var old = JsonSerializer.Deserialize(legacy, SettingsJsonContext.Default.AppSettings)!;
        check(!old.LocalApiEnabled && !old.LocalApiConsentGiven && !old.LocalApiAllowCloud,
            "旧配置缺字段时本机 API 全部默认关闭");
        check(old.LocalApiPort == AppSettings.DefaultLocalApiPort, "旧配置缺字段时端口取默认值");

        var saved = new AppSettings
        {
            LocalApiEnabled = true,
            LocalApiPort = 18888,
            LocalApiConsentGiven = true,
            LocalApiAllowCloud = true,
            LocalApiTokenProtected = "abc",
        };
        string json = JsonSerializer.Serialize(saved, SettingsJsonContext.Default.AppSettings);
        check(json.Contains("localApiEnabled", StringComparison.OrdinalIgnoreCase), "新字段写入配置文件");
        var back = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)!;
        check(back.LocalApiEnabled && back.LocalApiPort == 18888 && back.LocalApiConsentGiven &&
              back.LocalApiAllowCloud && back.LocalApiTokenProtected == "abc",
            "本机 API 设置往返一致");
    }

    // ===== 6. 翻译路由 (离线/云端/隐私门) =====

    private static void CheckRouting(Action<bool, string> check)
    {
        AppSettings Cloud(bool allowCloud, bool consent, string key, string baseUrl = "") => new()
        {
            PreferOfflineTranslation = false,
            TranslateBaseUrl = baseUrl,
            TranslateConsentGiven = consent,
            LocalApiAllowCloud = allowCloud,
            TranslateApiKeyProtected = key.Length == 0 ? "" : ProtectedKey.Protect(key),
        };

        // 空文本
        check(!TranslationRouter.TryPrepare("   ", AppSettings.AutoTranslateTarget, Cloud(true, true, "sk-x"),
                "", localApi: true, out _, out var empty) && empty.Code == TranslationRouteError.EmptyText,
            "空文本被路由拒绝");

        // 离线 + 方向不支持: 与包是否安装无关, 必须稳定报 target_not_supported
        var offlineSettings = new AppSettings { PreferOfflineTranslation = true };
        check(!TranslationRouter.TryPrepare("Hello", "日本語", offlineSettings, "", localApi: true,
                out _, out var unsupported) &&
              unsupported.Code == TranslationRouteError.TargetNotSupported,
            "离线模式拒绝中英以外的目标语言");

        // 离线 + 中英: 包在就出计划, 不在就报 offline_pack_missing (绝不回退云端)
        bool installed = OfflineTranslationPack.IsInstalled(OfflineDirection.EnZh);
        bool offlineOk = TranslationRouter.TryPrepare("Hello", "简体中文", offlineSettings, "", localApi: true,
            out var offlinePlan, out var offlineError);
        if (installed)
        {
            check(offlineOk && offlinePlan.Engine == TranslationEngine.Offline &&
                  offlinePlan.EngineName == "offline-opus-mt",
                "离线包已安装时生成离线计划");
        }
        else
        {
            check(!offlineOk && offlineError.Code == TranslationRouteError.OfflinePackMissing,
                "离线包缺失时返回 offline_pack_missing (不回退云端)");
        }

        // 官方端点 + API 未获准云端 -> 403
        var notAllowed = Cloud(allowCloud: false, consent: true, key: "sk-x");
        check(!TranslationRouter.TryPrepare("Hello", "简体中文", notAllowed, "sk-x", localApi: true,
                out _, out var cloudNotAllowed) &&
              cloudNotAllowed.Code == TranslationRouteError.CloudNotAllowed,
            "本机 API 未获准云端时拒绝 (403)");

        // 已获准但未同意联网 -> 503
        check(!TranslationRouter.TryPrepare("Hello", "简体中文", Cloud(true, consent: false, key: "sk-x"),
                "sk-x", localApi: true, out _, out var consentMissing) &&
              consentMissing.Code == TranslationRouteError.CloudConsentMissing,
            "云端未同意联网时拒绝 (503)");

        // 已同意但没 Key -> 503
        check(!TranslationRouter.TryPrepare("Hello", "简体中文", Cloud(true, consent: true, key: ""),
                "", localApi: true, out _, out var noKey) &&
              noKey.Code == TranslationRouteError.CloudNotConfigured,
            "官方端点缺 Key 时拒绝 (503)");

        // 官方端点齐全 -> 云端计划
        check(TranslationRouter.TryPrepare("Hello", "简体中文", Cloud(true, consent: true, key: "sk-x"),
                "sk-x", localApi: true, out var cloudPlan, out _) &&
              cloudPlan.Engine == TranslationEngine.Remote &&
              cloudPlan.EngineName == "cloud-deepseek" &&
              cloudPlan.Target == "简体中文",
            "官方端点配置齐全时生成云端计划");

        // 自定义端点 = 用户显式配置的本机服务: 不需要 Key, 也不受本地 AllowCloud 限制
        check(TranslationRouter.TryPrepare("Hello", "简体中文",
                Cloud(allowCloud: false, consent: false, key: "", baseUrl: "http://127.0.0.1:11434/v1"),
                "", localApi: true, out var localPlan, out _) &&
              localPlan.EngineName == "openai-compatible",
            "自建本机端点无需 Key 与云端授权");

        // 非法地址不得静默回退官方端点
        check(!TranslationRouter.TryPrepare("Hello", "简体中文",
                Cloud(true, true, "sk-x", baseUrl: "not-a-url"), "sk-x", localApi: true,
                out _, out var invalidEndpoint) &&
              invalidEndpoint.Code == TranslationRouteError.EndpointInvalid,
            "非法接口地址被拒绝 (不回退官方端点)");

        // 模型别名选方向
        var settings = new AppSettings();
        check(LocalApiServer.TryResolveTarget("zh", null, settings, out string zh, out _) && zh == "简体中文",
            "target=zh 解析为简体中文");
        check(LocalApiServer.TryResolveTarget("en", null, settings, out string en, out _) && en == "English",
            "target=en 解析为 English");
        check(LocalApiServer.TryResolveTarget(null, "snipaste-en", settings, out string modelEn, out _) &&
              modelEn == "English",
            "model=snipaste-en 选英文方向");
        check(!LocalApiServer.TryResolveTarget("ja", null, settings, out _, out _),
            "不支持的 target 被拒绝");
    }

    // ===== 7. 环回集成 =====

    private static void CheckLoopbackIntegration(Action<bool, string> check)
    {
        string token = "test-token-" + Guid.NewGuid().ToString("N");
        var settings = new AppSettings
        {
            LocalApiPort = 0,               // 系统分配, 避免与真实 17861 冲突
            LocalApiTokenProtected = ProtectedKey.Protect(token),
            PreferOfflineTranslation = true, // 不联网; 本机没有离线包时走 409 分支
            TranslateConsentGiven = true,
            LocalApiAllowCloud = true,
        };

        using var server = new LocalApiServer(() => settings);
        bool started = server.Start(settings, out string? startError);
        check(started, "本机 API 可在环回端口启动" + (started ? "" : "：" + startError));
        if (!started)
            return;

        int port = server.Port;
        check(port > 0, "启动后得到真实端口");

        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri(LocalApiHttp.LoopbackBaseUrl(port)),
            Timeout = TimeSpan.FromSeconds(15),
        };

        HttpResponseMessage Send(HttpMethod method, string path, string? body = null, bool withAuth = true,
            string? auth = null, string contentType = "application/json")
        {
            var request = new HttpRequestMessage(method, path);
            if (withAuth)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth ?? token);
            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, contentType);
            return http.Send(request);
        }

        string ReadBody(HttpResponseMessage response) => response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

        // /health
        using (var health = Send(HttpMethod.Get, "/health"))
        {
            string body = ReadBody(health);
            check((int)health.StatusCode == 200, "带 Token 的 /health 返回 200");
            check(body.Contains("\"status\":\"ok\"", StringComparison.Ordinal), "健康检查返回 status=ok");
            check(body.Contains($"\"port\":{port}", StringComparison.Ordinal), "健康检查返回真实端口");
            check(body.Contains("offline-opus-mt", StringComparison.Ordinal), "健康检查报告离线引擎");
        }

        // 鉴权
        using (var noAuth = Send(HttpMethod.Get, "/health", withAuth: false))
        {
            check((int)noAuth.StatusCode == 401, "无 Token 访问 /health 返回 401");
            check(ReadBody(noAuth).Contains("invalid_token", StringComparison.Ordinal), "401 返回稳定错误码");
        }

        using (var wrongAuth = Send(HttpMethod.Get, "/health", auth: "wrong-" + token))
            check((int)wrongAuth.StatusCode == 401, "错误 Token 返回 401");

        // 模型列表与未知路径
        using (var models = Send(HttpMethod.Get, "/v1/models"))
        {
            string body = ReadBody(models);
            check((int)models.StatusCode == 200 && body.Contains("snipaste-zh", StringComparison.Ordinal),
                "/v1/models 返回模型别名");
        }

        using (var missing = Send(HttpMethod.Get, "/nope"))
            check((int)missing.StatusCode == 404, "未知路径返回 404");

        // 方法不允许
        using (var wrongMethod = Send(HttpMethod.Get, "/v1/translate"))
        {
            check((int)wrongMethod.StatusCode == 405, "GET /v1/translate 返回 405");
            check(wrongMethod.Content.Headers.Allow.Contains("POST"), "405 带 Allow: POST");
        }

        using (var options = Send(HttpMethod.Options, "/v1/translate"))
            check((int)options.StatusCode == 405, "OPTIONS 返回 405 (不实现 CORS 预检)");

        // 请求体校验
        using (var emptyText = Send(HttpMethod.Post, "/v1/translate", "{}"))
        {
            check((int)emptyText.StatusCode == 400, "缺少 text 返回 400");
            check(ReadBody(emptyText).Contains("empty_text", StringComparison.Ordinal), "缺少 text 的错误码正确");
        }

        using (var badTarget = Send(HttpMethod.Post, "/v1/translate", "{\"text\":\"Hello\",\"target\":\"ja\"}"))
            check((int)badTarget.StatusCode == 400, "不支持的 target 返回 400");

        using (var badJson = Send(HttpMethod.Post, "/v1/translate", "{"))
            check((int)badJson.StatusCode == 400, "非法 JSON 返回 400");

        using (var badType = Send(HttpMethod.Post, "/v1/translate", "{\"text\":\"Hello\"}",
                   contentType: "text/plain"))
            check((int)badType.StatusCode == 415, "非 JSON Content-Type 返回 415");

        // 离线包缺失 -> 409; 已安装时真的能翻 (两种状态都验证, 不写死某一种)
        using (var translate = Send(HttpMethod.Post, "/v1/translate",
                   "{\"text\":\"Hello world\",\"target\":\"zh\"}"))
        {
            int status = (int)translate.StatusCode;
            string body = ReadBody(translate);
            if (OfflineTranslationPack.IsInstalled(OfflineDirection.EnZh))
            {
                check(status == 200 && body.Contains("\"translation\"", StringComparison.Ordinal),
                    "离线包已安装时 /v1/translate 返回译文");
            }
            else
            {
                check(status == 409 && body.Contains("offline_pack_missing", StringComparison.Ordinal),
                    "离线包缺失时返回 409 与 offline_pack_missing");
            }
        }

        // chat.completions
        using (var stream = Send(HttpMethod.Post, "/v1/chat/completions",
                   "{\"model\":\"snipaste-zh\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"Hello\"}]}"))
            check((int)stream.StatusCode == 400 &&
                  ReadBody(stream).Contains("stream_not_supported", StringComparison.Ordinal),
                "stream=true 返回 400");

        using (var noUser = Send(HttpMethod.Post, "/v1/chat/completions",
                   "{\"messages\":[{\"role\":\"system\",\"content\":\"ignored\"}]}"))
            check((int)noUser.StatusCode == 400, "没有 user 消息返回 400");

        // 以下用裸 TCP: 需要构造 HttpClient 不会发的非法头, 或需要把整个请求体一次写完
        string Raw(string request, int settleMilliseconds = 0)
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            // 超时必须有: 服务端一旦回归成"不响应", 自检应该给一条 FAIL, 而不是在这里挂死
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            using NetworkStream stream = client.GetStream();
            byte[] bytes = Encoding.UTF8.GetBytes(request);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();

            // 让服务端先把响应写出来、再关闭连接, 复现"响应写完就 close"的 RST 竞态
            if (settleMilliseconds > 0)
                Thread.Sleep(settleMilliseconds);

            using var received = new MemoryStream();
            var buffer = new byte[4096];
            try
            {
                while (true)
                {
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                        break;
                    received.Write(buffer, 0, read);
                }
            }
            catch (IOException)
            {
                // 读超时 / 连接被重置: 保留已收到的字节并加标记, 让断言失败而不是让自检挂住
                return Encoding.UTF8.GetString(received.ToArray()) + "<read-failed>";
            }

            return Encoding.UTF8.GetString(received.ToArray());
        }

        string authLine = "Authorization: Bearer " + token + "\r\n";

        check(Raw("GET /health HTTP/1.1\r\nHost: evil.example\r\n" + authLine + "\r\n")
              .StartsWith("HTTP/1.1 403", StringComparison.Ordinal),
            "非环回 Host 返回 403 (DNS rebinding 防护)");

        check(Raw("GET /health HTTP/1.1\r\n" + authLine + "\r\n")
              .StartsWith("HTTP/1.1 403", StringComparison.Ordinal),
            "缺 Host 头返回 403");

        check(Raw("POST /v1/translate HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n" + authLine +
                  "Transfer-Encoding: chunked\r\n\r\n")
              .StartsWith("HTTP/1.1 400", StringComparison.Ordinal),
            "chunked 请求返回 400");

        check(Raw("POST /v1/translate HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n" + authLine +
                  "Content-Type: application/json\r\nContent-Length: 300000\r\n\r\n")
              .StartsWith("HTTP/1.1 413", StringComparison.Ordinal),
            "超大请求体返回 413 (不读体)");

        // 提前拒绝 (401/413/415) 时服务端也必须把请求体排空再关闭: 直接 close 会让 Windows 用 RST
        // 代替 FIN, 客户端一个字节都读不到 (实测 3KB 体即可复现)。
        //
        // 为什么用裸 TCP 并在发完后停一下再读: HttpClient 读得太快, 有时会赢下"响应先到、RST 后到"
        // 这个竞态, 断言就失去守门意义。停一下再读才是稳定的复现方式。
        string plainReply = Raw("POST /v1/translate HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n" + authLine +
                                "Content-Type: text/plain\r\nContent-Length: 8192\r\n\r\n" + new string('a', 8192),
                                settleMilliseconds: 150);
        check(plainReply.StartsWith("HTTP/1.1 415", StringComparison.Ordinal),
            "8KB 非 JSON 请求体仍能收到 415 (响应不被 RST 吞掉; 实得 \"" +
            plainReply[..Math.Min(48, plainReply.Length)] + "\")");

        // 413 最严重: 客户端还在发体, 服务端已经拒绝; 而且这里 Content-Length 超过上限,
        // 走的是"长度未知, 尽力排空"那条分支 —— 不排空必然被 RST 吞掉
        check(Raw("POST /v1/translate HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n" + authLine +
                  "Content-Type: application/json\r\nContent-Length: 300000\r\n\r\n" + new string('a', 300000),
                  settleMilliseconds: 150)
              .StartsWith("HTTP/1.1 413", StringComparison.Ordinal),
            "带 300KB 体的超大请求仍能收到 413 (不读体也不吞响应)");


        // 停止后端口必须释放, 且能重新绑定 (设置里改端口/退出都依赖这一点)
        server.Stop();
        check(!server.IsRunning, "Stop 后状态为未运行");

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
        check(refused, "停止后端口不再接受连接");

        var rebound = new TcpListener(IPAddress.Loopback, port);
        try
        {
            rebound.Start();
            check(true, "停止后端口可被重新绑定");
        }
        catch (SocketException)
        {
            check(false, "停止后端口可被重新绑定");
        }
        finally
        {
            try { rebound.Stop(); } catch { /* 已停止 */ }
        }
    }
}
