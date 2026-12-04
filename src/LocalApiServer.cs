using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SnipasteOcr;

/// <summary>
/// 只对本机开放的翻译 API (TcpListener + 最小 HTTP/1.1)。
///
/// 为什么不用 HttpListener / Kestrel: 见 <see cref="LocalApiHttp"/> 的说明。
/// 本类只负责"监听 / 鉴权 / 路由 / 限流 / 错误映射", HTTP 细节全在 <see cref="LocalApiHttp"/>,
/// 翻译决策全在 <see cref="TranslationRouter"/> —— 三处各管一段, 避免规则漂移。
///
/// 安全不变量 (改动时必须保持):
/// - 固定 <see cref="IPAddress.Loopback"/>, 不提供"监听所有网卡"选项;
/// - 所有端点都要求 Bearer Token (包括 /health): 少一个例外, 就多一条不需鉴权的探测面;
/// - 请求体 256KB、头 16KB、读 15 秒、翻译 60 秒、队列 4;
/// - 任何异常只写 <see cref="AppLog"/>, 返回中文提示 + 稳定错误码, 不把堆栈/原始异常给调用方。
/// </summary>
internal sealed class LocalApiServer : IDisposable
{
    /// <summary>同时排队的翻译上限 (1 个执行 + 3 个等待)</summary>
    public const int MaxQueuedTranslations = 4;

    /// <summary>读请求行/头/体的超时 (秒)</summary>
    public const int ReadTimeoutSeconds = 15;

    /// <summary>单次翻译的超时 (秒)</summary>
    public const int TranslateTimeoutSeconds = 60;

    /// <summary>
    /// 提前拒绝时最多排空多少请求体字节 (请求体上限 256KB, 留足余量)。
    /// 见 <see cref="RespondAndDrainAsync"/> 的说明 —— 不排空就会用 RST 吞掉自己刚写的响应。
    /// </summary>
    private const int MaxDrainBytes = 1024 * 1024;

    /// <summary>排空等多久就放弃 (毫秒); 排空只是为了让客户端能读到响应, 不值得多等</summary>
    private const int DrainTimeoutMilliseconds = 300;

    private readonly object _lifecycle = new();
    private readonly object _connectionsLock = new();
    private readonly List<Task> _connections = [];
    private readonly SemaphoreSlim _translateGate = new(1, 1);

    /// <summary>
    /// 每次请求都重新取设置 (而不是 Start 时快照): 用户在托盘里改离线/云端/接口地址后,
    /// 已在运行的 API 必须立即按新规则判断, 否则会出现"设置里已关掉云端、脚本仍能发出去"。
    /// </summary>
    private readonly Func<AppSettings> _settings;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private string _token = "";
    private int _port;
    private int _queueDepth;
    private int _chatSequence;
    private volatile bool _running;
    private string? _lastError;

    /// <param name="settingsProvider">设置来源; 默认读 <see cref="SettingsStore.Current"/> (自检注入固定配置)</param>
    public LocalApiServer(Func<AppSettings>? settingsProvider = null)
        => _settings = settingsProvider ?? (() => SettingsStore.Current);

    /// <summary>是否正在监听</summary>
    public bool IsRunning => _running;

    /// <summary>实际监听端口 (启动后可知; 设置里写 0 时由系统分配, 仅供自检)</summary>
    public int Port => _port;

    /// <summary>最近一次启动失败的原因 (界面显示"实际状态"用)</summary>
    public string? LastError => _lastError;

    /// <summary>
    /// 启动监听。失败时不改变"未运行"状态, 并把原因写进 <see cref="LastError"/> ——
    /// 界面必须显示真实结果, 不能只把复选框留着。
    /// </summary>
    public bool Start(AppSettings settings, out string? error)
    {
        Stop();

        _lastError = null;
        error = null;

        int port = settings.LocalApiPort;
        if (port != 0 && port is < 1024 or > 65535)
        {
            error = "本机 API 端口必须在 1024–65535 之间。";
            _lastError = error;
            return false;
        }

        if (!ProtectedKey.TryUnprotect(settings.LocalApiTokenProtected, out string token) || token.Length == 0)
        {
            error = "本机 API Token 缺失或无法解密（换机器/账户后需要重新生成）。";
            _lastError = error;
            return false;
        }

        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start(backlog: 16);
        }
        catch (SocketException ex)
        {
            try { listener.Stop(); } catch { /* 未成功启动, 忽略 */ }
            error = DescribeSocketError(ex, port);
            _lastError = error;
            return false;
        }
        catch (Exception ex)
        {
            try { listener.Stop(); } catch { /* 同上 */ }
            AppLog.Write("本机 API 启动监听", ex);
            error = "本机 API 启动失败，请查看日志：" + AppLog.FilePath;
            _lastError = error;
            return false;
        }

