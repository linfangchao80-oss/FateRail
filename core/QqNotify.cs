using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace GenshinMulti;

/// <summary>
/// QQ 机器人通知场景分类（严格对应软件中实际存在的推送场景）。
/// 「测试连接」按钮不受分类开关拦截，始终可用。
/// </summary>
public enum QqNotifyCategory
{
    /// <summary>定时或双游联跑队列正式开跑前提醒。</summary>
    QueueStart,
    /// <summary>原神/星铁手动或 CLI 单账号执行成功通知。</summary>
    SingleAccountSuccess,
    /// <summary>联跑单号实时异常、单号失败/部分完成/超时，以及队列异常中止或前置异常未启动告警。</summary>
    FailureAlert,
    /// <summary>单游戏单独批跑完成，以及双游联跑中各游戏阶段结束后的详细报告。</summary>
    PerGameReport,
    /// <summary>定时或双游联跑全部结束后的跨游戏最终总览报告。</summary>
    DualQueueSummary,
    /// <summary>用户手动停止队列、取消待启动队列，或单账号取消/跳过通知。</summary>
    ManualStopAndSkip,
}

/// <summary>分类元数据（中文展示名、场景说明）与统一场景归类 helper。</summary>
public static class QqNotifyCategoryInfo
{
    public static string DisplayName(QqNotifyCategory category) => category switch
    {
        QqNotifyCategory.QueueStart => "队列启动提醒",
        QqNotifyCategory.SingleAccountSuccess => "单号完成通知",
        QqNotifyCategory.FailureAlert => "失败 / 异常 / 超时告警",
        QqNotifyCategory.PerGameReport => "单游戏批量 / 分游戏报告",
        QqNotifyCategory.DualQueueSummary => "双游联跑总汇总",
        QqNotifyCategory.ManualStopAndSkip => "手动停止 / 跳过通知",
        _ => category.ToString(),
    };

    public static string Description(QqNotifyCategory category) => category switch
    {
        QqNotifyCategory.QueueStart => "定时或双游联跑正式开跑前，推送待跑账号数与游戏顺序",
        QqNotifyCategory.SingleAccountSuccess => "原神/星铁手动或命令行单账号执行成功时推送结果",
        QqNotifyCategory.FailureAlert => "联跑单号实时异常、单号失败/部分完成/超时，以及队列异常中止或前置异常未启动时告警",
        QqNotifyCategory.PerGameReport => "原神/星铁单独批跑完成，及双游联跑各游戏阶段结束后的详细报告",
        QqNotifyCategory.DualQueueSummary => "定时或双游联跑全部结束后的跨游戏最终总览报告",
        QqNotifyCategory.ManualStopAndSkip => "用户手动停止队列、取消启动，或单账号取消/跳过（如今日已跑过、间隔不足、手动停止小助手）时通知",
        _ => "",
    };

    /// <summary>原神单账号执行结果归类：成功→单号完成，取消/跳过→手动停止/跳过，其余→失败异常告警。</summary>
    public static QqNotifyCategory ForGenshinSingle(RunReport? report) => report?.Result switch
    {
        "success" => QqNotifyCategory.SingleAccountSuccess,
        "cancelled" or "skipped" => QqNotifyCategory.ManualStopAndSkip,
        _ => QqNotifyCategory.FailureAlert,
    };

    /// <summary>星铁单账号执行结果归类：退出码 0→单号完成，交棒退出码 6→手动停止/跳过，其余→失败异常告警。</summary>
    public static QqNotifyCategory ForStarRailSingle(string? step, int code)
    {
        if (code == 0) return QqNotifyCategory.SingleAccountSuccess;
        if (string.Equals(step, "交棒", StringComparison.Ordinal) && code == 6)
            return QqNotifyCategory.ManualStopAndSkip;
        return QqNotifyCategory.FailureAlert;
    }

