using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace GenshinMulti.App.Services;

/// <summary>
/// 设置页的纯逻辑辅助：敏感字段掩码、QQ 状态胶囊计算、错误排查建议、程序内自测证据。
/// 独立成文件便于测试；**绝不**返回/落盘任何 Secret 明文（掩码后才有输出）。
/// </summary>
public static class SettingsUiHelpers
{
    // ── 掩码 ───────────────────────────────────────────────────────────

    /// <summary>AppId / 群 OpenId 掩码：前 4 + *** + 后 3（例 1020***001、ABCD***123）。</summary>
    public static string MaskId(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "（空）";
        var t = s.Trim();
        if (t.Length <= 6) return t[..Math.Min(2, t.Length)] + "***";
        return $"{t[..4]}***{t[^3..]}";
    }

    /// <summary>Secret 掩码：只露前 4（例 3SrH****）。绝不出全文。</summary>
    public static string MaskSecret(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "（空）";
        var t = s.Trim();
        return t.Length <= 4 ? "****" : $"{t[..4]}****";
    }

    /// <summary>是否填了值 + 长度（证据用）。</summary>
    public static string HasLen(string? s)
        => string.IsNullOrWhiteSpace(s) ? "未填写" : $"有值（长度 {s.Trim().Length}）";

    // ── QQ 状态胶囊 ────────────────────────────────────────────────────

    /// <summary>
    /// 状态胶囊 (文本, 资源键)：已连接（绿）/ 未启用（灰）/ 配置不完整（黄）/ 未配置（灰）。
    /// 阶段D：Secret 可能只在安全存储（DPAPI）里、字段为空——<paramref name="secretStored"/>=true
    /// 时同样按「已填」处理，绝不误显示「未配置」（QqNotifySettings.IsConfigured 仍只认字段非空，
    /// 发送/测试前都会 SecretStore.Resolve 补全，语义不变）。
    /// </summary>
    public static (string Text, string BrushKey) ComputeQqStatus(QqNotifySettings s, bool secretStored = false)
    {
        bool secretPresent = !string.IsNullOrWhiteSpace(s.ClientSecret) || secretStored;
        bool anyField = !string.IsNullOrWhiteSpace(s.AppId)
                        || secretPresent
                        || !string.IsNullOrWhiteSpace(s.GroupOpenId);

        if (!anyField)
            return ("未配置", "TextTertiaryBrush");

        // 与 IsConfigured 同口径，仅把 Secret「字段或安全存储任一有值」都算已填
        bool configured = !string.IsNullOrWhiteSpace(s.AppId)
                          && secretPresent
                          && !string.IsNullOrWhiteSpace(s.GroupOpenId);

        if (s.Enabled && configured)
            return ("已连接", "SuccessBrush");

        if (s.Enabled)
            return ("配置不完整", "WarnBrush");

        return ("未启用", "TextTertiaryBrush");
    }

    // ── 排查建议（历史踩坑结晶） ────────────────────────────────────────

