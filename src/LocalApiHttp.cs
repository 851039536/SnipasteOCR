using System.Security.Cryptography;
using System.Text;

namespace SnipasteOcr;

/// <summary>本机 API 的路由 (固定 4 条, 不做通配/参数路由)。</summary>
internal enum LocalApiRoute
{
    NotFound,
    Health,
    Models,
    Translate,
    ChatCompletions,
}

/// <summary>解析失败: 直接带上要返回的状态码、稳定错误码与中文提示。</summary>
internal readonly record struct LocalApiFailure(int Status, string Code, string Message)
{
    public static readonly LocalApiFailure None = new(0, "", "");
}

/// <summary>解析后的请求头 (不含请求体)。</summary>
internal sealed class LocalApiRequestHead
{
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required string Version { get; init; }
    public required IReadOnlyDictionary<string, string> Headers { get; init; }
    public long ContentLength { get; init; }

    /// <summary>取头 (大小写不敏感); 不存在返回 null</summary>
    public string? Header(string name)
        => Headers.TryGetValue(name, out string? value) ? value : null;
}

/// <summary>
/// 本机 API 的 HTTP/1.1 子集解析与响应构造 (纯函数, 可离线断言)。
///
/// 为什么不用 HttpListener / Kestrel: 前者依赖 HTTP.sys, 非管理员通常要先
/// <c>netsh http add urlacl</c>, 且官方文档已标注不推荐新项目使用; 后者会把 ASP.NET
/// 共享框架拖进单文件发布。这里只需要"请求行 + 少量头 + Content-Length 体",
/// 自己解析约三百行, 且不新增任何依赖, 与 NativeAOT 单文件定位一致。
///
/// 安全边界在本文件里集中:
/// - 只接受环回 Host 头 (防 DNS rebinding / 恶意网页);
/// - Content-Length 上限 (防内存打爆), 不支持 chunked (明确报错而不是猜);
/// - Token 常量时间比较。
/// </summary>
internal static class LocalApiHttp
{
    /// <summary>请求行 + 头的总字节上限</summary>
    public const int MaxHeaderBytes = 16 * 1024;

    /// <summary>请求体上限 (翻译文本 8000 字, 256KB 足够宽裕)</summary>
    public const int MaxBodyBytes = 256 * 1024;

    /// <summary>API 标识 (健康检查返回)</summary>
    public const string ApiName = "snipaste-ocr-local";

    /// <summary>在缓冲区里找 "\r\n\r\n" 的结束位置 (返回其后第一个字节的下标); 未找到返回 -1</summary>
    public static int FindHeaderEnd(byte[] buffer, int count)
    {
        // 防御调用方传入超过缓冲区长度的计数 (自检/复用时的低级错误不该变成进程崩溃)
        if (count > buffer.Length)
            count = buffer.Length;

        for (int i = 3; i < count; i++)
        {
            if (buffer[i] == (byte)'\n' &&
                buffer[i - 1] == (byte)'\r' &&
                buffer[i - 2] == (byte)'\n' &&
                buffer[i - 3] == (byte)'\r')
                return i + 1;
        }
        return -1;
    }

    /// <summary>
    /// 解析请求行与头。<paramref name="length"/> 是包含空行终止符的字节数。
    /// 失败时 <paramref name="failure"/> 给出可直接返回给调用方的状态码与说明。
    /// </summary>
    public static bool TryParseHead(byte[] buffer, int length, out LocalApiRequestHead? head, out LocalApiFailure failure)
    {
        head = null;
        failure = LocalApiFailure.None;

        if (length <= 0 || length > MaxHeaderBytes + 4)
        {
            failure = new LocalApiFailure(400, "bad_request", "请求头为空或超过上限。");
            return false;
        }

        string text = Encoding.UTF8.GetString(buffer, 0, length);
        string[] lines = text.Split("\r\n", StringSplitOptions.None);
        if (lines.Length < 2)
        {
            failure = new LocalApiFailure(400, "bad_request", "请求格式不正确。");
            return false;
        }

        // 请求行: METHOD SP request-target SP HTTP/x.y
        string[] parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3)
        {
            failure = new LocalApiFailure(400, "bad_request", "请求行格式不正确。");
            return false;
        }

        string method = parts[0];
        string target = parts[1];
        string version = parts[2];

        if (version is not ("HTTP/1.1" or "HTTP/1.0"))
        {
            failure = new LocalApiFailure(400, "unsupported_version", "只支持 HTTP/1.0 与 HTTP/1.1。");
            return false;
        }