    /// <summary>联跑队列中止或未启动归类：退出码 3（用户主动停止/取消）→手动停止/跳过，其余→失败异常告警。</summary>
    public static QqNotifyCategory ForQueueAbort(int exitCode) =>
        exitCode == 3 ? QqNotifyCategory.ManualStopAndSkip : QqNotifyCategory.FailureAlert;
}

/// <summary>
/// 各 QQ 通知分类的独立开关配置，存于 app-settings.json 的 QqNotify.Categories 段。
/// 向后兼容：旧版配置缺少该段或缺少单项字段时，所有分类默认开启（true）。
/// </summary>
public sealed class QqNotifyCategorySettings
{
    public const int TotalCount = 6;

    public bool QueueStart { get; set; } = true;
    public bool SingleAccountSuccess { get; set; } = true;
    public bool FailureAlert { get; set; } = true;
    public bool PerGameReport { get; set; } = true;
    public bool DualQueueSummary { get; set; } = true;
    public bool ManualStopAndSkip { get; set; } = true;

    public bool IsEnabled(QqNotifyCategory category) => category switch
    {
        QqNotifyCategory.QueueStart => QueueStart,
        QqNotifyCategory.SingleAccountSuccess => SingleAccountSuccess,
        QqNotifyCategory.FailureAlert => FailureAlert,
        QqNotifyCategory.PerGameReport => PerGameReport,
        QqNotifyCategory.DualQueueSummary => DualQueueSummary,
        QqNotifyCategory.ManualStopAndSkip => ManualStopAndSkip,
        _ => true,
    };

    public int EnabledCount() =>
        (QueueStart ? 1 : 0) +
        (SingleAccountSuccess ? 1 : 0) +
        (FailureAlert ? 1 : 0) +
        (PerGameReport ? 1 : 0) +
        (DualQueueSummary ? 1 : 0) +
        (ManualStopAndSkip ? 1 : 0);

    public void SetAll(bool enabled)
    {
        QueueStart = enabled;
        SingleAccountSuccess = enabled;
        FailureAlert = enabled;
        PerGameReport = enabled;
        DualQueueSummary = enabled;
        ManualStopAndSkip = enabled;
    }

    /// <summary>快捷预设「仅异常与汇总」：保留异常告警、分游戏报告与双游总汇总，关闭启动/单号成功/手动停止跳过通知。</summary>
    public void ApplyAlertsAndSummaryOnly()
    {
        QueueStart = false;
        SingleAccountSuccess = false;
        FailureAlert = true;
        PerGameReport = true;
        DualQueueSummary = true;
        ManualStopAndSkip = false;
    }

    public QqNotifyCategorySettings Clone() => new()
    {
        QueueStart = QueueStart,
        SingleAccountSuccess = SingleAccountSuccess,
        FailureAlert = FailureAlert,
        PerGameReport = PerGameReport,
        DualQueueSummary = DualQueueSummary,
        ManualStopAndSkip = ManualStopAndSkip,
    };
}

/// <summary>
/// QQ 官方开放平台机器人通知设置，存于 app-settings.json 的 QqNotify 段。
/// 与 accounts.json / 凭证快照完全解耦；只存机器人自己的 AppId/ClientSecret/群 openid，
/// 不存任何原神登录凭证。
/// 向后兼容：老配置没有 WebhookUrl 字段也能正常反序列化（默认空）。
/// </summary>
public sealed class QqNotifySettings
{
    /// <summary>是否启用「跑完通知」。</summary>
    public bool Enabled { get; set; }
    public bool ShowAccountNotes { get; set; }

    /// <summary>在 q.qq.com 创建机器人后拿到的 AppID。</summary>
    public string AppId { get; set; } = "";

    /// <summary>机器人 AppSecret（应用密钥）。</summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>目标群 openid（注意：不是 QQ 群号，需在管理端绑定后获得）。</summary>
    public string GroupOpenId { get; set; } = "";

