using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GenshinMulti;

/// <summary>
/// 单账号一轮编排：恢复凭证 → 启动游戏 → 自动登录 → 二次确认 UID → 等待稳定 →
/// 跳过 BGI → 优雅退出 → 续期。全部 PowerShell 调用走 PsEngine，且放在 Task.Run 里。
/// 日志双写：IProgress&lt;LogEvent&gt;（UI） + StreamWriter（logs\gui-*.log）。
/// </summary>
public sealed class Orchestrator
{
    private readonly PsEngine _ps = PsEngine.Instance;
    private readonly string _projectRoot;
    private readonly StreamWriter _fileLog;
    private readonly object _logLock = new();
    private static int _logSequence;
    private bool _logClosed;

    public Orchestrator(string projectRoot)
    {
        _projectRoot = projectRoot;
        var logDir = Path.Combine(projectRoot, "logs");
        Directory.CreateDirectory(logDir);
        // 文件名带 PID：同一秒内多个实例/进程不会互相覆盖同一个日志文件。
        var sequence = Interlocked.Increment(ref _logSequence);
        var path = Path.Combine(logDir,
            $"gui-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}-{sequence}.log");
        _fileLog = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
        FileLogPath = path;
    }

    public string FileLogPath { get; }

    /// <summary>
    /// 解析某个账号实际使用的 BetterGI 副本与一条龙名：账号级非空则优先，否则用全局。
    /// </summary>
    public static (string Root, string OneDragon) ResolveBetterGi(AccountConfig acct, AppConfig cfg)
    {
        var root = cfg.Bettergi.Root ?? "";
        var oneDragon = cfg.Bettergi.OneDragon ?? "";

        if (acct.Bettergi is { } b)
        {
            if (!string.IsNullOrWhiteSpace(b.Root)) root = b.Root;
            if (!string.IsNullOrWhiteSpace(b.OneDragon)) oneDragon = b.OneDragon;
        }

        return (root, oneDragon);
    }

