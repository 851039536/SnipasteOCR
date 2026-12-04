using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnipasteOcr;

/// <summary>
/// 本机 API 的 DTO 与源生成 JSON 上下文。
///
/// 为什么全部手写 DTO 而不复用 <see cref="TranslateClient"/> 的请求 DTO:
/// 那个 DTO 面向"上游 OpenAI 服务", 字段名与语义都被上游约定绑死 (thinking 等);
/// 本服务对外是另一套契约 (translation/truncated/engine), 混用会导致
/// 改上游兼容性时悄悄改掉本机 API 的响应形状。
///
/// 所有类型都必须登记在 <see cref="LocalApiJsonContext"/> 里 —— NativeAOT 裁剪后
/// 反射式序列化会在运行时抛 NotSupportedException。
/// </summary>
internal static class LocalApiJson
{
    /// <summary>统一错误体 (所有非 2xx 响应都是这个形状)</summary>
    public static string Error(int status, string message, string? code = null)
        => JsonSerializer.Serialize(
            new LocalApiErrorBody
            {
                Error = new LocalApiErrorInfo
                {
                    Message = message,
                    Type = LocalApiHttp.ErrorTypeFor(status),
                    Code = code ?? LocalApiHttp.DefaultErrorCode(status),
                },
            },
            LocalApiJsonContext.Default.LocalApiErrorBody);

    /// <summary>序列化健康检查响应</summary>
    public static string Health(LocalApiHealthResponse value)
        => JsonSerializer.Serialize(value, LocalApiJsonContext.Default.LocalApiHealthResponse);

    /// <summary>序列化模型列表</summary>
    public static string Models(LocalApiModelList value)
        => JsonSerializer.Serialize(value, LocalApiJsonContext.Default.LocalApiModelList);

    /// <summary>序列化翻译响应</summary>
    public static string Translate(LocalApiTranslateResponse value)
        => JsonSerializer.Serialize(value, LocalApiJsonContext.Default.LocalApiTranslateResponse);

    /// <summary>序列化 OpenAI 兼容的 chat.completion 响应</summary>
    public static string Chat(LocalApiChatResponse value)
        => JsonSerializer.Serialize(value, LocalApiJsonContext.Default.LocalApiChatResponse);

    /// <summary>
    /// 解析翻译请求; 失败返回 null, 并通过 <paramref name="error"/> 给出可直接展示的原因
    /// (永不把解析异常/堆栈抛给客户端)。
    /// </summary>
    public static LocalApiTranslateRequest? TryReadTranslate(string body, out string? error)
    {
        error = null;
        try
        {
            return JsonSerializer.Deserialize(body, LocalApiJsonContext.Default.LocalApiTranslateRequest);
        }
        catch (JsonException ex)
        {
            error = DescribeJsonError(ex);
            return null;
        }
    }

    /// <summary>解析 chat.completions 请求; 失败返回 null 与可展示的原因</summary>
    public static LocalApiChatRequest? TryReadChat(string body, out string? error)
    {
        error = null;
        try
        {
            return JsonSerializer.Deserialize(body, LocalApiJsonContext.Default.LocalApiChatRequest);
        }
        catch (JsonException ex)
        {
            error = DescribeJsonError(ex);
            return null;
        }
    }

    /// <summary>
    /// 把 <see cref="JsonException"/> 归成两句人话。
    ///
    /// 为什么要分两种: 语法错时 <see cref="JsonException.Path"/> 是 null 或 "$"; 只要给出了具体路径
    /// (如 <c>$.messages[0].content</c>), 就说明 JSON 本身能解析, 是字段类型/取值不符合本接口约定。
    /// 典型例子是 OpenAI 兼容客户端把 <c>content</c> 写成数组 —— 一律回"请求体不是合法的 JSON"
    /// 会把人带去检查自己的 JSON 格式, 方向完全错了。
    /// </summary>
    private static string DescribeJsonError(JsonException exception)
        => string.IsNullOrEmpty(exception.Path) || exception.Path == "$"
            ? "请求体不是合法的 JSON。"
            : $"请求体不是合法的 JSON，或字段 {exception.Path} 的类型不符合本接口约定。";
}

/// <summary>OpenAI 风格错误体的外层包装</summary>
internal sealed class LocalApiErrorBody
{
    public LocalApiErrorInfo Error { get; set; } = new();
}