    /// <summary>OpenAPI 域名，默认官方正式环境（api.bot.qq.com 与 api.sgroup.qq.com 等价）。</summary>
    public string BaseUrl { get; set; } = "https://api.bot.qq.com";

    /// <summary>换取 access_token 的地址。</summary>
    public string TokenUrl { get; set; } = "https://bots.qq.com/app/getAppAccessToken";

    /// <summary>
    /// 预留：Webhook 推送地址（未来 WinUI3「连接 QQ 机器人」页面可能提供备用通道）。
    /// 当前未使用，默认空；非空时必须是 http(s) 地址。
    /// </summary>
    public string WebhookUrl { get; set; } = "";

    /// <summary>按场景细分的独立通知开关；旧版配置缺省时全部为 true。</summary>
    public QqNotifyCategorySettings Categories { get; set; } = new();

    /// <summary>总开关 + 分类开关双重判定：总开关关闭时所有分类均返回 false。</summary>
    public bool IsCategoryEnabled(QqNotifyCategory category) =>
        Enabled && (Categories ?? new QqNotifyCategorySettings()).IsEnabled(category);

    /// <summary>配置是否完整可用（未填齐则跳过通知，绝不报错）。</summary>
    public bool IsConfigured =>
        Enabled &&
        !string.IsNullOrWhiteSpace(AppId) &&
        !string.IsNullOrWhiteSpace(ClientSecret) &&
        !string.IsNullOrWhiteSpace(GroupOpenId);

    /// <summary>
    /// 校验配置字段：AppId/ClientSecret/GroupOpenId 必须填齐；
    /// GroupOpenId 若是纯数字则提示「像是群号，不是 openid」（发出去也会报 11255）。
    /// </summary>
    public (bool Ok, string? Error) Validate()
    {
        if (string.IsNullOrWhiteSpace(AppId))
            return (false, "缺少 AppId（在 q.qq.com 创建机器人后获得）");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            return (false, "缺少 ClientSecret（机器人应用密钥 AppSecret）");
        if (string.IsNullOrWhiteSpace(GroupOpenId))
            return (false, "缺少 GroupOpenId（目标群 openid，需在管理端绑定群后获得，不是 QQ 群号）");

        var g = GroupOpenId.Trim();
        if (g.Length >= 5 && g.All(char.IsDigit))
            return (false, $"GroupOpenId「{g}」全是数字，像是 QQ 群号，不是 openid（openid 需在管理端绑定群后获得）");

        if (!string.IsNullOrWhiteSpace(WebhookUrl) &&
            !(WebhookUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
              WebhookUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            return (false, "WebhookUrl 必须以 http:// 或 https:// 开头（当前未启用，可留空）");
        }

        return (true, null);
    }

    public QqNotifySettings Clone() => new()
    {
        Enabled = Enabled,
        ShowAccountNotes = ShowAccountNotes,
        AppId = AppId,
        ClientSecret = ClientSecret,
        GroupOpenId = GroupOpenId,
        BaseUrl = BaseUrl,
        TokenUrl = TokenUrl,
        WebhookUrl = WebhookUrl,
        Categories = (Categories ?? new QqNotifyCategorySettings()).Clone(),
    };
}

/// <summary>
/// 跑完自动化后向 QQ 群推送一条结果通知（QQ 官方开放平台机器人 OpenAPI v2）。
/// 只发结果统计（成功/失败/跳过 + 各账号结果），绝不包含任何凭证内容。
/// 所有失败都被吞掉并通过 <c>onLog</c> 留痕，绝不影响自动化主流程。
/// </summary>
public static class QqNotifyService
{
    private static readonly HttpClient DefaultHttp = new(new HttpClientHandler{AllowAutoRedirect=false}) { Timeout = TimeSpan.FromSeconds(20) };
    public static bool Direct {get;set;}
    private static HttpClient Http=> Direct?QqDelivery.Direct:DefaultHttp;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    // access_token 缓存：官方有效期 7200 秒，这里提前 5 分钟刷新，避免边界失效。
    private static string? _cachedToken;
    private static DateTime _tokenExpiryUtc = DateTime.MinValue;
    private static string? _cachedTokenKey;
    private static readonly object _lock = new();