        int actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource();

        lock (_lifecycle)
        {
            _listener = listener;
            _cts = cts;
            _token = token;
            _port = actualPort;
            _running = true;
            _lastError = null;
        }

        _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
        return true;
    }

    /// <summary>停止监听并等待少量在途连接; 异常一律吞掉, 退出流程不能被 API 拖住</summary>
    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? accept;
        Task[] connections;

        lock (_lifecycle)
        {
            if (!_running && _listener is null)
                return;

            _running = false;
            listener = _listener;
            cts = _cts;
            accept = _acceptTask;
            _listener = null;
            _cts = null;
            _acceptTask = null;

            lock (_connectionsLock)
                connections = [.. _connections];
        }

        try { cts?.Cancel(); } catch { /* 已释放 */ }
        try { listener?.Stop(); } catch { /* 已停止 */ }

        try { accept?.Wait(1500); } catch { /* 取消/异常都算已结束 */ }
        if (connections.Length > 0)
        {
            try { Task.WaitAll(connections, 1500); } catch { /* 超时也继续 */ }
        }

        cts?.Dispose();
    }

    /// <inheritdoc />
    public void Dispose() => Stop();

    // ===== 生命周期 =====

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                // 瞬时失败 (例如对端在 accept 前 RST): 稍等再继续, 不要把监听循环打死
                try { await Task.Delay(50, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            var task = HandleConnectionAsync(client, cancellationToken);
            lock (_connectionsLock)
                _connections.Add(task);

            _ = task.ContinueWith(
                finished =>
                {
                    lock (_connectionsLock)
                        _connections.Remove(finished);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken serverToken)
    {
        using (client)
        using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
        {
            readCts.CancelAfter(TimeSpan.FromSeconds(ReadTimeoutSeconds));
            try
            {
                client.NoDelay = true;
                using NetworkStream stream = client.GetStream();

                var head = await ReadHeadAsync(stream, readCts.Token).ConfigureAwait(false);
                if (head is null)
                    return; // 对端什么都没发就断开

                // 解析请求头时可能顺手把请求体开头一起读走了: 那部分已离开 socket,
                // 提前拒绝时不能重复排空 (见下面 unreadBody 的计算)。
                long leftover = Math.Max(0, head.Value.TotalRead - Math.Max(0, head.Value.Length));

                if (head.Value.Length < 0)
                {
                    await RespondAndDrainAsync(stream, Fail(400, "请求头超过 16 KB 上限。", "header_too_large"),
                        unreadBody: -1, serverToken).ConfigureAwait(false);
                    return;
                }

                if (!LocalApiHttp.TryParseHead(head.Value.Buffer, head.Value.Length, out var parsed, out var failure))
                {
                    await RespondAndDrainAsync(stream, Fail(failure), unreadBody: -1, serverToken)
                        .ConfigureAwait(false);
                    return;
                }

                // 已被读走的正是请求体的前缀, 剩下还没进入进程的部分才需要排空
                long unreadBody = Math.Max(0, parsed!.ContentLength - leftover);

                // Host 校验先于鉴权: 非环回 Host 一律拒绝, 不给恶意网页任何探测机会
                if (!LocalApiHttp.IsLoopbackHost(parsed.Header("Host"), _port))
                {
                    await RespondAndDrainAsync(stream, Fail(403,
                        $"Host 头必须是环回地址 {LocalApiHttp.LoopbackHostText(_port)}。",
                        "host_not_allowed"), unreadBody, serverToken).ConfigureAwait(false);
                    return;
                }

                if (!LocalApiHttp.TryReadBearer(parsed.Header("Authorization"), out string provided) ||
                    !LocalApiHttp.TokenMatches(_token, provided))
                {
                    var unauthorized = Fail(401,
                        "缺少或错误的本机 API Token（Authorization: Bearer <token>）。",
                        "invalid_token");
                    unauthorized.Headers = [("WWW-Authenticate", "Bearer")];
                    await RespondAndDrainAsync(stream, unauthorized, unreadBody, serverToken)
                        .ConfigureAwait(false);
                    return;
                }

                var route = LocalApiHttp.Route(parsed.Path);

                // 不实现 CORS 预检: 浏览器直连本机 API 属于跨域, 默认拒绝;
                // 需要浏览器接入时应显式设计 Origin 白名单, 而不是顺手放行 OPTIONS。
                if (string.Equals(parsed.Method, "OPTIONS", StringComparison.Ordinal))
                {
                    var options = Fail(405,
                        "本机 API 不支持 CORS 预检（不返回 Access-Control-Allow-*）。",
                        "method_not_allowed");
                    options.Headers = [("Allow", "GET, POST")];
                    await RespondAndDrainAsync(stream, options, unreadBody, serverToken).ConfigureAwait(false);
                    return;
                }

                if (route == LocalApiRoute.NotFound)
                {
                    await RespondAndDrainAsync(stream, Fail(404, "未知的接口路径。", "not_found"),
                        unreadBody, serverToken).ConfigureAwait(false);
                    return;
                }

                if (!LocalApiHttp.IsMethodAllowed(route, parsed.Method, out string allow))
                {
                    var methodNotAllowed = Fail(405, $"该接口只接受 {allow} 请求。", "method_not_allowed");
                    methodNotAllowed.Headers = [("Allow", allow)];
                    await RespondAndDrainAsync(stream, methodNotAllowed, unreadBody, serverToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (route is LocalApiRoute.Translate or LocalApiRoute.ChatCompletions &&
                    !LocalApiHttp.IsJsonContentType(parsed.Header("Content-Type")))
                {
                    await RespondAndDrainAsync(stream, Fail(415,
                        "请求体必须是 application/json。", "unsupported_media_type"),
                        unreadBody, serverToken).ConfigureAwait(false);
                    return;
                }

                string body = "";
                if (parsed.ContentLength > 0)
                {
                    // 头与体可能在同一批字节里到达: head 读取时多读的部分必须交给体解析,
                    // 否则这部分字节已经离开 socket, 再从流里等就会永远等不到 (实测卡死)。
                    // leftover 就是上面已经算好的"多读字节"; 请求头上限 16KB, 转 int 安全。
                    var prefix = head.Value.Buffer.AsMemory(head.Value.Length, (int)leftover);
                    byte[]? payload = await ReadBodyAsync(stream, (int)parsed.ContentLength, prefix, readCts.Token)
                        .ConfigureAwait(false);
                    if (payload is null)
                    {
                        await RespondAsync(stream, Fail(400, "请求体不完整。", "incomplete_body"),
                            serverToken).ConfigureAwait(false);
                        return;
                    }
                    body = Encoding.UTF8.GetString(payload);
                }

                // 头/体已经读完, 把超时放宽到翻译预算
                readCts.CancelAfter(TimeSpan.FromSeconds(TranslateTimeoutSeconds));

                LocalApiResponse response;
                try
                {
                    response = await DispatchAsync(route, body, readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    response = Fail(500, "翻译超时，请稍后重试。", "timeout");
                }
                catch (Exception ex)
                {
                    AppLog.Write("本机 API 请求处理失败", ex);
                    response = Fail(500, "内部错误，详情已写入日志。", "internal_error");
                }

                await RespondAsync(stream, response, serverToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 读超时/服务停止: 直接断开, 不写日志 (慢连接是预期情况)
            }
            catch (IOException)
            {
                // 对端提前断开: 同样不写日志
            }
            catch (Exception ex)
            {
                AppLog.Write("本机 API 连接处理失败", ex);
            }
        }
    }

    private Task<LocalApiResponse> DispatchAsync(LocalApiRoute route, string body, CancellationToken cancellationToken)
    {
        switch (route)
        {
            case LocalApiRoute.Health:
                return Task.FromResult(HandleHealth());
            case LocalApiRoute.Models:
                return Task.FromResult(HandleModels());
            case LocalApiRoute.Translate:
                return HandleTranslateAsync(body, cancellationToken);
            case LocalApiRoute.ChatCompletions:
                return HandleChatAsync(body, cancellationToken);
            default:
                return Task.FromResult(Fail(404, "未知的接口路径。", "not_found"));
        }
    }

    // ===== 端点 =====

    private LocalApiResponse HandleHealth()
    {
        var settings = _settings();
        bool offlineInstalled = OfflineTranslationPack.IsInstalled(OfflineDirection.EnZh)
                                || OfflineTranslationPack.IsInstalled(OfflineDirection.ZhEn);

        var value = new LocalApiHealthResponse
        {
            Status = "ok",
            Version = VersionText,
            Engine = TranslationRouter.EngineNameForSettings(settings),
            OfflineInstalled = offlineInstalled,
            CloudAllowed = settings.LocalApiAllowCloud,
            Port = _port,
        };
        return new LocalApiResponse(200, LocalApiJson.Health(value));
    }

    private static LocalApiResponse HandleModels()
    {
        var list = new LocalApiModelList
        {
            Data =
            [
                new LocalApiModelInfo { Id = "snipaste-translate" },
                new LocalApiModelInfo { Id = "snipaste-en" },
                new LocalApiModelInfo { Id = "snipaste-zh" },
            ],
        };
        return new LocalApiResponse(200, LocalApiJson.Models(list));
    }

    /// <summary>POST /v1/translate</summary>
    private async Task<LocalApiResponse> HandleTranslateAsync(string body, CancellationToken cancellationToken)
    {
        var request = LocalApiJson.TryReadTranslate(body, out string? jsonError);
        if (request is null)
            return Fail(400, jsonError ?? "请求体不是合法的 JSON。", "invalid_json");

        if (string.IsNullOrWhiteSpace(request.Text))
            return Fail(400, "text 不能为空。", TranslationRouteError.EmptyText);

        var settings = _settings();
        if (!TryResolveTarget(request.Target, model: null, settings, out string target, out string? targetError))
            return Fail(400, targetError!, TranslationRouteError.TargetNotSupported);

        var outcome = await TranslateCoreAsync(request.Text, target, settings, cancellationToken).ConfigureAwait(false);
        if (outcome.Failure is { Status: > 0 } failure)
            return Fail(failure);

        var result = outcome.Result!;
        var value = new LocalApiTranslateResponse
        {
            Translation = result.Text,
            Source = string.IsNullOrWhiteSpace(request.Source) ? "auto" : request.Source.Trim(),
            Target = outcome.Target,
            Engine = outcome.Engine,
            Truncated = outcome.Truncated,
            Tokens = result.CompletionTokens,
            Echo = result.Echo,
        };
        return new LocalApiResponse(200, LocalApiJson.Translate(value));
    }

    /// <summary>POST /v1/chat/completions (OpenAI 兼容子集, 只支持非流式)</summary>
    private async Task<LocalApiResponse> HandleChatAsync(string body, CancellationToken cancellationToken)
    {
        var request = LocalApiJson.TryReadChat(body, out string? jsonError);
        if (request is null)
            return Fail(400, jsonError ?? "请求体不是合法的 JSON。", "invalid_json");

        if (request.Stream)
        {
            return Fail(400, "当前不支持流式响应（stream=true），请改为 stream=false。",
                "stream_not_supported");
        }

        string? userText = null;
        if (request.Messages is { Length: > 0 })
        {
            // 只取最后一条 user 消息: system 不参与方向判断, 也不应被当成待翻译内容
            for (int i = request.Messages.Length - 1; i >= 0; i--)
            {
                var message = request.Messages[i];
                if (string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase) &&
                    message.Content is { Length: > 0 })
                {
                    userText = message.Content;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(userText))
            return Fail(400, "messages 里必须有一条非空的 role=user 消息。", "missing_user_message");

        string model = string.IsNullOrWhiteSpace(request.Model) ? "snipaste-translate" : request.Model.Trim();
        var settings = _settings();
        if (!TryResolveTarget(requested: null, model, settings, out string target, out string? targetError))
            return Fail(400, targetError!, TranslationRouteError.TargetNotSupported);

        var outcome = await TranslateCoreAsync(userText, target, settings, cancellationToken).ConfigureAwait(false);
        if (outcome.Failure is { Status: > 0 } failure)
            return Fail(failure);

        var result = outcome.Result!;
        long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var response = new LocalApiChatResponse
        {
            Id = $"chatcmpl-local-{created}-{Interlocked.Increment(ref _chatSequence)}",
            Created = created,
            Model = model,
            Choices =
            [
                new LocalApiChatChoice
                {
                    Index = 0,
                    Message = new LocalApiChatMessage { Role = "assistant", Content = result.Text },
                    FinishReason = outcome.Truncated ? "length" : "stop",
                },
            ],
            Usage = new LocalApiChatUsage
            {
                PromptTokens = 0,
                CompletionTokens = result.CompletionTokens,
                TotalTokens = result.CompletionTokens,
            },
        };
        return new LocalApiResponse(200, LocalApiJson.Chat(response));
    }

    // ===== 翻译执行 =====

    private readonly record struct TranslateOutcome(
        TranslateResult? Result, string Target, string Engine, bool Truncated, LocalApiFailure Failure);

    /// <summary>
    /// 统一的翻译执行: 路由 -> 排队 -> 执行 -> 结果校验。
    /// 两条端点 (/v1/translate 与 /v1/chat/completions) 共用这一份, 不各写一遍。
    /// </summary>
    private async Task<TranslateOutcome> TranslateCoreAsync(
        string text, string target, AppSettings settings, CancellationToken cancellationToken)
    {
        string limited = TranslateClient.LimitInput(text, out bool truncated);

        // 云端才需要 Key; 离线/自建端点通常不校验 (真需要时服务端会返回 401)
        string apiKey = "";
        if (!settings.PreferOfflineTranslation)
            ProtectedKey.TryUnprotect(settings.TranslateApiKeyProtected, out apiKey);

        if (!TranslationRouter.TryPrepare(limited, target, settings, apiKey, localApi: true,
                out var plan, out var routeError))
        {
            return new TranslateOutcome(null, target, "", truncated,
                new LocalApiFailure(StatusForRouteError(routeError.Code), routeError.Code, routeError.Message));
        }

        int depth = Interlocked.Increment(ref _queueDepth);
        if (depth > MaxQueuedTranslations)
        {
            Interlocked.Decrement(ref _queueDepth);
            return new TranslateOutcome(null, target, plan.EngineName, truncated,
                new LocalApiFailure(429, "busy", "翻译队列已满，请稍后重试。"));
        }

        bool acquired = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(TranslateTimeoutSeconds));

            acquired = await _translateGate
                .WaitAsync(TimeSpan.FromSeconds(TranslateTimeoutSeconds), cancellationToken)
                .ConfigureAwait(false);
            if (!acquired)
            {
                return new TranslateOutcome(null, plan.Target, plan.EngineName, truncated,
                    new LocalApiFailure(429, "busy", "翻译队列繁忙，请稍后重试。"));
            }

            var result = await TranslationRouter.RunAsync(plan, timeout.Token).ConfigureAwait(false);

            if (!result.Ok)
            {
                return new TranslateOutcome(null, plan.Target, plan.EngineName, truncated,
                    new LocalApiFailure(500, "translate_failed",
                        string.IsNullOrWhiteSpace(result.Error) ? "翻译失败。" : result.Error));
            }

            return new TranslateOutcome(result, plan.Target, plan.EngineName, truncated, LocalApiFailure.None);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // 连接已超时/服务在停止: 交给上层直接断开
        }
        catch (OperationCanceledException)
        {
            return new TranslateOutcome(null, target, plan.EngineName, truncated,
                new LocalApiFailure(500, "timeout", "翻译超时，请稍后重试。"));
        }
        finally
        {
            if (acquired)
                _translateGate.Release();
            Interlocked.Decrement(ref _queueDepth);
        }
    }

    /// <summary>
    /// 解析目标语言。优先级: 显式 target > model 别名 > 设置。
    /// 只接受中英双向 (离线模型能力边界); 云端虽然能翻更多语言, 但对外契约保持一致,
    /// 避免"同一个参数离线 400、云端 200"这种随设置变化的接口行为。
    /// </summary>
    internal static bool TryResolveTarget(
        string? requested, string? model, AppSettings settings, out string target, out string? error)
    {
        target = "";
        error = null;

        string value = (requested ?? "").Trim();
        string? modelTarget = model?.Trim() switch
        {
            "snipaste-en" => "English",
            "snipaste-zh" => "简体中文",
            _ => null,
        };

        if (value.Length == 0 || value.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            target = modelTarget ?? settings.TranslateTargetLanguage;
            return true;
        }

        if (value.Equals("en", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("english", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("英文", StringComparison.Ordinal))
        {
            target = "English";
            return true;
        }

        if (value.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("zh-cn", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("zh-hans", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("chinese", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("中文", StringComparison.Ordinal) ||
            value.Equals("简体中文", StringComparison.Ordinal))
        {
            target = "简体中文";
            return true;
        }

        error = "target 只支持 auto / en / zh（本服务的离线模型仅支持中英互译）。";
        return false;
    }

    private static int StatusForRouteError(string code) => code switch
    {
        TranslationRouteError.EmptyText => 400,
        TranslationRouteError.TargetNotSupported => 400,
        TranslationRouteError.EndpointInvalid => 400,
        TranslationRouteError.CloudNotAllowed => 403,
        TranslationRouteError.OfflinePackMissing => 409,
        TranslationRouteError.CloudConsentMissing => 503,
        TranslationRouteError.CloudNotConfigured => 503,
        _ => 500,
    };

    // ===== 读写 =====

    /// <summary>
    /// 读到请求头结束。返回的 TotalRead 可能大于 Length (头与体一起到达),
    /// 调用方必须把多出来的字节当作请求体前缀 —— 丢掉了就会永远等不到那几字节。
    /// 返回 null = 对端未发送即断开, Length&lt;0 = 超过上限。
    /// </summary>
    private static async Task<(byte[] Buffer, int Length, int TotalRead)?> ReadHeadAsync(
        NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[4096];
        int count = 0;

        while (true)
        {
            int end = LocalApiHttp.FindHeaderEnd(buffer, count);
            if (end >= 0)
                return (buffer, end, count);

            if (count >= LocalApiHttp.MaxHeaderBytes)
                return (buffer, -1, count);

            if (count == buffer.Length)
                Array.Resize(ref buffer, Math.Min(buffer.Length * 2, LocalApiHttp.MaxHeaderBytes + 4));

            int read = await stream.ReadAsync(buffer.AsMemory(count, buffer.Length - count), cancellationToken)
                .ConfigureAwait(false);
            if (read <= 0)
                return count == 0 ? null : (buffer, count, count);

            count += read;
        }
    }

    /// <summary>读满 Content-Length; <paramref name="prefix"/> 是读头时一并读到的体前缀</summary>
    private static async Task<byte[]?> ReadBodyAsync(
        NetworkStream stream, int length, ReadOnlyMemory<byte> prefix, CancellationToken cancellationToken)
    {
        byte[] body = new byte[length];

        int copied = Math.Min(prefix.Length, length);
        prefix[..copied].CopyTo(body);

        int offset = copied;
        while (offset < length)
        {
            int read = await stream.ReadAsync(body.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
                return null;
            offset += read;
        }
        return body;
    }

    private static async Task RespondAsync(NetworkStream stream, LocalApiResponse response, CancellationToken cancellationToken)
    {
        byte[] payload = response.Headers.Length == 0
            ? LocalApiHttp.BuildResponse(response.Status, response.Json)
            : LocalApiHttp.BuildResponse(response.Status, response.Json, response.Headers);

        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// "写响应 + 半关闭发送方向 + 排空请求体" —— 所有在读体之前就返回的分支 (403/401/404/405/413/415)
    /// 都必须走这里, 不能直接 <see cref="RespondAsync"/>。
    ///
    /// 为什么必须排空: 这些分支早于请求体读取, `using (client)` 关连接时接收队列里还有未读字节,
    /// Windows 此时用 RST 代替 FIN —— 客户端会连刚刚写出的那段 JSON 都读不到。实测按同一读法
    /// (4096 缓冲读到头部结束即关闭), 请求体 3KB 起客户端就一个字节也收不到; 更小的体之所以
    /// "看起来正常", 只是因为头与体刚好在第一次读里一起被读走了, 纯属巧合。413 最严重: 客户端的
    /// 体还在路上, 服务端已经 close, 于是文档承诺的 "请求体过大" 提示对真实客户端不可达。
    ///
    /// 顺序也有讲究: 先写响应, 再 <c>Shutdown(Send)</c> 告诉对端响应已结束, 最后把剩余请求体读掉;
    /// 这样关闭时接收队列是空的, 走的是正常 FIN 而不是 RST。
    /// </summary>
    /// <param name="unreadBody">
    /// 还留在 socket 里的请求体字节数 (已随请求头一起读走的前缀要扣掉); -1 = 未知, 尽力排空。
    /// </param>
    private static async Task RespondAndDrainAsync(
        NetworkStream stream, LocalApiResponse response, long unreadBody, CancellationToken cancellationToken)
    {
        await RespondAsync(stream, response, cancellationToken).ConfigureAwait(false);

        try
        {
            stream.Socket.Shutdown(SocketShutdown.Send);
        }
        catch
        {
            // 对端已断开 / 无法半关闭: 排空没有意义, 交给 using 关闭
            return;
        }

        long remaining = unreadBody < 0 ? MaxDrainBytes : Math.Min(unreadBody, MaxDrainBytes);
        if (remaining == 0)
            return;

        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drainCts.CancelAfter(TimeSpan.FromMilliseconds(DrainTimeoutMilliseconds));

        byte[] buffer = new byte[4096];
        try
        {
            while (remaining > 0)
            {
                int read = await stream
                    .ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), drainCts.Token)
                    .ConfigureAwait(false);
                if (read <= 0)
                    break;
                remaining -= read;
            }
        }
        catch (OperationCanceledException)
        {
            // 排空超时 / 服务正在停止: 响应已经写出, 直接关闭即可
        }
        catch (IOException)
        {
            // 对端提前 RST: 同上, 排空只是尽力而为
        }
        catch (ObjectDisposedException)
        {
            // 流已随连接释放
        }
    }

    // ===== 工具 =====

    /// <summary>组装一次响应 (状态码 + JSON + 额外头)</summary>
    private sealed record LocalApiResponse(int Status, string Json)
    {
        public (string Name, string Value)[] Headers { get; set; } = [];
    }

    private static LocalApiResponse Fail(int status, string message, string? code = null)
        => new(status, LocalApiJson.Error(status, message, code));

    private static LocalApiResponse Fail(LocalApiFailure failure)
        => new(failure.Status, LocalApiJson.Error(failure.Status, failure.Message, failure.Code));

    private static string VersionText
        => typeof(LocalApiServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static string DescribeSocketError(SocketException exception, int port) => exception.SocketErrorCode switch
    {
        SocketError.AddressAlreadyInUse => $"端口 {port} 已被其它程序占用，请换一个端口。",
        SocketError.AccessDenied => $"监听 127.0.0.1:{port} 被系统策略拒绝，请换一个端口。",
        _ => $"监听 127.0.0.1:{port} 失败：{exception.Message}",
    };

    // ===== Token =====

    /// <summary>生成 32 字节随机 Token (Base64Url, 43 字符), 不用 GUID: GUID 只有 122 位有效熵</summary>
    public static string GenerateToken()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// 取可用 Token; 没有 (或换机器后无法解密) 时生成并写回 <paramref name="settings"/>。
    /// 调用方负责 <see cref="SettingsStore.Save"/>。
    /// </summary>
    public static string EnsureToken(AppSettings settings)
    {
        if (ProtectedKey.TryUnprotect(settings.LocalApiTokenProtected, out string existing) &&
            existing.Length > 0)
            return existing;

        string token = GenerateToken();
        string protectedToken = ProtectedKey.Protect(token);
        if (protectedToken.Length == 0)
            return "";

        settings.LocalApiTokenProtected = protectedToken;
        return token;
    }
}
