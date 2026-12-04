namespace SnipasteOcr;

/// <summary>一次翻译由谁执行: 本机离线模型, 还是 OpenAI 兼容接口 (云端或用户自建端点)。</summary>
internal enum TranslationEngine
{
    /// <summary>本机 OPUS-MT int8 离线模型 (中↔英)</summary>
    Offline,

    /// <summary>OpenAI 兼容接口 (官方端点或用户自建的本机服务)</summary>
    Remote,
}

/// <summary>
/// 已解析好的翻译执行计划: 路由结果 + 真正要发的文本/目标语言/凭据。
/// 计划只由 <see cref="TranslationRouter.TryPrepare"/> 产生, 调用方不得自行拼装。
/// </summary>
internal sealed record TranslationPlan(
    TranslationEngine Engine,
    OfflinePlan? Offline,
    string Text,
    string Target,
    string Model,
    string ApiKey,
    string BaseUrl)
{
    /// <summary>
    /// 对外的引擎标识 (API 的 /health 与 /v1/translate 共用)。
    /// 云端与自建端点分开命名, 便于调用方判断文字到底有没有出本机。
    /// </summary>
    public string EngineName => Engine == TranslationEngine.Offline
        ? "offline-opus-mt"
        : (TranslateClient.IsCustomEndpoint(BaseUrl) ? "openai-compatible" : "cloud-deepseek");
}

/// <summary>
/// 路由失败: <see cref="Message"/> 可直接展示, <see cref="Code"/> 是给 API 调用方的稳定错误码。
/// </summary>
internal readonly record struct TranslationRouteError(string Message, string Code)
{
    public const string EmptyText = "empty_text";
    public const string TargetNotSupported = "target_not_supported";
    public const string OfflinePackMissing = "offline_pack_missing";
    public const string EndpointInvalid = "endpoint_invalid";
    public const string CloudNotAllowed = "cloud_not_allowed";
    public const string CloudConsentMissing = "cloud_consent_missing";
    public const string CloudNotConfigured = "cloud_not_configured";
}

/// <summary>
/// 翻译路由的唯一来源 (结果窗口与本机 API 共用)。
///
/// 为什么必须抽出来: "离线还是云端"的判断同时承载了三条隐私规则 ——
/// 离线模式永不回退云端、官方端点需要单独的 API 授权、云端需要联网同意。
/// 一旦 UI 与 API 各写一份, 就会出现"界面里不出网、脚本调用却把文字发给云端"的事故。
///
/// 本类只做决策, 不发请求; 执行统一走 <see cref="RunAsync"/>。
/// </summary>
internal static class TranslationRouter
{
    /// <summary>
    /// 生成执行计划。
    /// <paramref name="target"/> 是配置里的目标语言 (可为「自动」); 实际方向由
    /// <see cref="TranslateClient.ResolveDirection"/> 统一解析。
    /// <paramref name="localApi"/> 为 true 时额外执行"API 允许云端"这道门 ——
    /// 该开关只约束后台调用, 用户亲手点「翻译」不受它限制。
    /// </summary>
    public static bool TryPrepare(
        string text, string target, AppSettings settings, string apiKey, bool localApi,
        out TranslationPlan plan, out TranslationRouteError error)
    {
        plan = null!;
        error = default;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = new TranslationRouteError("没有可翻译的文本。", TranslationRouteError.EmptyText);
            return false;
        }

        // 上限在客户端自身也有一份; 这里先截断是为了让方向判断与请求体长度一致
        string limited = TranslateClient.LimitInput(text, out _);
        var direction = TranslateClient.ResolveDirection(limited, target);

        if (settings.PreferOfflineTranslation)
        {
            // 离线模式**没有任何回退路径**: 包缺失或方向不支持都必须停住
            if (!LocalTranslation.TryCreatePlan(limited, direction.Target, out var offline, out string? message))
            {
                string code = LocalTranslation.IsSupportedTarget(direction.Target)
                    ? TranslationRouteError.OfflinePackMissing
                    : TranslationRouteError.TargetNotSupported;
                error = new TranslationRouteError(message ?? "离线翻译不可用。", code);
                return false;
            }

            plan = new TranslationPlan(
                TranslationEngine.Offline, offline, limited, direction.Target, "", "", "");
            return true;
        }

        string baseUrl = settings.TranslateBaseUrl?.Trim() ?? "";
        if (!TranslateClient.TryResolveEndpoint(baseUrl, out _))
        {
            // 非法地址不得回退官方端点: 用户填本机地址的本意是不出网
            error = new TranslationRouteError(
                "接口地址无效，请在托盘「翻译设置…」中填写以 http:// 或 https:// 开头的地址。",
                TranslationRouteError.EndpointInvalid);
            return false;
        }

        bool custom = TranslateClient.IsCustomEndpoint(baseUrl);
        if (!custom)
        {
            // 官方端点 = 文字会离开本机, 需要两道独立的同意:
            // ① 用户允许本机程序调用 API (LocalApiAllowCloud); ② 用户同意联网翻译。
            if (localApi && !settings.LocalApiAllowCloud)
            {
                error = new TranslationRouteError(
                    "本机 API 未获准使用云端翻译。请在托盘「本机 API…」中勾选“允许本机应用使用云端翻译”，" +
                    "或改用离线模型 / 本机接口地址。",
                    TranslationRouteError.CloudNotAllowed);
                return false;
            }

            if (!settings.TranslateConsentGiven)
            {
                error = new TranslationRouteError(
                    "尚未同意把文字发送到云端翻译，请先打开托盘「翻译设置…」同意联网。",
                    TranslationRouteError.CloudConsentMissing);
                return false;
            }

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                error = new TranslationRouteError(
                    "未配置 API Key，请在托盘「翻译设置…」中填写，或改用本机模型 / 离线模型。",
                    TranslationRouteError.CloudNotConfigured);
                return false;
            }
        }

        string model = string.IsNullOrWhiteSpace(settings.TranslateModel)
            ? TranslateClient.DefaultModel
            : settings.TranslateModel.Trim();

        plan = new TranslationPlan(
            TranslationEngine.Remote, null, limited, direction.Target, model, apiKey, baseUrl);
        return true;
    }

    /// <summary>执行计划; 异常与失败都已在各引擎内部转成 <see cref="TranslateResult"/></summary>
    public static Task<TranslateResult> RunAsync(TranslationPlan plan, CancellationToken cancellationToken)
        => plan.Engine == TranslationEngine.Offline
            ? LocalTranslation.RunAsync(plan.Offline!, cancellationToken)
            : TranslateClient.TranslateAsync(
                plan.Text, plan.Target, plan.Model, plan.ApiKey, cancellationToken, plan.BaseUrl);

    /// <summary>当前设置下会使用的引擎标识 (健康检查用, 不发起任何加载)</summary>
    public static string EngineNameForSettings(AppSettings settings)
        => settings.PreferOfflineTranslation
            ? "offline-opus-mt"
            : (TranslateClient.IsCustomEndpoint(settings.TranslateBaseUrl)
                ? "openai-compatible"
                : "cloud-deepseek");
}