    /// <summary>
    /// 发送一条纯文本通知到群。未配置或发送失败都静默（只回调 onLog），
    /// 并把「是否成功 + 人读说明」返回给调用方（可写日志/界面），现有调用点直接 await 即可。
    /// </summary>
    private static bool IsPreSendException(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is QqDelivery.QqPreSendException)
                return true;
            if (cur is HttpRequestException
                {
                    HttpRequestError: HttpRequestError.NameResolutionError
                        or HttpRequestError.ConnectionError
                        or HttpRequestError.SecureConnectionError
                        or HttpRequestError.ProxyTunnelError
                })
                return true;
        }
        return false;
    }

    /// <summary>
    /// 统一发送拦截网关：总开关 → 分类开关 → 基础配置完整性。
    /// 被关闭时返回中文跳过日志，调用方静默跳过，绝不写入失败补发队列。
    /// 「测试连接」(<see cref="TestConnectionAsync"/>) 不经此网关拦截。
    /// </summary>
    public static (bool Allowed, string? SkipMessage) EvaluateGate(QqNotifySettings? cfg, QqNotifyCategory category)
    {
        var label = QqNotifyCategoryInfo.DisplayName(category);
        if (cfg is null || !cfg.Enabled)
            return (false, $"[QQ] 通知总开关已关闭，跳过推送（分类：{label}）");

        if (!cfg.IsCategoryEnabled(category))
            return (false, $"[QQ] 分类「{label}」({category}) 已关闭，跳过推送");

        if (!cfg.IsConfigured)
            return (false, $"[QQ] 配置不完整（需填齐 AppId/ClientSecret/GroupOpenId），跳过推送（分类：{label}）");

        return (true, null);
    }

    /// <summary>带分类网关校验的推送入口：分类关闭或总开关关闭时直接静默返回并记录日志。</summary>
    public static Task<(bool Ok, string Message)> SendAsync(
        QqNotifySettings? cfg, QqNotifyCategory category, string text, Action<string>? onLog = null)
    {
        var (allowed, skipMessage) = EvaluateGate(cfg, category);
        if (!allowed)
        {
            var msg = skipMessage ?? "[QQ] 通知已跳过";
            onLog?.Invoke(msg);
            return Task.FromResult((false, msg));
        }
        return SendAsync(cfg, text, onLog);
    }

    public static async Task<(bool Ok, string Message)> SendAsync(QqNotifySettings? cfg, string text, Action<string>? onLog = null)
    {
        if (cfg is null || !cfg.IsConfigured)
        {
            var msg = "QQ 通知未启用或配置不完整（需 Enabled=true 且填齐 AppId/ClientSecret/GroupOpenId），跳过";
            onLog?.Invoke(msg);
            return (false, msg);
        }

        var postingMessage = false;
        try
        {
            var (token, tokenCode, tokenMsg) = await GetAccessTokenDetailedAsync(cfg, onLog);
            if (string.IsNullOrWhiteSpace(token))
            {
                var fail = $"[未发送] QQ 通知发送失败：{ExplainError(tokenCode, 0, tokenMsg)}";
                onLog?.Invoke(fail);
                return (false, fail);
            }

            postingMessage = true;
            var (ok, message, _) = await PostMessageAsync(cfg, token!, text);
            onLog?.Invoke(ok ? "QQ 通知已发送到群" : message);
            return (ok, ok ? "QQ 通知已发送到群" : message);
        }
        catch (Exception ex)
        {
            var preSend = !postingMessage || IsPreSendException(ex);
            var msg = (preSend ? "[未发送] " : "[结果未知] ") + $"QQ 网络异常：{ex.GetType().Name}";
            onLog?.Invoke(msg);
            return (false, msg);
        }
    }

    /// <summary>
    /// 连接测试（WinUI3「连接 QQ 机器人」页面用）：校验配置 → 换 token → 发一条测试消息。
    /// 返回 (是否成功, 人读说明, 官方错误码)。官方常见错误码会翻成中文人话：
    /// 100016 AppSecret 无效、11255/40011028 openid 不匹配或填了群号、11244 群不存在、
    /// 22009 消息被限流、304xxx/400 系列参数问题；未知码原样带出 HTTP 状态 + 响应体前 300 字。
    /// </summary>
    public static async Task<(bool Ok, string Message, int? ErrCode)> TestConnectionAsync(QqNotifySettings? cfg, Action<string>? onLog = null)
    {
        if (cfg is null)
            return (false, "未配置 QQ 机器人（app-settings.json 的 QqNotify 段为空）", null);

        var (valid, error) = cfg.Validate();
        if (!valid)
            return (false, error ?? "配置不完整", null);

        try
        {
            // 1) 换 token（强制刷新，真实校验 AppId/Secret）
            var (token, tokenCode, tokenMsg) = await GetAccessTokenDetailedAsync(cfg, onLog, forceRefresh: true);
            if (string.IsNullOrWhiteSpace(token))
            {
                var msg = $"获取 access_token 失败：{ExplainError(tokenCode, 0, tokenMsg)}";
                onLog?.Invoke("QQ 连接测试：" + msg);
                return (false, msg, tokenCode);
            }

            // 2) 发一条测试消息到目标群
            var (ok, message, code) = await PostMessageAsync(cfg, token!, "【双游账号助手】QQ 机器人连接测试成功");
            onLog?.Invoke(ok ? "QQ 连接测试：已向目标群发送测试消息" : "QQ 连接测试：" + message);
            return (ok, ok ? "连接测试成功：已向目标群发送测试消息" : message, code);
        }
        catch (Exception ex)
        {
            var msg = $"连接测试异常：{ex.Message}";
            onLog?.Invoke("QQ 连接测试：" + msg);
            return (false, msg, null);
        }
    }

    /// <summary>POST /v2/groups/{group_openid}/messages，返回 (成功, 人读说明, 官方错误码)。</summary>
    private static async Task<(bool Ok, string Message, int? ErrCode)> PostMessageAsync(
        QqNotifySettings cfg, string token, string text)
    {
        var url = (cfg.BaseUrl ?? "https://api.bot.qq.com").TrimEnd('/') +
                  $"/v2/groups/{Uri.EscapeDataString(cfg.GroupOpenId)}/messages";
        var body = JsonSerializer.Serialize(new { msg_type = 0, content = text });

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("Authorization", "QQBot " + token);
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req);
        var respText = await resp.Content.ReadAsStringAsync();

        if (resp.IsSuccessStatusCode && !TryGetBusinessError(respText, out _))
        {
            return (true, "QQ 通知已发送到群", null);
        }

        TryGetBusinessError(respText, out var errCode);
        return (false, (errCode==22009 || (int)resp.StatusCode==429?"[未发送] ":"")+$"QQ 通知发送失败：{ExplainError(errCode, (int)resp.StatusCode, respText)}", errCode);
    }

    /// <summary>官方失败时 HTTP 可能仍是 200，业务错误只在响应体 err_code / code 里。</summary>
    private static bool TryGetBusinessError(string respText, out int? code)
    {
        code = null;
        try
        {
            using var doc = JsonDocument.Parse(respText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var key in new[] { "err_code", "code" })
            {
                if (doc.RootElement.TryGetProperty(key, out var v))
                {
                    int? c = v.ValueKind switch
                    {
                        JsonValueKind.Number => v.TryGetInt32(out var n) ? n : null,
                        JsonValueKind.String when int.TryParse(v.GetString(), out var s) => s,
                        _ => null,
                    };
                    if (c is not null && c != 0)
                    {
                        code = c;
                        return true;
                    }
                }
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>
    /// 把官方错误码翻成中文人话；未知码原样带出 HTTP 状态 + 响应体前 300 字。
    /// 公开给界面（WinUI3「连接 QQ 机器人」页面）复用同一套翻译。
    /// </summary>
    public static string ExplainError(int? code, int httpStatus, string? body)
    {
        var detail = code switch
        {
            100016 => "AppSecret 无效（可能已被重置，请到 q.qq.com 重新获取）",
            11255 or 40011028 => "群 openid 与 AppId 不匹配，或填了 QQ 群号（应填管理端绑定群后获得的 openid）",
            11244 => "群不存在或机器人不在该群中",
            22009 => "消息被限流，请稍后再试",
            >= 30400 and <= 30499 => $"参数问题（code={code}）",
            >= 400 and <= 499 => $"参数问题（code={code}）",
            _ => null,
        };
        if (detail is not null) return detail;

        // 未知码 / 拿不到 code：原样带出 HTTP 状态 + 响应体前 300 字
        var tail = httpStatus > 0
            ? $"HTTP {httpStatus}：{Truncate(body ?? "", 300)}"
            : Truncate(body ?? "", 300);
        return code is null ? tail : $"未知错误 code={code}，{tail}";
    }

    private static async Task<(string? Token, int? Code, string Message)> GetAccessTokenDetailedAsync(
        QqNotifySettings cfg, Action<string>? onLog, bool forceRefresh = false)
    {
        var key = cfg.AppId + "|" + cfg.ClientSecret;
        if (!forceRefresh)
        {
            lock (_lock)
            {
                if (_cachedTokenKey == key && !string.IsNullOrWhiteSpace(_cachedToken) && DateTime.UtcNow < _tokenExpiryUtc)
                    return (_cachedToken, null, "");
            }
        }

        try
        {
            var url = string.IsNullOrWhiteSpace(cfg.TokenUrl) ? "https://bots.qq.com/app/getAppAccessToken" : cfg.TokenUrl;
            var body = JsonSerializer.Serialize(new { appId = cfg.AppId, clientSecret = cfg.ClientSecret });

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req);
            var respText = await resp.Content.ReadAsStringAsync();

            using var doc = JsonDocument.Parse(respText);
            var root = doc.RootElement;

            if (root.TryGetProperty("access_token", out var tok) && tok.ValueKind == JsonValueKind.String)
            {
                var token = tok.GetString();
                // 官方 expires_in 有时是数字 7200、有时是字符串 "7200"，
                // 直接 TryGetInt32 遇到字符串会抛 InvalidOperationException。
                var expiresIn = 7200;
                if (root.TryGetProperty("expires_in", out var exp))
                {
                    if (exp.ValueKind == JsonValueKind.Number) expiresIn = exp.TryGetInt32(out var s) ? s : 7200;
                    else if (exp.ValueKind == JsonValueKind.String && int.TryParse(exp.GetString(), out var s2)) expiresIn = s2;
                }
                if (!string.IsNullOrWhiteSpace(token))
                {
                    lock (_lock)
                    {
                        _cachedTokenKey = key;
                        _cachedToken = token;
                        _tokenExpiryUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 300));
                    }
                    return (token, null, "");
                }
            }

            var code = -1;
            if (root.TryGetProperty("code", out var c))
            {
                if (c.ValueKind == JsonValueKind.Number) code = c.TryGetInt32(out var ci) ? ci : -1;
                else if (c.ValueKind == JsonValueKind.String && int.TryParse(c.GetString(), out var cs)) code = cs;
            }
            var msg = root.TryGetProperty("message", out var m) ? m.GetString() : "";
            onLog?.Invoke($"QQ 获取 access_token 失败：code={code} message={Truncate(msg ?? "", 200)}");
            return (null, code <= 0 ? null : code, msg ?? "");
        }
        catch (Exception ex)
        {
            onLog?.Invoke($"QQ 获取 access_token 异常：{ex.Message}");
            return (null, null, ex.Message);
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}