/// <summary>错误详情: 中文可操作提示 + 稳定错误码</summary>
internal sealed class LocalApiErrorInfo
{
    public string Message { get; set; } = "";
    public string Type { get; set; } = "";
    public string Code { get; set; } = "";
}

/// <summary>POST /v1/translate 请求体</summary>
internal sealed class LocalApiTranslateRequest
{
    /// <summary>必填, 非空; 超过 8000 字按既有规则截断</summary>
    public string? Text { get; set; }

    /// <summary>auto / English / 简体中文 / en / zh; 缺省读设置</summary>
    public string? Target { get; set; }

    /// <summary>当前只回显, 不做语言检测</summary>
    public string? Source { get; set; }
}

/// <summary>POST /v1/translate 响应体</summary>
internal sealed class LocalApiTranslateResponse
{
    public string Translation { get; set; } = "";
    public string Source { get; set; } = "auto";
    public string Target { get; set; } = "";
    public string Engine { get; set; } = "";
    public bool Truncated { get; set; }
    public int Tokens { get; set; }

    /// <summary>译文疑似未被翻译 (模型原样返回) 时置 true, 与界面标注同一语义</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Echo { get; set; }
}

/// <summary>GET /health 响应体</summary>
internal sealed class LocalApiHealthResponse
{
    public string Status { get; set; } = "ok";
    public string Version { get; set; } = "";
    public string Api { get; set; } = LocalApiHttp.ApiName;
    public string Engine { get; set; } = "";
    public bool OfflineInstalled { get; set; }
    public bool CloudAllowed { get; set; }
    public int Port { get; set; }
}

/// <summary>GET /v1/models 响应体 (OpenAI 列表形状)</summary>
internal sealed class LocalApiModelList
{
    public string Object { get; set; } = "list";
    public LocalApiModelInfo[] Data { get; set; } = [];
}

/// <summary>模型别名: snipaste-translate / snipaste-en / snipaste-zh</summary>
internal sealed class LocalApiModelInfo
{
    public string Id { get; set; } = "";
    public string Object { get; set; } = "model";

    [JsonPropertyName("owned_by")]
    public string OwnedBy { get; set; } = "snipasteocr";
}

/// <summary>POST /v1/chat/completions 请求体 (只支持非流式)</summary>
internal sealed class LocalApiChatRequest
{
    public string? Model { get; set; }
    public LocalApiChatMessage[]? Messages { get; set; }
    public bool Stream { get; set; }
}

/// <summary>一条对话消息 (只取 content 为字符串的 user 消息)</summary>
internal sealed class LocalApiChatMessage
{
    public string? Role { get; set; }
    public string? Content { get; set; }
}

/// <summary>OpenAI 兼容的 chat.completion 响应</summary>
internal sealed class LocalApiChatResponse
{
    public string Id { get; set; } = "";
    public string Object { get; set; } = "chat.completion";
    public long Created { get; set; }
    public string Model { get; set; } = "";
    public LocalApiChatChoice[] Choices { get; set; } = [];
    public LocalApiChatUsage Usage { get; set; } = new();
}

/// <summary>一个候选回复; 离线模型没有采样, 永远只有一个</summary>
internal sealed class LocalApiChatChoice
{
    public int Index { get; set; }
    public LocalApiChatMessage Message { get; set; } = new();

    [JsonPropertyName("finish_reason")]
    public string FinishReason { get; set; } = "stop";
}

/// <summary>用量: 离线模型下 completion_tokens 是生成的 token 数, 不是计费 token</summary>
internal sealed class LocalApiChatUsage
{
    [JsonPropertyName("prompt_tokens")]
    public int PromptTokens { get; set; }

    [JsonPropertyName("completion_tokens")]
    public int CompletionTokens { get; set; }

    [JsonPropertyName("total_tokens")]
    public int TotalTokens { get; set; }
}

/// <summary>
/// 本机 API 的源生成上下文。
/// 属性名统一 camelCase (OpenAI 风格), 少数 snake_case 字段用 JsonPropertyName 单独标注。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LocalApiErrorBody))]
[JsonSerializable(typeof(LocalApiTranslateRequest))]
[JsonSerializable(typeof(LocalApiTranslateResponse))]
[JsonSerializable(typeof(LocalApiHealthResponse))]
[JsonSerializable(typeof(LocalApiModelList))]
[JsonSerializable(typeof(LocalApiChatRequest))]
[JsonSerializable(typeof(LocalApiChatResponse))]
internal sealed partial class LocalApiJsonContext : JsonSerializerContext
{
}