        if (target.Length > 2048)
        {
            failure = new LocalApiFailure(400, "bad_request", "请求路径过长。");
            return false;
        }

        string path = NormalizePath(target);
        if (path.Length == 0)
        {
            failure = new LocalApiFailure(400, "bad_request", "请求路径不合法。");
            return false;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0)
                break;

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                failure = new LocalApiFailure(400, "bad_request", "请求头格式不正确。");
                return false;
            }

            string name = line[..colon];
            if (name.Length == 0 || name.Any(char.IsWhiteSpace))
            {
                failure = new LocalApiFailure(400, "bad_request", "请求头名称不合法。");
                return false;
            }

            string value = line[(colon + 1)..].Trim();
            headers[name] = value;
        }

        if (headers.TryGetValue("Transfer-Encoding", out string? transferEncoding) &&
            !string.IsNullOrWhiteSpace(transferEncoding) &&
            !string.Equals(transferEncoding.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            // 不支持分块: 明说而不是猜长度, 否则调用方会看到"永远等不到响应"
            failure = new LocalApiFailure(400, "chunked_not_supported",
                "不支持 Transfer-Encoding: chunked，请改用 Content-Length。");
            return false;
        }

        long contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? rawLength))
        {
            if (!long.TryParse(rawLength.Trim(), out contentLength) || contentLength < 0)
            {
                failure = new LocalApiFailure(400, "bad_request", "Content-Length 不合法。");
                return false;
            }
        }
        else if (method == "POST")
        {
            failure = new LocalApiFailure(400, "missing_content_length", "POST 请求必须带 Content-Length。");
            return false;
        }

        if (contentLength > MaxBodyBytes)
        {
            failure = new LocalApiFailure(413, "body_too_large",
                $"请求体超过上限（{MaxBodyBytes / 1024} KB）。");
            return false;
        }

        head = new LocalApiRequestHead
        {
            Method = method,
            Path = path,
            Version = version,
            Headers = headers,
            ContentLength = contentLength,
        };
        return true;
    }

    /// <summary>
    /// 把请求目标归一成路径: 去掉查询串与尾部斜杠。
    /// 支持 origin-form (/v1/translate) 与 absolute-form (http://host/v1/translate, 代理风格)。
    /// </summary>
    public static string NormalizePath(string requestTarget)
    {
        string target = requestTarget.Trim();
        if (target.Length == 0)
            return "";

        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out Uri? uri))
                return "";
            target = uri.AbsolutePath;
        }

        int query = target.IndexOf('?');
        if (query >= 0)
            target = target[..query];

        if (!target.StartsWith('/'))
            return "";

        if (target.Length > 1 && target.EndsWith('/'))
            target = target.TrimEnd('/');

        return target;
    }

    /// <summary>固定路由表</summary>
    public static LocalApiRoute Route(string path) => path switch
    {
        "/health" => LocalApiRoute.Health,
        "/v1/models" => LocalApiRoute.Models,
        "/v1/translate" => LocalApiRoute.Translate,
        "/v1/chat/completions" => LocalApiRoute.ChatCompletions,
        _ => LocalApiRoute.NotFound,
    };

    /// <summary>该路由允许的方法; 不匹配时 <paramref name="allow"/> 用于 405 的 Allow 头</summary>
    public static bool IsMethodAllowed(LocalApiRoute route, string method, out string allow)
    {
        allow = route switch
        {
            LocalApiRoute.Health or LocalApiRoute.Models => "GET",
            LocalApiRoute.Translate or LocalApiRoute.ChatCompletions => "POST",
            _ => "",
        };

        return route switch
        {
            LocalApiRoute.Health or LocalApiRoute.Models => method == "GET",
            LocalApiRoute.Translate or LocalApiRoute.ChatCompletions => method == "POST",
            _ => false,
        };
    }

    /// <summary>
    /// Host 头必须是环回地址, 且端口与服务器一致 (缺端口只在默认 80 端口时放行 ——
    /// 本服务永远不监听 80, 因此等价于必须带端口)。
    ///
    /// 为什么必须校验: 恶意网页可以把自己的域名解析到 127.0.0.1 (DNS rebinding),
    /// 浏览器随后会把请求发给本服务。只认 127.0.0.1 / localhost / [::1] 就能挡住。
    /// </summary>
    public static bool IsLoopbackHost(string? hostHeader, int port)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
            return false;

        string host = hostHeader.Trim();
        string name;
        int? hostPort = null;

        if (host.StartsWith('['))
        {
            int close = host.IndexOf(']');
            if (close < 0)
                return false;

            name = host[1..close];
            string rest = host[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':' || !TryParsePort(rest[1..], out int value))
                    return false;
                hostPort = value;
            }
        }
        else
        {
            int colon = host.LastIndexOf(':');
            if (colon >= 0)
            {
                name = host[..colon];
                if (!TryParsePort(host[(colon + 1)..], out int value))
                    return false;
                hostPort = value;
            }
            else
            {
                name = host;
            }
        }

        if (!IsLoopbackName(name))
            return false;

        return hostPort is null ? port == 80 : hostPort == port;
    }

    private static bool IsLoopbackName(string name)
        => name.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
           || name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
           || name.Equals("::1", StringComparison.OrdinalIgnoreCase);

    private static bool TryParsePort(string text, out int port)
    {
        port = 0;
        if (text.Length is 0 or > 5 || !int.TryParse(text, out port))
            return false;
        return port is >= 1 and <= 65535;
    }

    /// <summary>从 Authorization 头取 Bearer Token (scheme 大小写不敏感)</summary>
    public static bool TryReadBearer(string? authorization, out string token)
    {
        token = "";
        if (string.IsNullOrWhiteSpace(authorization))
            return false;

        string value = authorization.Trim();
        const string scheme = "Bearer ";
        if (!value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return false;

        token = value[scheme.Length..].Trim();
        return token.Length > 0;
    }

    /// <summary>常量时间比较, 避免通过响应时间逐字符猜 Token</summary>
    public static bool TokenMatches(string expected, string provided)
    {
        if (expected.Length == 0 || provided.Length == 0)
            return false;

        byte[] a = Encoding.UTF8.GetBytes(expected);
        byte[] b = Encoding.UTF8.GetBytes(provided);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>Content-Type 是否为 JSON (允许带 charset 等参数; 也接受 +json 后缀)</summary>
    public static bool IsJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;

        int semicolon = contentType.IndexOf(';');
        string mediaType = (semicolon >= 0 ? contentType[..semicolon] : contentType).Trim();
        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
               || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>构造响应字节 (含状态行/头/体); 体一律 UTF-8 JSON</summary>
    public static byte[] BuildResponse(int status, string json, params (string Name, string Value)[] extraHeaders)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        var head = new StringBuilder(256);
        head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(ReasonPhrase(status)).Append("\r\n");
        head.Append("Content-Type: application/json; charset=utf-8\r\n");
        head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        head.Append("Cache-Control: no-store\r\n");
        head.Append("X-Content-Type-Options: nosniff\r\n");

        foreach (var (name, value) in extraHeaders)
            head.Append(name).Append(": ").Append(value).Append("\r\n");

        head.Append("Connection: close\r\n\r\n");

        byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
        var result = new byte[headBytes.Length + body.Length];
        headBytes.CopyTo(result, 0);
        body.CopyTo(result, headBytes.Length);
        return result;
    }

    /// <summary>状态码原因短语 (只覆盖本服务用到的几个)</summary>
    public static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Error",
    };

    /// <summary>按状态码映射本机 API 的稳定错误码 (供统一错误体使用)</summary>
    public static string DefaultErrorCode(int status) => status switch
    {
        400 => "bad_request",
        401 => "unauthorized",
        403 => "forbidden",
        404 => "not_found",
        405 => "method_not_allowed",
        409 => "not_ready",
        413 => "body_too_large",
        415 => "unsupported_media_type",
        429 => "busy",
        500 => "internal_error",
        503 => "not_configured",
        _ => "error",
    };

    /// <summary>本机 API 的默认错误类型 (与错误码同一来源, 避免各写一份字符串)</summary>
    public static string ErrorTypeFor(int status) => status switch
    {
        400 => "invalid_request",
        401 => "authentication_error",
        403 => "permission_error",
        404 => "not_found",
        405 => "method_not_allowed",
        409 => "not_ready",
        413 => "invalid_request",
        415 => "invalid_request",
        429 => "rate_limit",
        500 => "server_error",
        503 => "service_unavailable",
        _ => "error",
    };

    /// <summary>只把环回地址写进文案/日志, 不暴露监听细节以外的信息</summary>
    public static string LoopbackHostText(int port) => $"127.0.0.1:{port}";

    /// <summary>供测试与文档引用的环回地址</summary>
    public static string LoopbackBaseUrl(int port) => $"http://{LoopbackHostText(port)}";
}