    /// <summary>
    /// 跑一个账号的完整一轮。
    /// </summary>
    /// <param name="skipBetterGi">
    /// 是否跳过第 6 步的 BetterGI 日常。第 2 步（本步）固定传 true；
    /// 第 3 步接 BGI 时传 false，Orchestrator 会在第 6 步调 BetterGI startOneDragon。
    /// </param>
    public async Task<RunReport> RunAccountAsync(
        AccountConfig acct,
        AppConfig cfg,
        IProgress<LogEvent> progress,
        CancellationToken ct,
        bool skipBetterGi = true,
        bool forceLoginInterval = false,
        string loginSource = "gui",
        bool switchOnly = false, DateTimeOffset? retryLogin=null,
        int? bgiTimeoutMinutes = null)
    {
        var report = new RunReport
        {
            AccountId = acct.Id,
            Uid = acct.Uid,
        };
        var sw = Stopwatch.StartNew();
        var credDir = Path.Combine(_projectRoot, "out", "creds");
        var uid = acct.Uid;
        var snap = acct.Snapshot;

        void Stage(string name) => report.Stages[name] = Math.Round(sw.Elapsed.TotalSeconds, 1);
        void Log(string level, string msg) => Emit(progress, level, msg, acct.Id);

        if (GenshinPath.Error(cfg.Game) is string pathError)
            return Finish(report,"failed",pathError,sw,progress,acct.Id);
        if (RailIsOpen()) return Finish(report,"failed","星铁正在运行，停止原神任务",sw,progress,acct.Id);
        Log("STEP", $"══════ 账号 {acct.Id} (UID {uid}) 开始 ══════");

        // ── 0) 登录间隔硬约束（必须在恢复凭证之前，不足就不碰注册表） ──
        var loginHist = LoginHistoryService.Load(_projectRoot, out var loginHistoryError);
        if (loginHistoryError is not null)
        {
            Log("WARN", loginHistoryError + "；同账号登录间隔可能无法准确判断，请检查该文件");
        }
        var loginChk = LoginHistoryService.Check(loginHist, acct.Id, DateTimeOffset.Now);
        if (!forceLoginInterval && !loginChk.Ok && (loginHistoryError!=null || !DayRun.OwnsLogin(retryLogin,loginChk.LastAt)))
        {
            Log("WARN", $"账号 {acct.Id} {loginChk.Message} —— 跳过（不恢复凭证、不启动游戏）");
            return Finish(report, "skipped", $"登录间隔不足：{loginChk.Message}", sw, progress, acct.Id);
        }
        if (forceLoginInterval)
        {
            Log("WARN", $"已指定 --force-login-interval，跳过 同账号登录间隔检查（账号 {acct.Id}）");
        }

        // ── 0) 前置：快照存在 + 未过期 ──────────────────────────────
        var snapshots = await Task.Run(() => new AccountService().LoadSnapshots(_projectRoot), ct);
        if (!snapshots.TryGetValue(snap, out var snapInfo))
        {
            return Finish(report, "skipped", $"快照 '{snap}' 不存在", sw, progress, acct.Id);
        }

        var expireHours = cfg.Policy.CredentialExpireHours;
        var warnHours = cfg.Policy.CredentialWarnHours;
        if (snapInfo.AgeHours > expireHours)
        {
            Log("FAIL", $"快照已 {snapInfo.AgeHours:F1}h，超过 {expireHours}h（已过期），直接失败");
            return Finish(report, "failed", $"凭证已过期 {snapInfo.AgeHours:F1}h > {expireHours}h",
                sw, progress, acct.Id);
        }
        if (snapInfo.AgeHours > warnHours)
        {
            Log("WARN", $"快照已 {snapInfo.AgeHours:F1}h，接近过期（>{warnHours}h），建议尽快续期");
        }

        // ── 1) 恢复凭证 ─────────────────────────────────────────────
        // 恢复前记录目标账号 USD 数据块指纹（只读）；恢复后还会采集全账号 USD 与 UidInfo.txt 基线。
        string? usdBefore = null;
        try { usdBefore = await Task.Run(() => InvokeUsdFingerprint(uid, ct), ct); }
        catch (OperationCanceledException) { throw; }
        catch { usdBefore = null; }

        Log("STEP", $"恢复凭证快照 {snap}");
        try
        {
            ct.ThrowIfCancellationRequested();
            // 凭证恢复是短耗时原子注册表写入：调用前响应取消，写入过程不中途 PowerShell.Stop() 防半写串号。
            var restore = await Task.Run(() => InvokeRestore(snap, credDir), ct);
            report.RestoreWritten = restore.Written;
            report.RestoreChanged = restore.Changed;
            Log("OK", $"恢复完成 written={restore.Written} changed={restore.Changed} " +
                     $"unchanged={restore.Unchanged} skipped={restore.SkippedCount}");
            Stage("restore");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log("FAIL", $"恢复失败：{ex.Message}");
            return Finish(report, "failed", $"恢复失败：{ex.Message}", sw, progress, acct.Id);
        }

        // 恢复后、启动游戏前采集多维只读身份基线（UidInfo.txt 启动前 mtime + 全部 USD_<uid>_* 指纹，
        // 涵盖 Restore 刚补建的 USD 块以及其余账号的 USD 块），不依赖预写的 __LastUid___。
        var liveUidBaseline = LiveUidProbe.CaptureBaseline();

        // ── 2) 启动游戏 ─────────────────────────────────────────────
        Log("STEP", switchOnly ? "启动游戏（仅切换账号）" : "启动游戏");
        try
        {
            if (RailIsOpen()) return Finish(report,"failed","星铁正在运行，不启动原神",sw,progress,acct.Id);
            await LaunchGameAsync(cfg, progress, ct);
            Stage("launch");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log("FAIL", $"启动失败：{ex.Message}");
            await TryGracefulExitAsync(progress, ct);
            return Finish(report, "failed", $"启动失败：{ex.Message}", sw, progress, acct.Id);
        }

        if (switchOnly)
        {
            // 只完成凭证切换与启动，游戏保持运行，后续完全交给用户。
            // 不调用 Start-GenshinAutoEnter、不启动 BGI、不记录登录历史、不退出、不续期。
            Log("OK", "目标账号凭证已恢复，游戏已启动；请手动完成登录。");
            Log("INFO", "仅切换账号模式：不自动登录、不启动 BetterGI、不关闭游戏、不续期。");
            report.BgiResultText = "未启动（仅切换账号）";
            Stage("switch_only");
            return Finish(report, "success", null, sw, progress, acct.Id);
        }

        // ── 3) 自动登录（阻塞，1-5 分钟） ───────────────────────────
        Log("STEP", $"自动完成登录页（目标 UID {uid}）");
        using var tracked=ObserveGame();
        string ExitInfo(){
            try{
                if(tracked==null)return "未取得游戏进程，退出原因未知";
                if(!tracked.HasExited)return "游戏进程仍在运行";
                return $"游戏提前退出 · PID {tracked.Id} · 退出码 {tracked.ExitCode} (0x{tracked.ExitCode:X8})，原因待核实";
            }catch{return "无法读取游戏退出码";}
        }
        var bgiAvailable=!skipBetterGi && acct.RunBetterGi && File.Exists(Path.Combine(ResolveBetterGi(acct,cfg).Root,"BetterGI.exe"));
        var nativeLimit=bgiAvailable?150:300;
        // 原生像素识别卡在 Loading 时，BGI 已有能接管开门/进入世界的流程。
        // 给冷启动留出 30 秒，仍停在 Loading 就提前松开原生等待，避免白白耗到 150 秒。
        var loadingHandoffSeconds=bgiAvailable?30:0;
        Log("INFO",$"原生登录上限 {nativeLimit} 秒");
        if(loadingHandoffSeconds>0) Log("INFO",$"连续 Loading 达 {loadingHandoffSeconds} 秒将提前交由 BGI 接管");
        AutoEnterResult? enter = null;
        try
        {
            enter = await Task.Run(() => InvokeAutoEnter(uid, progress, acct.Id, nativeLimit, loadingHandoffSeconds, ct), ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var reason=$"自动进入异常 · {ExitInfo()} · PowerShell {ex.GetType().Name} 0x{ex.HResult:X8} · {ex.Message}";
            Log("FAIL",reason);
            await TryGracefulExitAsync(progress, ct);
            return Finish(report, "failed",reason, sw, progress, acct.Id);
        }

        // 记录「BetterGI 是否已在接管登录时启动」及其日志起始偏移，供第 6 步复用，
        // 避免 BGI 单实例下二次 startOneDragon 导致任务重启/状态混乱。
        var bgiAlreadyRunning = false;
        DateTime? bgiLogStartDate = null;
        long bgiLogStartOffset = -1;

        report.Clicks = enter.Clicks;
        report.FinalStage = enter.Stage;
        report.FinalUid = enter.FinalUid;

        if (!enter.Success)
        {
            // rumi 2026-12-10：失败路径保留自动登录轨迹（此前 Trace 直接丢弃，失败无从排查）。
            // 日志只记 stage/click/elapsed 与 UID 是否可读，不落完整 UID（轨迹行已脱敏）。
            var earlyHandoff = enter.EarlyHandoff;
            Log(earlyHandoff ? "WARN" : "INFO",
                (earlyHandoff ? "原生登录提前收尾：" : "自动登录失败详情：") + $"Stage={enter.Stage} Clicks={enter.Clicks} " +
                $"Elapsed={enter.ElapsedSeconds}s UID可读={(!string.IsNullOrEmpty(enter.FinalUid) ? "是" : "否")}");
            if (enter.Trace is { Count: > 0 })
            {
                foreach (var line in enter.Trace)
                    Log(earlyHandoff ? "WARN" : "INFO", "自动登录轨迹：" + RedactUidForLog(line));
            }

            // LoginForm（像素判定）是最常见的失败形态，单独给出可操作提示
            bool loginFormStage = string.Equals(enter.Stage, "LoginForm", StringComparison.OrdinalIgnoreCase);
            // rumi 2026-12-10 第 3 项：UID 明确不符 = 已到 InWorld、FinalUid 非空且 != 目标 uid。
            // 判据只看 Stage+FinalUid（LoginIdentity 纯逻辑），不用 Message 中文文案做判据；
            // FinalUid 为空是「UID 未知」，不算明确错号，接管与否维持既有语义。
            bool identityMismatch = LoginIdentity.IsExplicitUidMismatch(enter.Stage, enter.FinalUid, uid);
            if (identityMismatch)
            {
                Log("FAIL", $"登录身份校验失败：进入世界后 UID 与目标不符（期望 {uid}，实际 {enter.FinalUid}）");
                Log("WARN", "UID 明确不符：禁止 BetterGI 接管（避免把日常跑到错误账号上），直接失败收尾并退出游戏");
            }
            else if (loginFormStage)
            {
                // rumi 2026-12-10：文案不再断言「凭证已失效」。LoginForm 是像素判定（未 OCR），
                // 旧文案的「提示：登录状态失效」是硬编码而非读屏结果，会把排查方向带偏。
                Log("FAIL", "════ 识别为账号密码登录页（需截图确认）════");
                Log("FAIL", "像素判定停在「账号密码登录页」（未OCR；可能为识别误判或登录态失效）");
                Log("WARN", "请人工查看 logs\\login-diagnostics 中的调试图像：若确为登录页 → 1) 手动登录该账号 " +
                           "2) 正常退出（保存登录记录）3) 在界面点「捕获凭证」重新捕获；" +
                           "若画面不是登录页 → 属识别误判，请保留该截图反馈修正判据。");
            }
            else if (!earlyHandoff)
            {
                Log("FAIL", $"自动进入未成功 —— {enter.Message}");
            }

            // rumi 2026-11-30 新增：凭证失效时 BGI 也进不去，直接走原有失败路径。
            // 其它原因（超时卡在开门界面 / 画面识别失灵）且本轮要跑 BGI 时，
            // 让 BetterGI 接管登录——它有「自动开门」触发器，自己能把游戏点到世界里。
            // rumi 2026-12-10 第 3 项追加：UID 明确不符（identityMismatch）同样禁止接管，
            // 直接失败收尾，防止把日常跑到错误账号上；UID 未知（FinalUid 空）不算错号，
            // 是否接管维持既有语义。
            if(tracked?.HasExited==true){
                var reason=ExitInfo();Log("FAIL",reason);
                return Finish(report,"failed",reason,sw,progress,acct.Id);
            }
            bool bgiTakeover = !skipBetterGi && !loginFormStage && !identityMismatch && acct.RunBetterGi;
            if (bgiTakeover)
            {
                Log("STEP",(earlyHandoff ? "连续 Loading 无进展，提前改由 BetterGI 接管登录，等待游戏进入世界…" : "改由 BetterGI 接管登录（它自带自动开门），等待游戏进入世界…"));
                var (takeover, takeoverLogDate, takeoverLogOffset, takeoverStartedBgi) =
                    await WaitForInWorldViaBetterGiAsync(cfg, acct, progress, ct);
                if (takeover)
                {
                    // 接管时 BGI 已启动一条龙：记录状态、日志起始日期与偏移，第 6 步不再二次启动。
                    bgiAlreadyRunning = true;
                    bgiLogStartDate = takeoverLogDate;
                    bgiLogStartOffset = takeoverLogOffset;
                    Log("OK", "BetterGI 已把游戏带入世界，继续后续流程");
                    Stage("bgi_takeover");
                    enter = new AutoEnterResult
                    {
                        Success = true, Stage = "InWorld", FinalUid = enter.FinalUid,
                        Clicks = enter.Clicks, ElapsedSeconds = enter.ElapsedSeconds, Message = "BetterGI 接管成功",
                    };
                }
                else
                {
                    Log("FAIL", "BetterGI 接管后仍未进入世界，按登录失败处理");
                    // rumi 2026-12-10 第 7 项：接管失败清理——只清「本轮接管启动」的 BetterGI
                    // （takeoverStartedBgi：启动前已有用户自己的 BGI 时绝不擅关；credExpired /
                    // identityMismatch 等不启动 BGI 的分支根本不进本分支）。先关 BGI 再关游戏，
                    // 与 EmergencyStopAsync 同序，避免 BGI 自动触发器干扰游戏退出（Alt+F4 要前台）。
                    // 清理失败只记 WARN、保留原失败原因，不抛异常覆盖主失败；EnsureBetterGiExitedAsync
                    // 保持既有优雅语义（等 30s → CloseMainWindow → 等 30s → WARN，绝不 Kill）。
                    // 成功接管路径不清理（第 6 步复用同一 BGI）；取消路径由上层取消收尾统一清理，
                    // 不会走到这里（WaitForInWorldViaBetterGiAsync 内取消一律抛 OperationCanceledException）。
                    if (takeoverStartedBgi)
                    {
                        try
                        {
                            await EnsureBetterGiExitedAsync(progress);
                        }
                        catch (Exception ex)
                        {
                            Log("WARN", $"接管失败后清理 BetterGI 异常（保留原失败原因）：{ex.Message}");
                        }
                    }
                    await TryGracefulExitAsync(progress, ct);
                    return Finish(report, "failed", $"自动进入未成功：{enter.Message}", sw, progress, acct.Id);
                }
            }
            else
            {
                await TryGracefulExitAsync(progress, ct);
                // rumi 2026-12-10 第 3 项：UID 明确不符时失败原因直写「UID 不符」，
                // 不依赖 PS Message 文案；其余原因沿用原 Message。
                string failReason = identityMismatch
                    ? $"登录 UID 与目标不符：期望 {uid}，实际 {enter.FinalUid}"
                    : $"自动进入未成功：{enter.Message}";
                return Finish(report, "failed", failReason, sw, progress, acct.Id);
            }
        }
        Log("OK", $"自动进入成功（阶段={enter.Stage} 点击={enter.Clicks} 次 耗时={enter.ElapsedSeconds}s）");
        Stage("login");

        // ── 3b) 进世界实时 UID 核验闭环（全路径无条件执行：含 BGI 接管与 usdBefore == null） ──
        // 注册表 __LastUid___ 在第 1 步已被预写为目标值，不能单独证明实际登录身份；
        // 综合 UidInfo.txt（游戏独立写入）、全部 USD_<uid>_* 指纹变化、以及 Get-GenshinLiveUid 实时核验。
        var liveEval = await VerifyInWorldIdentityAsync(
            uid, liveUidBaseline, bgiAlreadyRunning, progress, ct, acct.Id);
        if (!string.IsNullOrEmpty(liveEval.ObservedUid))
        {
            report.FinalUid = liveEval.ObservedUid;
        }
        if (liveEval.Verdict == LiveUidProbe.Verdict.Mismatch || liveEval.Verdict == LiveUidProbe.Verdict.Unknown)
        {
            var reason = liveEval.Verdict == LiveUidProbe.Verdict.Mismatch
                ? $"进入世界后实时 UID 核验不符：{liveEval.Detail}"
                : $"进入世界后无法确认实时 UID：{liveEval.Detail}";
            Log("FAIL", reason);
            if (bgiAlreadyRunning)
            {
                await AbortBetterGiImmediatelyAsync(progress, "防串号急停");
            }
            await TryGracefulExitAsync(progress, ct);
            return Finish(report, "failed", reason, sw, progress, acct.Id);
        }

        var liveIndependentVerified = liveEval.Verdict == LiveUidProbe.Verdict.IndependentVerified;
        if (liveIndependentVerified)
        {
            Log("OK", $"进世界实时身份核验通过：{liveEval.Detail}" +
                      (string.IsNullOrEmpty(usdBefore) ? "（目标原无 USD 块，已通过独立信号闭环核验）" : ""));
        }
        else
        {
            Log("WARN", $"{liveEval.Detail}；将在后续监控与退出后继续实时复核 UID");
        }

        // 登录成功 → 立刻记录登录历史（16h 间隔硬约束的数据来源）
        try
        {
            var stamp=DateTimeOffset.Now;
            LoginHistoryService.RecordLogin(_projectRoot, acct.Id, stamp, loginSource);
            report.LoggedInAt=stamp;
            Log("INFO", $"已记录登录历史（source={loginSource}）");
        }
        catch (Exception ex)
        {
            Log("WARN", $"记录登录历史失败：{ex.Message}");
        }

        // ── 5) 等待稳定（BGI 接管路径零盲等；普通路径可取消且避免 60~90s 冗余空等） ──
        if (bgiAlreadyRunning)
        {
            Log("INFO", "BetterGI 已在接管运行中，跳过落盘盲等，立即进入 BGI 状态监控与日志轮询");
        }
        else
        {
            try
            {
                liveIndependentVerified = await WaitSettleAsync(
                    uid, liveUidBaseline, liveIndependentVerified, skipBetterGi, progress, ct, acct.Id);
            }
            catch (LiveIdentityMismatchException ex)
            {
                if (!string.IsNullOrEmpty(ex.ObservedUid)) report.FinalUid = ex.ObservedUid;
                Log("FAIL", ex.Message);
                await TryGracefulExitAsync(progress, ct);
                return Finish(report, "failed", ex.Message, sw, progress, acct.Id);
            }
        }
        Stage("settle");

        // ── 6) BetterGI 日常（第 2 步跳过；第 3 步实现） ────────────
        string? bgiPartialReason = null;
        if (skipBetterGi)
        {
            Log("INFO", "跳过 BetterGI 日常（skip-bgi 语义保持不变）");
            report.BgiResultText = "跳过";
            Stage("bgi_skip");
        }
        else
        {
            // 第 3 步：调 BetterGI 跑「一条龙」。
            Log("STEP", "启动 BetterGI 一条龙");
            BgiResult bgi;
            try
            {
                bgi = await RunBetterGiAsync(
                    cfg, acct, progress, ct,
                    alreadyRunning: bgiAlreadyRunning,
                    logStartOffset: bgiLogStartOffset,
                    logStartDate: bgiLogStartDate,
                    timeoutMinutesOverride: bgiTimeoutMinutes,
                    liveUidBaseline: liveUidBaseline,
                    liveIndependentVerified: liveIndependentVerified);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (LiveIdentityMismatchException ex)
            {
                if (!string.IsNullOrEmpty(ex.ObservedUid)) report.FinalUid = ex.ObservedUid;
                Log("FAIL", ex.Message);
                await AbortBetterGiImmediatelyAsync(progress, "运行期防串号急停");
                await TryGracefulExitAsync(progress, ct);
                return Finish(report, "failed", ex.Message, sw, progress, acct.Id);
            }
            catch (Exception ex)
            {
                Log("FAIL", $"BetterGI 运行异常：{ex.Message}");
                bgi = new BgiResult { Started = false, Failure = ex.Message };
            }

            report.BgiResult = bgi;

            // 每日奖励判定（只在 BGI 真正跑了并扫过本次运行增量日志时才有结果）。
            report.DailyReward = bgi.DailyReward;
            report.DailyRewardText = DailyRewardResult.Describe(bgi.DailyReward);
            if (bgi.DailyReward is { } dr)
            {
                Log("BGI", $"每日奖励检测：{dr.Text}" +
                          (string.IsNullOrEmpty(dr.RawMessage) ? "" : $"（BGI 日志：{dr.RawMessage}）"));
            }

            if (!bgi.Started)
            {
                // BGI 启动失败（exe 不存在 / 进程没起来）：标 partial，继续第 7–8 步退出+续期。
                report.BgiResultText = "失败：" + (bgi.Failure ?? "未知");
                Log("WARN", $"BetterGI 启动失败：{bgi.Failure}，切号已成功，继续退出+续期");
                bgiPartialReason = $"BetterGI 启动失败：{bgi.Failure}";
                Stage("bgi_fail");
            }
            else if (bgi.TimedOut)
            {
                report.BgiResultText = "超时";
                Log("WARN", $"BetterGI 超时（{bgi.Minutes:F1} 分钟），不在此关游戏，交给第 7 步优雅退出");
                bgiPartialReason = $"BetterGI 超时（{bgi.Minutes:F1} 分钟）";
                Stage("bgi_timeout");
            }
            else
            {
                report.BgiResultText = bgi.SawFinishedLine
                    ? $"成功 {bgi.Minutes:F1}min"
                    : $"完成 {bgi.Minutes:F1}min（未见结束行）";
                Stage("bgi_done");
            }
        }

        // ── 7) 优雅退出游戏 ─────────────────────────────────────────
        if(tracked?.HasExited==true){
            var info=ExitInfo();Log("WARN","在助手发出关闭请求前已退出 · "+info);
            if(bgiPartialReason!=null)bgiPartialReason=info+" · "+bgiPartialReason;
            report.ExitDiagnostic=info;
        }
        Log("STEP", "确保游戏完全退出");
        var exited = await GracefulExitAsync(progress, ct);
        Stage("exit");

        if (!exited)
        {
            Log("FAIL", "游戏未能退出，跳过续期");
            return Finish(report, "failed", "游戏未能退出，跳过续期", sw, progress, acct.Id);
        }

        // ── 7b) 等 BetterGI 进程退出（收工后 BGI 可能还活着） ───────
        if (!skipBetterGi)
        {
            await WaitBetterGiExitAsync(progress, ct);
        }

        // ── 8) 续期：退出后的 UID 才由游戏回写；不匹配时绝不覆盖旧快照 ──
        Log("INFO", "退出后等待 12 秒");
        await Task.Delay(TimeSpan.FromSeconds(12), ct);

        var observedUid = await WaitForExitUidAsync(uid, progress, ct);
        if (observedUid != uid)
        {
            Log("FAIL", $"续期已取消：期望 UID {uid}，退出后实际为 {observedUid ?? "未知"}。" +
                        "未覆盖原快照；请人工核对该账号登录状态后重新捕获凭证。");
            return Finish(report, "partial",
                $"续期 UID 不一致：期望 {uid} 实际 {observedUid ?? "未知"}（原快照已保留）",
                sw, progress, acct.Id);
        }

        Log("STEP", $"续期快照 {snap}");
        try
        {
            ct.ThrowIfCancellationRequested();
            // 快照续期是短耗时原子加密写盘：调用前响应取消，写入过程不中途中断，避免破坏快照。
            var renew = await Task.Run(() => InvokeRenew(snap, credDir, uid), ct);
            var renewUid = renew.Uid ?? "";
            if (renewUid == uid)
            {
                report.Renewed = true;
                Log("OK", $"续期成功（UID={renewUid} 值数={renew.ValueCount}）");
            }
            else
            {
                Log("FAIL", $"续期快照 UID={renewUid} 与目标 {uid} 不一致！");
                return Finish(report, "partial", $"续期 UID 不一致：期望 {uid} 实际 {renewUid}",
                    sw, progress, acct.Id);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log("FAIL", $"续期失败：{ex.Message}");
            return Finish(report, "partial", $"续期失败：{ex.Message}", sw, progress, acct.Id);
        }
        Stage("renew");

        // ── 9) 结果 ─────────────────────────────────────────────────
        if (bgiPartialReason is not null)
        {
            return Finish(report, "partial", bgiPartialReason, sw, progress, acct.Id);
        }
        return Finish(report, "success", null, sw, progress, acct.Id);
    }

    private RunReport Finish(RunReport report, string result, string? failureReason,
        Stopwatch sw, IProgress<LogEvent> progress, string accountId)
    {
        // ── 每日奖励判定叠加（核心规则，2026-12-09，纯函数在 DailyRewardRules.Combine） ──
        // 只有本轮跑了 BGI 且做过日志判定（report.DailyReward != null）才生效：
        //   Error/NotClaimed/Skipped → 一律 failed（原因合并，既有原因保留）；
        //   Unknown → partial（既有 failed 结果不降级，只补原因）；
        //   Completed → 不改变既有结果（BGI 正常结束时即 success）。
        // skipBetterGi / BGI 启动失败 / 仅切换账号时 DailyReward 为 null，保持原逻辑。
        (result, failureReason) = DailyRewardRules.Combine(result, failureReason, report.DailyReward);

        report.Result = result;
        report.FailureReason = failureReason;
        report.ElapsedSec = Math.Round(sw.Elapsed.TotalSeconds, 1);

        var level = result == "success" ? "OK" : (result == "partial" ? "WARN" : "FAIL");
        Emit(progress, level,
            $"══════ 账号 {accountId} 结束：{result}（总耗时 {report.ElapsedSec}s）══════", accountId);
        return report;
    }

    private void Emit(IProgress<LogEvent> progress, string level, string message, string? accountId)
    {
        var evt = new LogEvent(level, message, accountId);
        progress.Report(evt);

        lock (_logLock)
        {
            // 日志已释放（例如上层 finally 先关、后台还有残留 Emit）时直接跳过，不抛 ObjectDisposedException。
            if (_logClosed) return;
            _fileLog.WriteLine($"[{evt.Time:HH:mm:ss}] [{level}] {message}");
        }
    }

    /// <summary>
    /// 释放日志文件。幂等：重复调用无副作用（第二次直接返回），且与 Emit 的写入同一把锁。
    /// Dispose 异常不吞掉，交给调用方（finally 中的释放失败可被外层发现）。
    /// </summary>
    public void DisposeLog()
    {
        lock (_logLock)
        {
            if (_logClosed) return;
            _logClosed = true;
            _fileLog.Dispose();
        }
    }

    /// <summary>
    /// 供 DailyRunner 等上层复用同一条日志管道（UI + 同一个日志文件）。
    /// </summary>
    public void Log(IProgress<LogEvent> progress, string level, string message, string? accountId = null)
        => Emit(progress, level, message, accountId);

    /// <summary>
    /// 兜底：确保游戏已退出（只在取消/异常路径由上层调用）。
    /// 仍然走 CloseMainWindow → Alt+F4 的优雅退出，绝不 Kill。
    /// </summary>
    public async Task<bool> EnsureGameExitedAsync(IProgress<LogEvent> progress)
    {
        try
        {
            return await GracefulExitAsync(progress, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Emit(progress, "WARN", $"兜底退出游戏异常：{ex.Message}", null);
            return false;
        }
    }

    /// <summary>
    /// 取消路径专用：确保 BetterGI 进程退出。逻辑同 WaitBetterGiExitAsync
    /// （等 30s → CloseMainWindow → 等 30s → WARN），用 CancellationToken.None，绝不 Kill。
    /// </summary>
    public async Task EnsureBetterGiExitedAsync(IProgress<LogEvent> progress)
    {
        try
        {
            await WaitBetterGiExitAsync(progress, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Emit(progress, "WARN", $"兜底退出 BetterGI 异常：{ex.Message}", null);
        }
    }

    /// <summary>
    /// 救命开关（--emergency-stop）：先关 BetterGI（CloseMainWindow），再关游戏（优雅退出），绝不 Kill。
    /// 两者都未运行时立即返回并记「无需停止」。
    /// </summary>
    public async Task EmergencyStopAsync(IProgress<LogEvent> progress)
    {
        var bgiProcs = Process.GetProcessesByName("BetterGI");
        var gameProcs = Process.GetProcessesByName("YuanShen");
        var bgiCount = bgiProcs.Length;
        var gameCount = gameProcs.Length;
        foreach (var p in gameProcs) p.Dispose();

        if (bgiCount == 0 && gameCount == 0)
        {
            Emit(progress, "OK", "无需停止：BetterGI 与原神均未在运行", null);
            return;
        }

        // 1) 先关 BetterGI
        if (bgiCount > 0)
        {
            Emit(progress, "STEP", $"紧急停止：先关 BetterGI（{bgiCount} 个进程，CloseMainWindow，不 Kill）", null);
            foreach (var p in bgiProcs)
            {
                try { p.CloseMainWindow(); } catch { /* 忽略 */ }
                finally { p.Dispose(); }
            }
            if (await WaitGoneAsync("BetterGI", TimeSpan.FromSeconds(30), CancellationToken.None))
                Emit(progress, "OK", "BetterGI 已退出", null);
            else
                Emit(progress, "WARN", "BetterGI 仍在运行（不 Kill），继续关游戏", null);
        }

        // 2) 再关游戏（优雅退出）
        if (gameCount > 0)
        {
            Emit(progress, "STEP", $"紧急停止：关游戏（{gameCount} 个进程，优雅退出，不 Kill）", null);
            var exited = await GracefulExitAsync(progress, CancellationToken.None);
            if (exited)
                Emit(progress, "OK", "游戏已退出", null);
            else
                Emit(progress, "WARN", "游戏仍未退出（不 Kill，请手动处理）", null);
        }
    }

    // ── PowerShell 封装 ──────────────────────────────────────────────

    private sealed class RestoreResult
    {
        public int Written { get; set; }
        public int Changed { get; set; }
        public int Unchanged { get; set; }
        public int SkippedCount { get; set; }
    }

    private RestoreResult InvokeRestore(string snap, string credDir)
    {
        var esc = EscapePsString(snap);
        var dir = EscapePsString(credDir);
        var script =
            "$r = Restore-GenshinCredSnapshot -Name '" + esc + "' -OutDir '" + dir + "'; " +
            "'{0}|{1}|{2}|{3}' -f [int]$r.Written, [int]$r.Changed, [int]$r.Unchanged, [int]$r.SkippedCount";

        var raw = _ps.Invoke<string>(script);
        var parts = raw.Split('|');
        int P(int i) => parts.Length > i && int.TryParse(parts[i], out var v) ? v : 0;
        return new RestoreResult
        {
            Written = P(0),
            Changed = P(1),
            Unchanged = P(2),
            SkippedCount = P(3),
        };
    }

    private sealed class AutoEnterResult
    {
        public bool Success { get; set; }
        public string? FinalUid { get; set; }
        public string? Stage { get; set; }
        public int Clicks { get; set; }
        public double ElapsedSeconds { get; set; }
        public string? Message { get; set; }
        public bool EarlyHandoff { get; set; }
        public List<string>? Trace { get; set; }
    }

    private static Process? ObserveGame()
    {
        try{
            var list=Process.GetProcessesByName("YuanShen");
            if(list.Length==1){
                try{_=list[0].Handle;return list[0];}catch{}
            }
            foreach(var proc in list)proc.Dispose();
        }catch{}
        return null;
    }

    private AutoEnterResult InvokeAutoEnter(
        string uid, IProgress<LogEvent> progress, string accountId, int limit, int loadingHandoffSeconds = 0, CancellationToken ct = default)
    {
        var uidEsc = EscapePsString(uid);
        // 阻塞调用（1-5 分钟）：用 InvokeScriptObject 流式执行，传入 ct 支持随时中断。
        // Start-GenshinAutoEnter 内部会 Assert-Elevated、自动识别页面并点击。
        // 结果用 ConvertTo-Json -Compress 单行输出，C# 反序列化。
        var script =
            "$r = Start-GenshinAutoEnter -TargetUid '" + uidEsc + "' -TimeoutSeconds " + limit + " -IntervalSeconds 5 -LoadingHandoffSeconds " + loadingHandoffSeconds + "; " +
            "$r | ConvertTo-Json -Depth 3 -Compress";

        return _ps.InvokeScriptObject<AutoEnterResult>(script,
            onOutput: line =>
            {
                // 只有脚本里显式 Write-Host/Write-Output 的行会到这里；
                // ConvertTo-Json 的单行结果也会经过这里，但我们在结束后才解析。
                // 为避免把巨大的 JSON 当日志，这里不逐行转发；只保留最终解析。
            },
            onError: err => Emit(progress, "WARN", $"PS 错误流：{err}", accountId),
            ct: ct);
    }

    /// <summary>
    /// 自动登录轨迹行脱敏：uid=xxxx → uid=可用 / uid=空。
    /// 日志只保留「UID 是否可读」，不落完整 UID（隐私最小化；轨迹原文仍在 PS 结果对象里）。
    /// </summary>
    private static string RedactUidForLog(string line)
    {
        return System.Text.RegularExpressions.Regex.Replace(
            line ?? "", @"uid=(\S*)",
            m => "uid=" + (m.Groups[1].Value.Length > 0 ? "可用" : "空"));
    }

    private sealed class RenewResult
    {
        public string? Uid { get; set; }
        public int ValueCount { get; set; }
    }

    private RenewResult InvokeRenew(string snap, string credDir, string expectedUid)
    {
        var esc = EscapePsString(snap);
        var dir = EscapePsString(credDir);
        var expected = EscapePsString(expectedUid);
        var script =
            "$r = New-GenshinCredSnapshot -Name '" + esc + "' -Scope Identity -OutDir '" + dir + "'" +
            " -ExpectedUid '" + expected + "' -Force; " +
            "'{0}|{1}' -f [string]$r.Uid, [int]$r.ValueCount";

        var raw = _ps.Invoke<string>(script);
        var parts = raw.Split('|');
        return new RenewResult
        {
            Uid = parts.Length > 0 ? parts[0] : null,
            ValueCount = parts.Length > 1 && int.TryParse(parts[1], out var v) ? v : 0,
        };
    }

    private async Task<string?> WaitForExitUidAsync(
        string expectedUid, IProgress<LogEvent> progress, CancellationToken ct)
    {
        string? lastUid = null;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                lastUid = await Task.Run(() => _ps.Invoke<string>("Get-GenshinLiveUid", ct), ct);
                if (lastUid == expectedUid) return lastUid;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log(progress, "WARN", $"读取退出后 UID 失败：{ex.Message}");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
        return lastUid;
    }

    /// <summary>取目标 UID 的 USD 数据块指纹（只读）。读不到返回 null。</summary>
    private string? InvokeUsdFingerprint(string uid, CancellationToken ct = default)
    {
        var script =
            "$r = Get-GenshinUsdFingerprint -Uid '" + EscapePsString(uid) + "'; " +
            "if ($null -eq $r) { 'none' } else { [string]$r }";
        var raw = _ps.Invoke<string>(script, ct);
        return string.IsNullOrEmpty(raw) || raw == "none" ? null : raw;
    }

    // ── 游戏启动 / 退出 ──────────────────────────────────────────────

    private static bool IsProcessRunning(string name)
    {
        var running = Process.GetProcessesByName(name);
        foreach (var p in running) p.Dispose();
        return running.Length != 0;
    }

    private static bool RailIsOpen() => IsProcessRunning("StarRail");

    private async Task LaunchGameAsync(AppConfig cfg, IProgress<LogEvent> progress, CancellationToken ct)
    {
        GenshinPath.Require(cfg.Game);
        var exe = cfg.Game.Exe;
        var workDir = cfg.Game.WorkDir;

        var appSettings = AppSettingsService.Load(_projectRoot, out var settingsError);
        if (settingsError is not null)
        {
            Emit(progress, "WARN", $"读取 app-settings.json 失败，将按默认无参数启动原神：{settingsError}", null);
        }

        var parsedArgs = settingsError is null
            ? GenshinLaunchArgs.ParseOrThrow(appSettings.GenshinLaunchArgs)
            : Array.Empty<string>();

        if (parsedArgs.Length > 0)
        {
            Emit(progress, "INFO", $"启动原神附加参数：{GenshinLaunchArgs.FormatForLog(parsedArgs)}", null);
        }
        else
        {
            Emit(progress, "INFO", "启动原神：未配置自定义启动参数（按默认方式启动）", null);
        }

        await Task.Run(() =>
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = string.IsNullOrWhiteSpace(workDir)
                    ? (Path.GetDirectoryName(exe) ?? "")
                    : workDir,
                UseShellExecute = true,
            };
            foreach (var arg in parsedArgs)
                psi.ArgumentList.Add(arg);

            using var launched = Process.Start(psi);
        }, ct);

        // 等 YuanShen 进程出现（120s）
        using var proc = await WaitProcessAsync("YuanShen", TimeSpan.FromSeconds(120), ct);
        if (proc is null)
            throw new InvalidOperationException("启动后 120 秒内未检测到 YuanShen 进程");

        // 等窗口句柄非零（180s）
        var deadline = DateTime.UtcNow.AddSeconds(180);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                proc.Refresh();
                if (proc.MainWindowHandle != IntPtr.Zero)
                {
                    Emit(progress, "OK", $"游戏进程 PID={proc.Id}，窗口已就绪", null);
                    return;
                }
            }
            catch
            {
                // 进程可能刚退出，继续等。
            }
            await Task.Delay(2000, ct);
        }
        throw new InvalidOperationException("启动后 180 秒内窗口句柄仍为 0");
    }

    private async Task<Process?> WaitProcessAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var procs = Process.GetProcessesByName(name);
            if (procs.Length > 0)
            {
                for (var i = 1; i < procs.Length; i++) procs[i].Dispose();
                return procs[0];
            }
            await Task.Delay(2000, ct);
        }
        return null;
    }

    /// <summary>优雅退出游戏（CloseMainWindow → Alt+F4 兜底），绝不用 Kill。</summary>
    private async Task<bool> GracefulExitAsync(IProgress<LogEvent> progress, CancellationToken ct)
    {
        var procs = Process.GetProcessesByName("YuanShen");
        if (procs.Length == 0)
        {
            Emit(progress, "OK", "游戏已不在运行，退出来源未确认", null);
            return true;
        }

        // 1) CloseMainWindow
        foreach (var p in procs)
        {
            try { p.CloseMainWindow(); } catch { /* 忽略 */ }
            finally { p.Dispose(); }
        }
        if (await WaitGoneAsync("YuanShen", TimeSpan.FromSeconds(30), ct))
        {
            Emit(progress, "OK", "CloseMainWindow 后游戏已退出", null);
            return true;
        }

        // 2) 切前台 + Alt+F4（SendInput 需要前台）
        Emit(progress, "WARN", "CloseMainWindow 未退出，改用 Alt+F4 兜底", null);
        try
        {
            await Task.Run(() => _ps.Invoke<string>(
                "Set-GenshinForeground -MaxAttempts 6 -DelayMs 400 | Out-Null; 'done'", ct), ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Emit(progress, "WARN", $"切前台失败（继续尝试 Alt+F4）：{ex.Message}", null);
        }

        // 2026-12-09：SendKeys.SendWait("%{F4}") 需要 System.Windows.Forms（会拉 WindowsDesktop 框架），
        // 改为 NativeInput（SendInput P/Invoke）直发 Alt+F4，行为等价、core 零 UI 框架依赖。
        try
        {
            if (!NativeInput.SendAltF4())
                Emit(progress, "WARN", "SendAltF4 未完整送达（SendInput 返回失败），继续等待游戏退出", null);
        }
        catch (Exception ex)
        {
            Emit(progress, "WARN", $"SendAltF4 异常：{ex.Message}", null);
        }

        if (await WaitGoneAsync("YuanShen", TimeSpan.FromSeconds(180), ct))
        {
            Emit(progress, "OK", "Alt+F4 后游戏已退出", null);
            return true;
        }

        Emit(progress, "FAIL", "游戏仍未能退出（不 Kill，交由上层处理）", null);
        return false;
    }

    // ── 进世界实时 UID 核验 / 落盘等待 / BGI 急停 ─────────────────────

    private sealed class LiveIdentityMismatchException : Exception
    {
        public string? ObservedUid { get; }
        public LiveIdentityMismatchException(string message, string? observedUid) : base(message)
            => ObservedUid = observedUid;
    }

    private int ResolveBgiTimeoutMinutes(AccountConfig acct, int? overrideMinutes)
    {
        if (overrideMinutes is int m && m > 0)
            return Math.Clamp(m, 1, 360);

        try
        {
            var auto = Automation.Load(_projectRoot);
            var key = "G:" + (string.IsNullOrEmpty(acct.Uid) ? acct.Id : acct.Uid);
            return Math.Clamp(auto.MinutesFor(key), 1, 360);
        }
        catch
        {
            return 90;
        }
    }

    private async Task<LiveUidProbe.Evaluation> VerifyInWorldIdentityAsync(
        string targetUid,
        LiveUidProbe.Baseline baseline,
        bool bgiAlreadyRunning,
        IProgress<LogEvent> progress,
        CancellationToken ct,
        string accountId)
    {
        // BGI 已在运行时缩短首次核验窗口（最多 5s）以防错号消耗树脂；普通路径最多 10s。
        // 一旦命中独立确认（UidInfo.txt / 目标 USD 变更）或显式不符，立刻返回（0s 额外等待）。
        var maxWaitSec = bgiAlreadyRunning ? 5 : 10;
        var deadline = DateTime.UtcNow.AddSeconds(maxWaitSec);
        LiveUidProbe.Evaluation lastEval;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            string? regUid = null;
            try
            {
                regUid = await Task.Run(() => _ps.Invoke<string>("Get-GenshinLiveUid", ct), ct);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                regUid = LiveUidProbe.TryReadRegistryLiveUid();
            }

            lastEval = LiveUidProbe.ProbeOnce(baseline, targetUid, regUid);
            if (lastEval.Verdict == LiveUidProbe.Verdict.Mismatch
                || lastEval.Verdict == LiveUidProbe.Verdict.IndependentVerified)
            {
                return lastEval;
            }

            if (DateTime.UtcNow >= deadline || !IsProcessRunning("YuanShen"))
            {
                return lastEval;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private async Task<bool> WaitSettleAsync(
        string targetUid,
        LiveUidProbe.Baseline baseline,
        bool independentVerified,
        bool skipBetterGi,
        IProgress<LogEvent> progress,
        CancellationToken ct,
        string accountId)
    {
        // 普通 BGI 路径：BGI 自身还会持续运行数分钟，无需 60~90s 盲等；已独立确认仅缓冲 8s，否则最多等 15s。
        // 仅切号续期（skipBetterGi=true）：紧接着立即退出并续期，保留 25s 可取消稳定窗口。
        var minSec = skipBetterGi ? 25 : 8;
        var maxSec = skipBetterGi ? 25 : (independentVerified ? 8 : 15);
        Emit(progress, "INFO",
            skipBetterGi
                ? $"等待 {maxSec} 秒让凭证/数据落盘稳定（可取消）"
                : $"等待 {minSec}{(maxSec > minSec ? $"~{maxSec}" : "")} 秒让凭证/数据落盘稳定（可取消）",
            accountId);

        var start = DateTime.UtcNow;
        var deadline = start.AddSeconds(maxSec);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsProcessRunning("YuanShen"))
            {
                Emit(progress, "WARN", "落盘等待期间检测到游戏已退出，提前结束等待", accountId);
                break;
            }

            if (!independentVerified)
            {
                var eval = LiveUidProbe.ProbeOnce(baseline, targetUid);
                if (eval.Verdict == LiveUidProbe.Verdict.Mismatch)
                {
                    throw new LiveIdentityMismatchException(
                        $"等待稳定期间检测到实时 UID 不符：{eval.Detail}", eval.ObservedUid);
                }
                if (eval.Verdict == LiveUidProbe.Verdict.IndependentVerified)
                {
                    independentVerified = true;
                    Emit(progress, "OK", $"等待稳定期间独立确认实时身份：{eval.Detail}", accountId);
                }
            }

            var elapsedSec = (DateTime.UtcNow - start).TotalSeconds;
            if (!skipBetterGi && independentVerified && elapsedSec >= minSec)
                break;

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            var step = remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2);
            await Task.Delay(step, ct);
        }

        return independentVerified;
    }

    /// <summary>
    /// 防串号紧急中止 BetterGI：0 秒预等立即 CloseMainWindow，等待最多 10 秒；
    /// 若仍存活则强制结束 BetterGI，杜绝在错误账号上继续操作或消耗树脂。
    /// </summary>
    private async Task AbortBetterGiImmediatelyAsync(IProgress<LogEvent> progress, string reason)
    {
        var procs = Process.GetProcessesByName("BetterGI");
        if (procs.Length == 0) return;

        Emit(progress, "WARN", $"{reason}：立即请求关闭 BetterGI（{procs.Length} 个进程）", null);
        foreach (var p in procs)
        {
            try { p.CloseMainWindow(); } catch { /* 忽略 */ }
            finally { p.Dispose(); }
        }

        if (await WaitGoneAsync("BetterGI", TimeSpan.FromSeconds(10), CancellationToken.None))
        {
            Emit(progress, "OK", $"{reason}：BetterGI 已退出", null);
            return;
        }

        var remaining = Process.GetProcessesByName("BetterGI");
        foreach (var p in remaining)
        {
            try
            {
                Emit(progress, "WARN", $"{reason}：BetterGI 10 秒未退出，强制终止 PID={p.Id}", null);
                p.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                Emit(progress, "WARN", $"{reason}：强制终止 BetterGI 失败（PID={p.Id}）：{ex.Message}", null);
            }
            finally
            {
                p.Dispose();
            }
        }
        await WaitGoneAsync("BetterGI", TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    // ── BetterGI 一条龙（第 6 步） ───────────────────────────────────

    /// <summary>
    /// 登录引擎失败时的兜底：拉起 BetterGI（startOneDragon），等它把游戏带进世界。
    /// 判定「已进入世界」：BGI 日志出现任何任务开始执行的行（「开始执行」/「任务启动」，
    /// BGI 只有在能操作游戏时才会开始执行），或我们自己的画面识别返回 InWorld。
    /// 最多等 4 分钟；超时返回 false。成功后不停止 BGI，由第 6 步 RunBetterGiAsync 接续。
    /// 日志用增量游标读取，基准为启动前的文件字节长度（含当天日志原本不存在的情形）。
    /// </summary>
    // 说明：async 方法不允许 out 参数（CS1988），故改为元组返回 (成功, 日志起始偏移, 本轮是否启动了 BGI)，
    // 由调用方解构出偏移与启动标记，语义与 out 一致。
    private async Task<(bool Success, DateTime LogStartDate, long LogStartOffset, bool StartedByThisCall)> WaitForInWorldViaBetterGiAsync(
        AppConfig cfg, AccountConfig acct, IProgress<LogEvent> progress, CancellationToken ct)
    {
        var logStartDate = DateTime.Today;
        long logStartOffset = -1;
        var (root, oneDragon) = ResolveBetterGi(acct, cfg);
        var exe = Path.Combine(root ?? "", "BetterGI.exe");
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(exe))
        {
            Emit(progress, "WARN", $"无法由 BetterGI 接管：BetterGI.exe 不存在：{exe}", null);
            return (false, logStartDate, logStartOffset, false);
        }

        var t0 = DateTime.Now;
        logStartDate = t0.Date;
        var logDir = Path.Combine(root, "log");
        var logPath = BgiLogPath(logDir, logStartDate);
        var startOffset = File.Exists(logPath) ? new FileInfo(logPath).Length : 0L;
        logStartOffset = startOffset;
        var cursor = new LogCursor { CurrentDate = logStartDate, ByteOffset = startOffset };

        // rumi 2026-12-10 第 7 项：启动前的单实例判断——BetterGI 是单实例应用，
        // 原本就有 BetterGI 在跑时 Start-Process 只会触发既有实例执行「一条龙」，
        // 那是用户自己的 BGI，接管失败也绝不擅关；只有「本轮实际尝试启动且启动前
        // 没有任何 BetterGI 进程」才算本函数启动的实例（StartedByThisCall），失败收尾才清理。
        var bgiWasRunningBefore = IsProcessRunning("BetterGI");
        bool StartedByThisCall(bool startAttempted) =>
            BgiTakeoverCleanup.ShouldCleanupAfterFailedTakeover(startAttempted, bgiWasRunningBefore);

        Emit(progress, "STEP", $"启动 BetterGI「{oneDragon}」接管登录", null);
        try
        {
            await Task.Run(() =>
            {
                var script =
                    "Start-Process -FilePath '" + EscapePsString(exe) + "'" +
                    " -ArgumentList @('startOneDragon', '" + EscapePsString(oneDragon ?? "") + "')" +
                    " -WorkingDirectory '" + EscapePsString(root ?? "") + "'" +
                    " | Out-Null; 'started'";
                _ps.Invoke<string>(script, ct);
            }, ct);
        }
        catch (OperationCanceledException)
        {
            // 取消优先（第 5 项语义不变）：取消一律抛给上层取消路径收尾（它已有 BGI/游戏清理），
            // 绝不按「接管失败」返回再走失败清理，避免取消路径重复清理。
            throw;
        }
        catch (Exception ex)
        {
            Emit(progress, "WARN", $"启动 BetterGI 异常：{ex.Message}", null);
            return (false, logStartDate, logStartOffset, StartedByThisCall(startAttempted: true));
        }

        // 启动已实际尝试（无论 Start-Process 是否真的拉起进程）：失败收尾按本判定清理。
        var startedByThisCall = StartedByThisCall(startAttempted: true);

        var deadline = DateTime.Now.AddMinutes(4);
        var lastProgressMinute = 0;
        while (DateTime.Now < deadline)
        {
            ct.ThrowIfCancellationRequested();

            if (!IsProcessRunning("YuanShen"))
            {
                Emit(progress, "WARN", "接管期间游戏进程已消失", null);
                return (false, logStartDate, logStartOffset, startedByThisCall);
            }

            // 判据 1/2：BGI 已开始执行任何任务（说明它已能操作游戏 = 已进入世界）
            // 用增量游标读取启动后的新增日志（支持跨零点衔接次日日志）。
            ReadBgiLogIncrement(logDir, cursor, nextPath =>
                Emit(progress, "INFO", $"BetterGI 接管日志已跨日衔接：{nextPath}", null));
            if (cursor.AnyTaskStarted)
                return (true, logStartDate, logStartOffset, startedByThisCall);

            // 判据 3：用自己的引擎再识别一次画面
            string? stage;
            try { stage = await Task.Run(() => _ps.Invoke<string>("Get-GenshinLoginStage", ct), ct); }
            catch (OperationCanceledException) { throw; }
            catch { stage = "Error"; }
            if (stage == "InWorld") return (true, logStartDate, logStartOffset, startedByThisCall);

            var minutes = (int)(DateTime.Now - t0).TotalMinutes;
            if (minutes > lastProgressMinute)
            {
                lastProgressMinute = minutes;
                Emit(progress, "INFO", $"等待 BetterGI 接管登录… 已 {minutes} 分钟（画面={stage}）", null);
            }
            await Task.Delay(3000, ct);
        }
        Emit(progress, "WARN", "BetterGI 接管登录超时（4 分钟）", null);
        return (false, logStartDate, logStartOffset, startedByThisCall);
    }

    /// <summary>
    /// 跑 BetterGI「一条龙」并等到结束。返回 BgiResult。
    /// 完成判定：日志出现「一条龙和配置组任务结束」、游戏进程消失、或 BGI 进程消失，
    /// 任一成立即完成；其中「游戏消失但未见结束行且 BGI 仍在」会再等 60 秒做半完成防护。
    /// </summary>
    private async Task<BgiResult> RunBetterGiAsync(
        AppConfig cfg, AccountConfig acct, IProgress<LogEvent> progress, CancellationToken ct,
        bool alreadyRunning = false, long logStartOffset = -1, DateTime? logStartDate = null,
        int? timeoutMinutesOverride = null,
        LiveUidProbe.Baseline? liveUidBaseline = null,
        bool liveIndependentVerified = true)
    {
        var (root, oneDragon) = ResolveBetterGi(acct, cfg);

        // 1) 校验 exe 与一条龙名
        var exe = Path.Combine(root, "BetterGI.exe");
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(exe))
        {
            return new BgiResult
            {
                Started = false,
                Failure = $"BetterGI.exe 不存在：{exe}",
            };
        }
        if (string.IsNullOrWhiteSpace(oneDragon))
        {
            return new BgiResult
            {
                Started = false,
                Failure = "一条龙配置名为空（accounts.json bettergi.oneDragon）",
            };
        }

        // 2) 记录启动时刻 + 当前日志字节偏移（增量读取基准，跨零点自动衔接次日日志）
        var t0 = DateTime.Now;
        var logDir = Path.Combine(root, "log");
        var startDate = alreadyRunning && logStartDate.HasValue ? logStartDate.Value.Date : t0.Date;
        var logPath = BgiLogPath(logDir, startDate);
        var startOffset = alreadyRunning && logStartOffset >= 0
            ? logStartOffset
            : (File.Exists(logPath) ? new FileInfo(logPath).Length : 0L);
        Emit(progress, "INFO", $"BetterGI 日志文件：{logPath}，起始偏移 {startOffset} 字节", null);
        var cursor = new LogCursor { CurrentDate = startDate, ByteOffset = startOffset };

        // 3) 启动（alreadyRunning=true 表示接管登录时 BGI 已启动一条龙，单实例下不再二次触发）
        if (!alreadyRunning)
        {
            Emit(progress, "STEP", $"启动 BetterGI 一条龙「{oneDragon}」", null);
            try
            {
                await Task.Run(() =>
                {
                    var script =
                        "Start-Process -FilePath '" + EscapePsString(exe) + "'" +
                        " -ArgumentList @('startOneDragon', '" + EscapePsString(oneDragon) + "')" +
                        " -WorkingDirectory '" + EscapePsString(root) + "'" +
                        " | Out-Null; 'started'";
                    _ps.Invoke<string>(script, ct);
                }, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new BgiResult { Started = false, Failure = $"启动异常：{ex.Message}" };
            }
        }
        else
        {
            Emit(progress, "INFO", "BetterGI 已在运行（接管登录时启动），直接等待其结束", null);
        }

        // 4) 轮询等待（每 2 秒，按传入/配置的单号超时 1~360 分钟控制上限）
        var timeoutMinutes = ResolveBgiTimeoutMinutes(acct, timeoutMinutesOverride);
        Emit(progress, "INFO", $"BetterGI 超时上限：{timeoutMinutes} 分钟", null);
        var deadline = t0.AddMinutes(timeoutMinutes);
        var bgiEverSeen = alreadyRunning;
        var sawFinishedLine = false;
        var lastProgressMinute = 0;
        string? lastSubtask = null;

        while (DateTime.Now < deadline)
        {
            ct.ThrowIfCancellationRequested();

            var gameRunning = IsProcessRunning("YuanShen");
            var bgiRunning = IsProcessRunning("BetterGI");
            if (bgiRunning) bgiEverSeen = true;

            // 进世界时若尚未观测到独立实时 UID 落盘，在 BGI 运行期间持续零锁复核；
            // 一旦检测到延迟落盘的串号信号，立即急停 BGI 并中止本账号。
            if (liveUidBaseline is not null && !liveIndependentVerified && gameRunning)
            {
                var liveCheck = LiveUidProbe.ProbeOnce(liveUidBaseline, acct.Uid);
                if (liveCheck.Verdict == LiveUidProbe.Verdict.Mismatch)
                {
                    Emit(progress, "FAIL", $"BetterGI 运行期检测到实时 UID 串号：{liveCheck.Detail}，立即中止 BetterGI", acct.Id);
                    await AbortBetterGiImmediatelyAsync(progress, "运行期防串号急停");
                    throw new LiveIdentityMismatchException($"BetterGI 运行期 UID 不符：{liveCheck.Detail}", liveCheck.ObservedUid);
                }
                if (liveCheck.Verdict == LiveUidProbe.Verdict.IndependentVerified)
                {
                    liveIndependentVerified = true;
                    Emit(progress, "OK", $"BetterGI 运行期实时身份复核通过：{liveCheck.Detail}", acct.Id);
                }
            }

            // a) BGI 启动失败检测：启动 90 秒内从未出现过
            var elapsedSec = (DateTime.Now - t0).TotalSeconds;
            if (!bgiEverSeen && elapsedSec > 90)
            {
                return new BgiResult
                {
                    Started = false,
                    Failure = "启动后 90 秒内未检测到 BetterGI 进程",
                    Minutes = Math.Round(elapsedSec / 60.0, 1),
                };
            }

            // b/c) 增量读取本次启动后新增的日志行（跨 00:00 时自动衔接读取次日日志文件）
            ReadBgiLogIncrement(logDir, cursor, nextPath =>
                Emit(progress, "INFO", $"BetterGI 日志已跨日衔接：{nextPath}", null));
            sawFinishedLine = cursor.FinishedSeen;
            var subtask = cursor.CurrentSubtask;
            if (subtask is not null && subtask != lastSubtask)
            {
                lastSubtask = subtask;
                Emit(progress, "BGI", subtask, acct.Id);
            }

            var finished = sawFinishedLine || !gameRunning || !bgiRunning;

            // 取消优先于完成判定（2026-12-10 第 5 项）：急停先发取消信号再清进程。
            // ct 已取消时绝不能把「游戏/BGI 进程消失」当完成返回，否则上层会误判成功
            // 继续退出+续期、批跑还会启动下一账号；这里统一抛 OperationCanceledException，
            // 由上层取消路径收尾（报告 cancelled + 取消清理）。
            ct.ThrowIfCancellationRequested();

            // 每 60 秒 INFO 进度
            var minutes = (int)(elapsedSec / 60);
            if (minutes > lastProgressMinute)
            {
                lastProgressMinute = minutes;
                Emit(progress, "INFO",
                    $"BetterGI 运行中… 已 {minutes} 分钟，游戏={(gameRunning ? "运行中" : "已退出")}，BGI={(bgiRunning ? "运行中" : "已退出")}", null);
            }

            if (finished)
            {
                // 半完成防护：游戏消失但未见结束行且 BGI 仍在 → 再等最多 60 秒
                if (!gameRunning && !sawFinishedLine && bgiRunning)
                {
                    Emit(progress, "WARN", "游戏已退出但未见一条龙结束行，再等最多 60 秒看 BGI 是否退出…", null);
                    var guardDeadline = DateTime.Now.AddSeconds(60);
                    while (DateTime.Now < guardDeadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        ReadBgiLogIncrement(logDir, cursor, nextPath =>
                            Emit(progress, "INFO", $"BetterGI 日志已跨日衔接：{nextPath}", null));
                        sawFinishedLine = cursor.FinishedSeen;
                        var gSub = cursor.CurrentSubtask;
                        if (gSub is not null && gSub != lastSubtask)
                        {
                            lastSubtask = gSub;
                            Emit(progress, "BGI", gSub, acct.Id);
                        }
                        if (!IsProcessRunning("BetterGI") || sawFinishedLine)
                            break;
                        await Task.Delay(2000, ct);
                    }
                    if (!sawFinishedLine)
                    {
                        Emit(progress, "WARN",
                            "游戏退出但未见一条龙结束行（可能是收工动作或异常），按完成处理", null);
                    }
                }

                // 收尾一刻再复核一次取消：守候期内/守候后取消同样不得按完成返回（取消优先）
                ct.ThrowIfCancellationRequested();

                return new BgiResult
                {
                    Started = true,
                    SawFinishedLine = sawFinishedLine,
                    GameExitedByBgi = !gameRunning,
                    TimedOut = false,
                    Minutes = Math.Round((DateTime.Now - t0).TotalMinutes, 1),
                    BgiStillRunningAfter = IsProcessRunning("BetterGI"),
                    DailyReward = ScanDailyReward(),
                    CommissionInfo = GroupReport.CommissionInfo(cursor.NewLines),
                };
            }

            await Task.Delay(2000, ct);
        }

        // 5) 超时
        ct.ThrowIfCancellationRequested();   // 取消优先于超时（超时收尾同样不能带取消继续续期/下一账号）
        Emit(progress, "WARN", $"BetterGI 超时（>{timeoutMinutes} 分钟），交给第 7 步优雅退出", null);
        return new BgiResult
        {
            Started = true,
            SawFinishedLine = sawFinishedLine,
            GameExitedByBgi = !IsProcessRunning("YuanShen"),
            TimedOut = true,
            Minutes = Math.Round((DateTime.Now - t0).TotalMinutes, 1),
            BgiStillRunningAfter = IsProcessRunning("BetterGI"),
            DailyReward = ScanDailyReward(),
            CommissionInfo = GroupReport.CommissionInfo(cursor.NewLines),
        };

        // 每日奖励判定：只用本次运行的增量行（cursor.NewLines），
        // 最后补读一次日志，把收尾瞬间才落盘的判定行也纳入（如「检查每日奖励结果」）。
        DailyRewardResult ScanDailyReward()
        {
            try
            {
                ReadBgiLogIncrement(logDir, cursor, nextPath =>
                    Emit(progress, "INFO", $"BetterGI 日志已跨日衔接：{nextPath}", null));
                return DailyRewardDetector.ScanLines(root, oneDragon, cursor.NewLines);
            }
            catch (Exception ex)
            {
                // 判定失败绝不打断收尾：按 Unknown 留给上层 partial 处理。
                return new DailyRewardResult
                {
                    State = DailyRewardState.Unknown,
                    TaskEnabled = false,
                    Detail = $"每日奖励判定异常：{ex.Message}",
                };
            }
        }
    }

    /// <summary>
    /// 等 BetterGI 进程退出（收工后 BGI 可能还活着，只停截图器）。
    /// 最多等 30 秒；若仍在，用 CloseMainWindow 触发 WPF 正常退出，再等 30 秒；
    /// 仍不行则 WARN 继续（不影响凭证续期，凭证引擎只检查 YuanShen）。
    /// </summary>
    private async Task WaitBetterGiExitAsync(IProgress<LogEvent> progress, CancellationToken ct)
    {
        if (!IsProcessRunning("BetterGI"))
        {
            Emit(progress, "OK", "BetterGI 已退出", null);
            return;
        }

        Emit(progress, "INFO", "等待 BetterGI 进程退出（最多 30 秒）…", null);
        if (await WaitGoneAsync("BetterGI", TimeSpan.FromSeconds(30), ct))
        {
            Emit(progress, "OK", "BetterGI 已退出", null);
            return;
        }

        Emit(progress, "WARN", "BetterGI 仍在运行，尝试 CloseMainWindow 触发正常退出", null);
        foreach (var p in Process.GetProcessesByName("BetterGI"))
        {
            try { p.CloseMainWindow(); } catch { /* 忽略 */ }
            finally { p.Dispose(); }
        }
        if (await WaitGoneAsync("BetterGI", TimeSpan.FromSeconds(30), ct))
        {
            Emit(progress, "OK", "CloseMainWindow 后 BetterGI 已退出", null);
            return;
        }

        Emit(progress, "WARN", "BetterGI 仍在运行（不 Kill，不影响凭证续期），继续", null);
    }

    /// <summary>BGI 日志增量读取游标：记住上次读到的字节偏移，只读新增部分。</summary>
    private sealed class LogCursor
    {
        public DateTime CurrentDate;
        public long ByteOffset;
        public long LineNo;
        public bool FinishedSeen;       // 已见「一条龙和配置组任务结束」
        public string? CurrentSubtask;   // 最近一条子任务行
        public bool AnyTaskStarted;      // 已见「开始执行」或「任务启动」

        /// <summary>
        /// 本次运行读到的全部新增完整行（供 DailyRewardDetector.ScanLines 判定）。
        /// 只累积增量、绝不重读全量日志——多账号连跑时全量会把上一个账号的判定行
        /// 误判给当前账号。行数受单次运行时长约束，内存可控。
        /// </summary>
        public List<string> NewLines { get; } = new();
    }

    /// <summary>
    /// 以字节偏移为基准增量读取 BGI 日志（FileShare.ReadWrite 共享读，UTF-8）。
    /// 只处理 cur.ByteOffset 之后新增的「完整行」，更新游标与各累计标志；读失败则静默返回、游标不动。
    /// 用 FileStream.Read 一次性把 [cur.ByteOffset, len) 读成字节数组再按 UTF-8 解码，
    /// 不依赖 StreamReader 的缓冲与 fs.Position（两者不一致，是旧实现的隐患）。
    /// 末尾没有换行的半行不消费（见方法内注释），游标只推进到最后一个 \n 之后。
    /// 日志被截断/轮转（len &lt; ByteOffset）时把游标归零重读，累计标志保留（sticky）。
    /// </summary>
    private static string BgiLogPath(string logDir, DateTime date) =>
        Path.Combine(logDir, $"better-genshin-impact{date:yyyyMMdd}.log");

    /// <summary>
    /// 增量读取 BGI 日志，并在跨过 00:00 且次日日志文件出现时平滑衔接次日文件。
    /// 切换前先补读旧日文件尾行，切换后仅归零字节偏移与行号，保留 NewLines 与各累计标志。
    /// </summary>
    private static void ReadBgiLogIncrement(string logDir, LogCursor cur, Action<string>? onRollover = null)
    {
        var currentPath = BgiLogPath(logDir, cur.CurrentDate);
        if (File.Exists(currentPath))
        {
            ReadLogIncrement(currentPath, cur);
        }

        var today = DateTime.Today;
        while (cur.CurrentDate < today)
        {
            var nextDate = cur.CurrentDate.AddDays(1);
            var nextPath = BgiLogPath(logDir, nextDate);
            if (!File.Exists(nextPath))
            {
                break;
            }

            if (File.Exists(currentPath))
            {
                ReadLogIncrement(currentPath, cur);
            }

            cur.CurrentDate = nextDate;
            cur.ByteOffset = 0;
            cur.LineNo = 0;
            currentPath = nextPath;
            onRollover?.Invoke(nextPath);
            ReadLogIncrement(currentPath, cur);
        }
    }

    private static void ReadLogIncrement(string path, LogCursor cur)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var len = fs.Length;
            if (len < cur.ByteOffset)
            {
                // 日志被截断/轮转：归零重读（累计标志 sticky 保留）
                cur.ByteOffset = 0;
                cur.LineNo = 0;
            }
            if (len == cur.ByteOffset)
            {
                return; // 没有新增字节
            }

            var remaining = len - cur.ByteOffset;
            var count = (int)Math.Min(remaining, int.MaxValue);
            fs.Seek(cur.ByteOffset, SeekOrigin.Begin);

            var buf = new byte[count];
            var read = 0;
            while (read < count)
            {
                var n = fs.Read(buf, read, count - read);
                if (n <= 0)
                {
                    break; // 读到 EOF（文件被并发截断）就按已读部分处理
                }
                read += n;
            }
            if (read <= 0)
            {
                return;
            }

            // 只认最后一个 \n 之前的完整行：BGI 可能只 flush 了半行（无换行），
            // 半行不能消费，否则游标跨过它、下半段下轮拼不上，会漏掉「一条龙和配置组任务结束」。
            var lastNl = Array.LastIndexOf(buf, (byte)'\n', read - 1);
            if (lastNl < 0)
            {
                // 新增字节里根本没有换行：游标保持不变，下轮追加换行后才整行处理
                return;
            }
            var completeLength = lastNl + 1;

            // 与旧 StreamReader(Encoding.UTF8) 一样容错解码：个别坏字节用 U+FFFD 替代，
            // 不让日志游标永久卡住；完整行末尾的 \n 保证多字节字符不会被从中间截断。
            var text = Encoding.UTF8.GetString(buf, 0, completeLength);

            // text 以 \n 结尾，Split 后末段恒为空串，遍历时跳过它
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length - 1; i++)
            {
                var line = lines[i];
                if (line.EndsWith('\r'))
                {
                    line = line.Substring(0, line.Length - 1); // 兼容 \r\n
                }
                cur.LineNo++; // 空行也推进行号
                cur.NewLines.Add(line); // 供每日奖励判定（只收本次运行的增量行）
                if (line.Contains("一条龙和配置组任务结束", StringComparison.Ordinal))
                    cur.FinishedSeen = true;
                if (line.Contains("开始执行", StringComparison.Ordinal) ||
                    line.Contains("任务启动", StringComparison.Ordinal))
                    cur.AnyTaskStarted = true;
                // 只关注消息行：命中关键子串即可，取最近一条
                if (line.Contains("→ \"", StringComparison.Ordinal) ||
                    line.Contains("开始执行", StringComparison.Ordinal) ||
                    line.Contains("配置组 \"", StringComparison.Ordinal) ||
                    line.Contains("任务启动", StringComparison.Ordinal) ||
                    line.Contains("启用一条龙", StringComparison.Ordinal))
                {
                    cur.CurrentSubtask = line.Trim();
                }
            }
            cur.ByteOffset += completeLength;
        }
        catch
        {
            // 文件被占用/正在写时读不到就静默返回，游标不动，下轮再试。
        }
    }

    /// <summary>失败收尾：尽力优雅退出，不抛异常、不阻塞主流程判定。</summary>
    private async Task TryGracefulExitAsync(IProgress<LogEvent> progress, CancellationToken ct)
    {
        try
        {
            await GracefulExitAsync(progress, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Emit(progress, "WARN", $"失败收尾退出游戏时异常：{ex.Message}", null);
        }
    }

    private async Task<bool> WaitGoneAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsProcessRunning(name)) return true;
            await Task.Delay(2000, ct);
        }
        return false;
    }

    private static string EscapePsString(string s) => s.Replace("'", "''");
}