    /// <summary>按错误码 / 关键字给中文排查建议。</summary>
    public static string Troubleshoot(int? errCode, string? message)
    {
        var m = message ?? "";
        var sb = new StringBuilder();

        if (errCode == 100016 || m.Contains("AppSecret", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("· 报 100016 / AppSecret 无效：管理端点「查看」可能会**重置** Secret，旧 Secret 立刻失效。");
            sb.AppendLine("  到 q.qq.com → 应用管理重新获取 Secret，粘贴后点「测试连接」验证。");
        }
        if (errCode is 11255 or 40011028 || m.Contains("群号", StringComparison.Ordinal) || m.Contains("openid", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("· 群 OpenId ≠ QQ 群号：填群号会报「11255 / 40011028 请求的资源不存在」。");
            sb.AppendLine("  OpenId 是平台内部 ID（32 位十六进制，形如 ABCD***123），且与 AppID 绑定、不同机器人不可混用。");
            sb.AppendLine("  OpenId 没有查询接口，推荐用 MiyoQian 等工具的「绑定群聊」功能获取，不要自己监听 WebSocket。");
        }
        if (errCode == 11244)
        {
            sb.AppendLine("· 报 11244：群不存在或机器人不在该群。确认机器人已加入目标群；");
            sb.AppendLine("  个人主体机器人只能加白名单群，加任意群需企业认证。");
        }
        if (errCode == 22009)
        {
            sb.AppendLine("· 报 22009：消息被限流，稍等几分钟再试。");
        }
        if (sb.Length == 0)
        {
            sb.AppendLine("· 先确认 AppId / AppSecret / 群 OpenId 三项都填对（AppSecret 不带空格）。");
            sb.AppendLine("· 接口域名两个都可（api.bot.qq.com 与 api.sgroup.qq.com 等价），换一个再试。");
            sb.AppendLine("· 仍失败时把上面的中文提示发给维护者，附时间点即可（不要发 Secret 明文）。");
        }
        return sb.ToString().TrimEnd();
    }

    // ── 程序内自测（--selftest-settings 触发，产出 evidence-settings.txt） ──

    private static int _selfTestStarted;

    /// <summary>
    /// 进程级一次性闸门：设置页与 QQ 机器人页都可能被 --selftest-settings 命中（阶段C 拆页后），
    /// 谁先加载谁生成证据，只生成一次。
    /// </summary>
    public static bool TryBeginSelfTest()
        => System.Threading.Interlocked.Exchange(ref _selfTestStarted, 1) == 0;

    /// <summary>
    /// 在真实页面加载链路上做三件事并把证据写进 &lt;工程根&gt;\ui-winui3\evidence-settings.txt：
    /// ① 读真实 AppId/GroupOpenId/Secret（只出掩码）；② Validate() 对「群号」输入返回中文提示；
    /// ③ 保存一次回写后核对 app-settings.json 的 QqNotify 段字段完整（只出字段名与长度）。
    /// 本方法会在后台线程调用（内部有 ScheduleService.GetStatus 的 PowerShell 查询）。
    /// </summary>
    public static string WriteSelfTestEvidence(string projectRoot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 设置页程序内自测证据（evidence-settings.txt）===");
        sb.AppendLine($"时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}   PID={Environment.ProcessId}   触发: --selftest-settings");
        sb.AppendLine("说明: 本文件由 GenshinMulti.App 设置页真实加载链路生成；任何 Secret 明文绝不写入。");
        sb.AppendLine();

        // [1] 读真实配置（页面 OnNavigatedTo 同一条 Load 路径）
        var settings = AppSettingsService.Load(projectRoot, out var loadErr);
        var q = settings.QqNotify;
        // 阶段D：Secret 可能只在安全存储里（json 无明文）——掩码/长度按「实际生效值」出
        var storedSecret = SecretStore.LoadQqSecret(projectRoot);
        var effectiveSecret = string.IsNullOrWhiteSpace(q.ClientSecret) ? storedSecret : q.ClientSecret;
        sb.AppendLine("[1] 读取真实配置（AppSettingsService.Load → 页面真实填充路径）");
        sb.AppendLine($"    AppId       = {MaskId(q.AppId)}  {HasLen(q.AppId)}");
        sb.AppendLine($"    GroupOpenId = {MaskId(q.GroupOpenId)}  {HasLen(q.GroupOpenId)}");
        sb.AppendLine($"    ClientSecret= {MaskSecret(effectiveSecret)}  {HasLen(effectiveSecret)}（明文绝不打印/绝不落盘本文件）");
        sb.AppendLine($"    SecretStore = {(storedSecret is null ? "无密钥（文件不存在/不可解）" : "有密钥（DPAPI CurrentUser 加密存储）")}" +
                      $"  json 明文残留={(!string.IsNullOrWhiteSpace(q.ClientSecret) ? "有（待迁移）" : "无")}");
        sb.AppendLine($"    Enabled={q.Enabled}  IsConfigured={q.IsConfigured}  BaseUrl={q.BaseUrl}  TokenUrl={q.TokenUrl}");
        sb.AppendLine($"    Load 警告: {loadErr ?? "无"}");
        sb.AppendLine();

        // [2] Validate() 对「填了群号」的输入返回中文提示
        var draft = q.Clone();
        draft.GroupOpenId = "12345678"; // 模拟误填 QQ 群号
        var (valid, error) = draft.Validate();
        sb.AppendLine("[2] Validate() 对「填了群号」的输入返回中文提示");
        sb.AppendLine("    输入 GroupOpenId=12345678（模拟 QQ 群号，非真实数据）");
        sb.AppendLine($"    Validate() -> Ok={valid}");
        sb.AppendLine($"    中文提示: {error ?? "（无）"}");
        sb.AppendLine();

        // [3] 保存一次回写后核对 QqNotify 段字段完整（字段名 + 长度，不打印 Secret）
        sb.AppendLine("[3] 保存一次后 app-settings.json 的 QqNotify 段字段完整（只列字段名与长度）");
        try
        {
            AppSettingsService.Save(projectRoot, settings); // 值原样回写（页面「保存」同一入口）
            var json = File.ReadAllText(AppSettingsService.SettingsPath(projectRoot));
            using var doc = JsonDocument.Parse(json);
            var qq = doc.RootElement.GetProperty("QqNotify");
            sb.AppendLine("    AppSettingsService.Save 回写成功（值未改动）→ QqNotify 字段：");
            foreach (var p in qq.EnumerateObject())
            {
                sb.AppendLine(p.Value.ValueKind switch
                {
                    JsonValueKind.String => $"      {p.Name}: len={p.Value.GetString()?.Length ?? 0}",
                    JsonValueKind.Number => $"      {p.Name}: {p.Value}",
                    _ => $"      {p.Name}: {p.Value}",
                });
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"    保存/复核失败: {ex.Message}");
        }
        sb.AppendLine();

        // [4] 定时任务状态（ScheduleService.GetStatus，后台线程）
        sb.AppendLine("[4] 定时任务状态（ScheduleService.GetStatus，后台线程执行）");
        try
        {
            var st = ScheduleService.GetStatus();
            sb.AppendLine($"    Registered={st.Registered}  State={st.State}  NextRun={st.NextRunTime:yyyy-MM-dd HH:mm}  RunLevel={st.RunLevel}");
            sb.AppendLine($"    Action={st.ActionExecute} {st.ActionArguments}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"    查询失败: {ex.Message}");
        }
        sb.AppendLine();

        // [5] 登录间隔两层配置
        sb.AppendLine("[5] 登录间隔（LoginHistoryService + accounts.json policy）");
        try
        {
            var hist = LoginHistoryService.Load(projectRoot, out var histErr);
            sb.AppendLine($"    同账号最小登录间隔 MinIntervalHours={hist.MinIntervalHours}  登录记录条数={hist.LastLogin.Count}  Load 警告: {histErr ?? "无"}");
            var svc = new AccountService();
            var cfg = svc.LoadConfig(projectRoot);
            sb.AppendLine($"    账号之间随机间隔 GapMinutesMin={cfg.Policy.GapMinutesMin}  GapMinutesMax={cfg.Policy.GapMinutesMax}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"    读取失败: {ex.Message}");
        }
        sb.AppendLine();

        // [6] 自查：本文件不含任何 Secret 明文（字段值与安全存储值都查）
        var secret = (effectiveSecret ?? "").Trim();
        var leak = !string.IsNullOrEmpty(secret) && sb.ToString().Contains(secret, StringComparison.Ordinal);
        sb.AppendLine($"[6] 自查：本证据文件不含 Secret 明文 = {!leak}");

        var outPath = Path.Combine(projectRoot, "ui-winui3", "evidence-settings.txt");
        var dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return outPath;
    }
}
