using System.Text;
using System.Text.Json;
using GenshinMulti;

namespace GenshinMulti.CoreTests;

/// <summary>
/// DailyRewardDetector / DailyRewardRules / QqNotifyBuilder / DailyRunner.BuildPlan 的可运行验证程序。
/// 日志用例片段全部截取自本机真实 BetterGI 日志（D:\脚本\BetterGI\log\），
/// 只取必要十几行，不整份复制进仓库：
///   better-genshin-impact20261206.log 第 733-734、808-809、1151-1157 行（今日奖励已领取）
///   better-genshin-impact20261202.log 第 3883-3884、3964-3965、4625-4626、4628-4629 行（执行异常 + 未领取）
/// 输出 PASS/FAIL，任一 FAIL 时退出码非 0。
/// 全部用例无网络、不碰游戏/BetterGI/计划任务/真实账号数据；临时文件写在
/// 输出目录下的 tmp-bgiroot-*，跑完即删，绝不触碰项目 out\。
/// </summary>
public static class Program
{
    // ── 真实日志片段（UTF-8 原文摘录） ────────────────────────────────

    /// <summary>20261206.log：任务开始/结束 + 检查每日奖励结果："今日奖励已领取"（成功）。</summary>
    private const string Log20261206Claimed = """
        [15:55:03.483] [INF] [Primary:S1:P5472:T1796543292804] BetterGenshinImpact.GameTask.Common.TaskControl
        → "前往冒险家协会领取奖励" 开始

        [15:55:03.586] [DBG] [Primary:S1:P5472:T1796543292804] BetterGenshinImpact.GameTask.TaskTriggerDispatcher
        实时触发器 "自动开门" "停用"

        [15:55:38.382] [INF] [Primary:S1:P5472:T1796543292804] BetterGenshinImpact.GameTask.Common.TaskControl
        → "前往冒险家协会领取奖励" 结束

        [15:55:42.460] [INF] [Primary:S1:P5472:T1796543292804] BetterGenshinImpact.GameTask.Common.TaskControl
        纪行："一键领取"

        [15:57:21.686] [INF] [Primary:S1:P5472:T1796543292804] BetterGenshinImpact.GameTask.Common.TaskControl
        检查每日奖励结果："今日奖励已领取"

        [15:57:23.442] [INF] [Primary:S1:P5472:T1796543292804] BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel
        一条龙和配置组任务结束
        """;

    /// <summary>20261202.log：执行异常（与凯瑟琳对话失败）+ 检查每日奖励结果："未领取"（失败）。</summary>
    private const string Log20261202ErrorAndNotClaimed = """
        [14:34:08.455] [INF] [Primary:S1:P22176:T1796191163549] BetterGenshinImpact.GameTask.Common.TaskControl
        → "前往冒险家协会领取奖励" 开始

        [14:37:04.086] [ERR] [Primary:S1:P22176:T1796191163549] BetterGenshinImpact.GameTask.Common.TaskControl
        前往冒险家协会领取奖励执行异常：与凯瑟琳对话失败

        [14:37:04.160] [ERR] [Primary:S1:P22176:T1796191163549] BetterGenshinImpact.GameTask.TaskRunner
        与凯瑟琳对话失败

        [14:48:42.598] [WRN] [Primary:S1:P22176:T1796191163549] BetterGenshinImpact.GameTask.Common.TaskControl
        检查每日奖励结果："未领取"，请手动检查！

        [14:48:44.403] [INF] [Primary:S1:P22176:T1796191163549] BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel
        一条龙和配置组任务结束
        """;

    /// <summary>20261202.log：只含「未领取」判定行（无执行异常）。</summary>
    private const string Log20261202NotClaimedOnly = """
        [14:48:42.598] [WRN] [Primary:S1:P22176:T1796191163549] BetterGenshinImpact.GameTask.Common.TaskControl
        检查每日奖励结果："未领取"，请手动检查！

        [14:48:44.403] [INF] [Primary:S1:P22176:T1796191163549] BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel
        一条龙和配置组任务结束
        """;

    /// <summary>整段无每日奖励相关行（合成的无关日志行）。</summary>
    private const string LogUnrelated = """
        [15:20:00.000] [INF] [Primary:S1:P5472:T1796543292804] BetterGenshinImpact.GameTask.Common.TaskControl
        → "合成树脂" 开始

        [15:21:00.000] [INF] [Primary:S1:P5472:T1796543292804] BetterGenshinImpact.GameTask.Common.TaskControl
        → "合成树脂" 结束

        [15:21:30.000] [INF] [Primary:S1:P5472:T1796543292804] BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel
        一条龙和配置组任务结束
        """;

    // ── 一条龙配置（仿 D:\脚本\BetterGI\User\OneDragon\ 真实格式，uuid 键 / 旧版名字键） ──

    private const string OneDragonUuidEnabled = """
        {
          "TaskEnabledList": {
            "e974904a-fc2e-4cc3-af88-d4dfc435befc": true,
            "1714f3f5-4609-4d37-ace1-af69f4821bf7": true
          },
          "TaskOrder": [
            "e974904a-fc2e-4cc3-af88-d4dfc435befc",
            "1714f3f5-4609-4d37-ace1-af69f4821bf7"
          ],
          "TaskDefinitions": {
            "e974904a-fc2e-4cc3-af88-d4dfc435befc": "合成树脂",
            "1714f3f5-4609-4d37-ace1-af69f4821bf7": "领取每日奖励"
          },
          "Name": "测试一条龙"
        }
        """;

    private const string OneDragonUuidDisabled = """
        {
          "TaskEnabledList": {
            "e974904a-fc2e-4cc3-af88-d4dfc435befc": true,
            "1714f3f5-4609-4d37-ace1-af69f4821bf7": false
          },
          "TaskOrder": [
            "e974904a-fc2e-4cc3-af88-d4dfc435befc",
            "1714f3f5-4609-4d37-ace1-af69f4821bf7"
          ],
          "TaskDefinitions": {
            "e974904a-fc2e-4cc3-af88-d4dfc435befc": "合成树脂",
            "1714f3f5-4609-4d37-ace1-af69f4821bf7": "领取每日奖励"
          },
          "Name": "测试一条龙"
        }
        """;

    private const string OneDragonLegacyNameKey = """
        {
          "TaskEnabledList": {
            "自动使用兑换码": false,
            "领取邮件": true,
            "合成树脂": true,
            "领取每日奖励": true
          },
          "Name": "旧版名字键配置"
        }
        """;

    private static int _pass;
    private static int _fail;

    private static void RunScheduleChoiceTests(string root)
    {
        var cfg = new AppConfig { Accounts = [new() {Id="A"}, new() {Id="B",Enabled=false}, new() {Id="C"}] };
        var settings = new AppSettings();
        var s = settings.Schedule;
        Check("旧版定时默认全部启用账号", s.SelectAccounts(cfg).Length == 2);
        s.AccountIds = ["C", "B", "deleted"];
        Check("仅选中且启用", s.SelectAccounts(cfg).Single().Id == "C");
        Check("手动账号不变", cfg.Accounts.Count == 3);
        var clone = settings.Clone();
        s.AccountIds[0] = "A";
        Check("名单深复制", clone.Schedule.SelectAccounts(cfg).Single().Id == "C");
        var dir = Path.Combine(root,"scheduled");
        Directory.CreateDirectory(dir);
        AppSettingsService.Save(dir,clone);
        Check("名单持久化", AppSettingsService.Load(dir).Schedule.SelectAccounts(cfg).Single().Id == "C");
        s.AccountIds = [];
        AppSettingsService.Save(dir, settings);
        Check("空名单不回退", AppSettingsService.Load(dir).Schedule.SelectAccounts(cfg).Length == 0);
        s.AccountIds = ["B","gone"];
        Check("失效名单不回退", s.SelectAccounts(cfg).Length == 0);
        var policy = JsonSerializer.Deserialize<PolicyConfig>("{}")!;
        Check("旧配置随机间隔开启", policy.GapEnabled && policy.EffectiveGapMin == 5 && policy.EffectiveGapMax == 20);
        policy.GapEnabled = false;
        policy = JsonSerializer.Deserialize<PolicyConfig>(JsonSerializer.Serialize(policy))!;
        Check("关闭随机等待", policy.EffectiveGapMin == 0 && policy.EffectiveGapMax == 0);
        policy.GapEnabled = true;
        Check("恢复原随机间隔", policy.EffectiveGapMin == 5 && policy.EffectiveGapMax == 20);
    }

    public static int Main(string[] args)
    {
        // 临时假 BGI 根目录放在测试输出目录下（沙箱内），跑完即删。
        var tmpRoot = Path.Combine(AppContext.BaseDirectory, "tmp-bgiroot-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (args.Any(a => string.Equals(a, "--qq", StringComparison.OrdinalIgnoreCase)))
            {
                AutomationChecks(tmpRoot);
                RunQqBuilderDemo();
                RunQqSettingsTests();
                RunSecretStoreTests(tmpRoot);
                RunQqNotifyCategoryTests(tmpRoot);
                Console.WriteLine();
                Console.WriteLine($"===== QQ 专项结果：PASS {_pass} / FAIL {_fail} =====");
                return _fail == 0 ? 0 : 1;
            }
            AutomationChecks(tmpRoot);
            var paths = Directory.CreateDirectory(Path.Combine(tmpRoot,"路径 测试")).FullName;
            var exe = Path.Combine(paths,"YuanShen.exe");
            var file = Path.Combine(paths,"accounts.json");
            File.WriteAllText(file,"""{"game":{"exe":"","other":3},"accounts":[{"uid":"100"}],"extra":42}""");
            Check("原神空路径阻止启动", GenshinPath.Error(new GameConfig()) != null);
            Check("原神文件缺失阻止启动", GenshinPath.Error(new GameConfig{Exe=exe}) != null);
            Check("原神拒绝其他程序", GenshinPath.Error(new GameConfig{Exe=file}) != null);
            File.WriteAllText(exe,"fixture");
            Check("原神目录保存", GenshinPath.Save(paths,paths)==exe);
            using(var doc=JsonDocument.Parse(File.ReadAllText(file))){
                var data = doc.RootElement;
                Check("保留账号和扩展字段",data.GetProperty("accounts")[0].GetProperty("uid").GetString()=="100" &&
                     data.GetProperty("extra").GetInt32()==42 && data.GetProperty("game").GetProperty("other").GetInt32()==3);
                Check("原神自动设置工作目录",data.GetProperty("game").GetProperty("workDir").GetString()==paths);
            }
            Check("原神有效路径通过", GenshinPath.Error(new GameConfig{Exe=exe,WorkDir=paths})==null);
            var beforePathTest=File.ReadAllText(file);
            try{GenshinPath.Save(paths,file);}catch(InvalidOperationException){}
            Check("原神无效路径不覆盖配置",File.ReadAllText(file)==beforePathTest);
            RunDailyRewardTests(tmpRoot);
            RunConfigTests(tmpRoot);
            RunPlanFilterTests(tmpRoot);
            RunDoneStateTests(tmpRoot);
            RunPersistenceTests(tmpRoot);
            RunHistoryTests(tmpRoot);
            RunSwitchTests(tmpRoot);
            RunScheduleChoiceTests(tmpRoot);
            RunQqBuilderDemo();
            RunQqSettingsTests();
            RunSecretStoreTests(tmpRoot);
            RunLoginIdentityTests();
            RunSnapshotNameTests();
            RunBgiTakeoverCleanupTests();
            RunGenshinLaunchArgsTests(tmpRoot);
            RunQqNotifyCategoryTests(tmpRoot);
            RunV339CoreTests(tmpRoot);
        }
        finally
        {
            try { Directory.Delete(tmpRoot, recursive: true); } catch { /* 忽略 */ }
        }

        Console.WriteLine();
        Console.WriteLine($"===== 结果：PASS {_pass} / FAIL {_fail} =====");
        return _fail == 0 ? 0 : 1;
    }

    // ── 每日奖励检测用例 ────────────────────────────────────────────

    private static void RunDailyRewardTests(string tmpRoot)
    {
        Console.WriteLine("── DailyRewardDetector / DailyRewardRules ──");

        var rootEnabled = MakeBgiRoot(tmpRoot, "enabled", "一条龙A", OneDragonUuidEnabled);
        var rootDisabled = MakeBgiRoot(tmpRoot, "disabled", "一条龙A", OneDragonUuidDisabled);

        // 用例 1：真实片段 20261206（今日奖励已领取）→ Completed → success
        {
            var r = DailyRewardDetector.ScanLines(rootEnabled, "一条龙A", Lines(Log20261206Claimed));
            Check("1a 状态=Completed", r.State == DailyRewardState.Completed, $"实际 {r.State}");
            Check("1b TaskEnabled=true", r.TaskEnabled);
            Check("1c 文本=已领取", r.Text == "已领取", $"实际 {r.Text}");
            var (res, reason) = DailyRewardRules.Combine("success", null, r);
            Check("1d 映射 success", res == "success" && reason is null, $"实际 {res}/{reason}");
        }

        // 用例 2a：真实片段 20261202（执行异常 + 未领取）→ 优先级 Error → failed
        {
            var r = DailyRewardDetector.ScanLines(rootEnabled, "一条龙A", Lines(Log20261202ErrorAndNotClaimed));
            Check("2a-1 状态=Error（优先于 NotClaimed）", r.State == DailyRewardState.Error, $"实际 {r.State}");
            Check("2a-2 详情=与凯瑟琳对话失败", r.Detail == "与凯瑟琳对话失败", $"实际 {r.Detail}");
            var (res, reason) = DailyRewardRules.Combine("success", null, r);
            Check("2a-3 映射 failed", res == "failed", $"实际 {res}");
            Check("2a-4 原因=每日奖励未完成：与凯瑟琳对话失败",
                reason == "每日奖励未完成：与凯瑟琳对话失败", $"实际 {reason}");

            // 既有 BGI 超时 + 每日奖励失败：原因必须两条都保留
            var (res2, reason2) = DailyRewardRules.Combine("partial", "BetterGI 超时（60.2 分钟）", r);
            Check("2a-5 超时+失败原因合并", res2 == "failed" &&
                reason2 == "BetterGI 超时（60.2 分钟）；每日奖励未完成：与凯瑟琳对话失败", $"实际 {res2}/{reason2}");
        }

        // 用例 2b：真实片段 20261202（仅未领取）→ NotClaimed → failed
        {
            var r = DailyRewardDetector.ScanLines(rootEnabled, "一条龙A", Lines(Log20261202NotClaimedOnly));
            Check("2b-1 状态=NotClaimed", r.State == DailyRewardState.NotClaimed, $"实际 {r.State}");
            var (res, reason) = DailyRewardRules.Combine("success", null, r);
            Check("2b-2 映射 failed", res == "failed", $"实际 {res}");
            Check("2b-3 原因=每日奖励未领取（BGI 日志：未领取，请手动检查）",
                reason == "每日奖励未领取（BGI 日志：未领取，请手动检查）", $"实际 {reason}");

            // 按日志先后顺序以最终有效结果为准：先未领取后已领取 → Completed；先已领取后未领取 → NotClaimed
            var recovered = Lines(Log20261202NotClaimedOnly).Concat(Lines(Log20261206Claimed)).ToList();
            var r2 = DailyRewardDetector.ScanLines(rootEnabled, "一条龙A", recovered);
            Check("2b-4a 顺序恢复 NotClaimed→Completed", r2.State == DailyRewardState.Completed, $"实际 {r2.State}");
            var regressed = Lines(Log20261206Claimed).Concat(Lines(Log20261202NotClaimedOnly)).ToList();
            var r3 = DailyRewardDetector.ScanLines(rootEnabled, "一条龙A", regressed);
            Check("2b-4b 顺序覆盖 Completed→NotClaimed", r3.State == DailyRewardState.NotClaimed, $"实际 {r3.State}");
        }

        // 用例 3：整段无相关行 + 一条龙未启用「领取每日奖励」→ Skipped → failed
        {
            var r = DailyRewardDetector.ScanLines(rootDisabled, "一条龙A", Lines(LogUnrelated));
            Check("3a-1 状态=Skipped", r.State == DailyRewardState.Skipped, $"实际 {r.State}");
            Check("3a-2 TaskEnabled=false", !r.TaskEnabled);
            var (res, reason) = DailyRewardRules.Combine("success", null, r);
            Check("3a-3 映射 failed", res == "failed", $"实际 {res}");
            Check("3a-4 原因含未启用", reason is not null && reason.Contains("每日奖励任务被跳过") &&
                reason.Contains("未启用"), $"实际 {reason}");
            Check("3a-5 人读文本", r.Text.StartsWith("跳过（") && r.Text.Contains("未启用"), $"实际 {r.Text}");
        }

        // 用例 3b：一条龙配置文件不存在 → Skipped + 原因（容错不抛）
        {
            var r = DailyRewardDetector.ScanLines(Path.Combine(tmpRoot, "不存在"), "一条龙A", Lines(LogUnrelated));
            Check("3b-1 配置缺失→Skipped", r.State == DailyRewardState.Skipped, $"实际 {r.State}");
            Check("3b-2 原因含找不到一条龙配置", r.Detail.Contains("找不到一条龙配置"), $"实际 {r.Detail}");
        }

        // 用例 4：整段无相关行 + 配置已启用 → Unknown → partial
        {
            var r = DailyRewardDetector.ScanLines(rootEnabled, "一条龙A", Lines(LogUnrelated));
            Check("4a-1 状态=Unknown", r.State == DailyRewardState.Unknown, $"实际 {r.State}");
            Check("4a-2 TaskEnabled=true", r.TaskEnabled);
            var (res, reason) = DailyRewardRules.Combine("success", null, r);
            Check("4a-3 映射 partial", res == "partial", $"实际 {res}");
            Check("4a-4 原因=无法确认每日奖励结果", reason == "无法确认每日奖励结果", $"实际 {reason}");

            // 既有 failed 不因 Unknown 降级，只补原因
            var (res2, reason2) = DailyRewardRules.Combine("failed", "游戏未能退出，跳过续期", r);
            Check("4a-5 既有 failed 不降级", res2 == "failed" &&
                reason2 == "游戏未能退出，跳过续期；无法确认每日奖励结果", $"实际 {res2}/{reason2}");
        }
    }

    // ── 一条龙配置解析用例 ──────────────────────────────────────────

    private static void RunConfigTests(string tmpRoot)
    {
        Console.WriteLine("── DailyRewardDetector.TaskEnabled（一条龙配置解析） ──");

        var rootUuid = MakeBgiRoot(tmpRoot, "cfg-uuid", "配置1", OneDragonUuidEnabled);
        var rootOff = MakeBgiRoot(tmpRoot, "cfg-off", "配置2", OneDragonUuidDisabled);
        var rootLegacy = MakeBgiRoot(tmpRoot, "cfg-legacy", "配置3", OneDragonLegacyNameKey);
        var rootBroken = MakeBgiRoot(tmpRoot, "cfg-broken", "配置4", "{ 这不是合法 JSON");

        var (ok1, _) = DailyRewardDetector.TaskEnabled(rootUuid, "配置1");
        Check("5a uuid 键格式：启用", ok1);

        var (ok2, reason2) = DailyRewardDetector.TaskEnabled(rootOff, "配置2");
        Check("5b uuid 键格式：未启用", !ok2 && reason2 is not null && reason2.Contains("未启用"), $"实际 {reason2}");

        var (ok3, _) = DailyRewardDetector.TaskEnabled(rootLegacy, "配置3");
        Check("5c 旧版名字键格式：启用", ok3);

        var (ok4, reason4) = DailyRewardDetector.TaskEnabled(rootBroken, "配置4");
        Check("5d 坏 JSON 容错返回 false 不抛异常", !ok4 && reason4 is not null &&
            reason4.Contains("读取一条龙配置失败"), $"实际 {reason4}");

        var (ok5, reason5) = DailyRewardDetector.TaskEnabled("", "配置1");
        Check("5e 空路径容错", !ok5 && reason5 is not null, $"实际 {reason5}");
    }

    // ── 批跑禁用账号过滤（DailyRunner.BuildPlan 纯逻辑） ─────────────
    // 不执行任何动作；每日状态/登录历史/plan.json 全部写在独立临时目录
    // （tmpRoot 下），不碰项目 out\、真实 accounts.json 或任何外部进程。

    private static void RunPlanFilterTests(string tmpRoot)
    {
        Console.WriteLine("── DailyRunner.BuildPlan（账号禁用过滤）──");

        var root = Path.Combine(tmpRoot, "planfilter-" + Guid.NewGuid().ToString("N"));

        // 账号矩阵：A 启用 / B 禁用 / C 启用 / D 缺失配置项（按启用）/ E 与配置 id 大小写不同（Ordinal 不命中，按启用）
        var cfg = new AppConfig
        {
            Accounts = new List<AccountConfig>
            {
                new() { Id = "plan-a", Enabled = true },
                new() { Id = "plan-b", Enabled = false },
                new() { Id = "plan-c", Enabled = true },
                new() { Id = "plan-e", Enabled = false },   // 与状态行 "plan-E" 大小写不同
            },
        };
        var accounts = new List<AccountStatus>
        {
            new() { Id = "plan-a", Uid = "10001" },
            new() { Id = "plan-b", Uid = "10002" },
            new() { Id = "plan-c", Uid = "10003" },
            new() { Id = "plan-d", Uid = "10004" },   // 缺失配置项
            new() { Id = "plan-E", Uid = "10005" },   // 与配置 "plan-e" 大小写不同
        };
        var options = new BatchOptions(
            RandomizeOrder: false,
            GapMinutesMin: 5,
            GapMinutesMax: 20,
            Seed: 42,
            IgnoreTodayState: false,
            MaxGapOverride: null);

        // P1：启用+禁用混合时 Accounts 仅含启用；禁用单独列入 SkippedDisabled
        var plan = DailyRunner.BuildPlan(root, accounts, cfg, options);
        Check("P1a Accounts 仅含启用账号", PlanIds(plan) == "plan-a,plan-c,plan-d,plan-E",
            $"实际 {PlanIds(plan)}");
        Check("P1b 禁用账号单独列入 SkippedDisabled",
            plan.SkippedDisabled.SequenceEqual(new[] { "plan-b" }),
            $"实际 [{string.Join(",", plan.SkippedDisabled)}]");
        Check("P1c 禁用不混入 SkippedToday", !plan.SkippedToday.Contains("plan-b"));
        Check("P1d 禁用不混入 SkippedInterval", !plan.SkippedInterval.Contains("plan-b"));
        Check("P1e N-1 间隔只按启用账号生成（4 启用 → 3 个间隔）",
            plan.Gaps.Count == 3 && plan.Gaps.Count == plan.Accounts.Count - 1,
            $"实际 gaps={plan.Gaps.Count}, accounts={plan.Accounts.Count}");
        Check("P1f plan.Order 只含实际执行账号", plan.Order == "plan-a,plan-c,plan-d,plan-E",
            $"实际 {plan.Order}");
        Check("P1g 缺失配置项按启用处理", plan.Accounts.Any(a => a.Id == "plan-d"));
        Check("P1h id 对照 Ordinal：大小写不同不视为禁用", plan.Accounts.Any(a => a.Id == "plan-E"));

        // P2：「今天已跑」过滤不回归；禁用+今天已跑 只记 SkippedDisabled
        DailyRunner.AddDoneState(root, DateTime.Now.ToString("yyyyMMdd"), "plan-c");
        DailyRunner.AddDoneState(root, DateTime.Now.ToString("yyyyMMdd"), "plan-b");
        var plan2 = DailyRunner.BuildPlan(root, accounts, cfg, options);
        Check("P2a 今天已跑的启用账号进 SkippedToday",
            plan2.SkippedToday.SequenceEqual(new[] { "plan-c" }),
            $"实际 [{string.Join(",", plan2.SkippedToday)}]");
        Check("P2b 禁用+今天已跑 只记 SkippedDisabled（不混入 SkippedToday）",
            plan2.SkippedDisabled.SequenceEqual(new[] { "plan-b" }) && !plan2.SkippedToday.Contains("plan-b"),
            $"实际 disabled=[{string.Join(",", plan2.SkippedDisabled)}] today=[{string.Join(",", plan2.SkippedToday)}]");
        Check("P2c Accounts 同时排除禁用与今天已跑", PlanIds(plan2) == "plan-a,plan-d,plan-E",
            $"实际 {PlanIds(plan2)}");

        // P3：16h 登录间隔过滤不回归；禁用+间隔不足 只记 SkippedDisabled
        LoginHistoryService.RecordLogin(root, "plan-a", DateTimeOffset.Now.AddHours(-1), "test");
        LoginHistoryService.RecordLogin(root, "plan-b", DateTimeOffset.Now.AddHours(-1), "test");
        var plan3 = DailyRunner.BuildPlan(root, accounts, cfg, options);
        Check("P3a 间隔不足的启用账号进 SkippedInterval",
            plan3.SkippedInterval.SequenceEqual(new[] { "plan-a" }),
            $"实际 [{string.Join(",", plan3.SkippedInterval)}]");
        Check("P3b 禁用+间隔不足 只记 SkippedDisabled（不混入 SkippedInterval）",
            plan3.SkippedDisabled.SequenceEqual(new[] { "plan-b" }) && !plan3.SkippedInterval.Contains("plan-b"),
            $"实际 disabled=[{string.Join(",", plan3.SkippedDisabled)}] interval=[{string.Join(",", plan3.SkippedInterval)}]");
        Check("P3c 三分类互斥：禁用不进今日/间隔",
            !plan3.SkippedToday.Contains("plan-b") && !plan3.SkippedInterval.Contains("plan-b"));
        Check("P3d Accounts=剩余启用账号", PlanIds(plan3) == "plan-d,plan-E", $"实际 {PlanIds(plan3)}");

        LoginHistoryService.SetInterval(root, hours: 10);
        var paused = LoginHistoryService.SetInterval(root, enabled: false);
        Check("I1 关闭间隔保留小时数及历史", !paused.IntervalEnabled && paused.MinIntervalHours == 10 &&
            paused.LastLogin.Count == 2 && LoginHistoryService.Check(paused, "plan-a", DateTimeOffset.Now).EarliestNext == null);
        var noInterval = DailyRunner.BuildPlan(root, accounts, cfg, options);
        Check("I2 关闭间隔仍保留每日去重和禁用账号过滤", PlanIds(noInterval) == "plan-a,plan-d,plan-E" &&
            noInterval.SkippedInterval.Count == 0 && noInterval.SkippedToday.Contains("plan-c") &&
            noInterval.SkippedDisabled.Contains("plan-b"));
        LoginHistoryService.RecordLogin(root, "plan-a", DateTimeOffset.Now, "scheduled");
        Check("I3 关闭时仍记录登录且设置可重载", !LoginHistoryService.Load(root).IntervalEnabled &&
            LoginHistoryService.Load(root).LastLogin["plan-a"].Source == "scheduled");
        LoginHistoryService.SetInterval(root, enabled: true);
        Check("I4 重新开启立即恢复限制", DailyRunner.BuildPlan(root, accounts, cfg, options).SkippedInterval.Contains("plan-a"));
        // P4：洗牌/间隔只作用于启用账号，同种子可复现
        var optRand = options with { RandomizeOrder = true, IgnoreTodayState = true, ForceLoginInterval = true };
        var p4a = DailyRunner.BuildPlan(root, accounts, cfg, optRand);
        var p4b = DailyRunner.BuildPlan(root, accounts, cfg, optRand);
        Check("P4a 同种子计划可复现（顺序+间隔）",
            p4a.Order == p4b.Order && p4a.Gaps.SequenceEqual(p4b.Gaps),
            $"实际 {p4a.Order} / {p4b.Order}");
        Check("P4b 洗牌结果仍只含启用账号",
            p4a.Order.Split(',').OrderBy(x => x, StringComparer.Ordinal)
                .SequenceEqual(new[] { "plan-a", "plan-c", "plan-d", "plan-E" }
                    .OrderBy(x => x, StringComparer.Ordinal)),
            $"实际 {p4a.Order}");
        Check("P4c 间隔数 = 启用账号数 - 1", p4a.Gaps.Count == 3, $"实际 {p4a.Gaps.Count}");
        Check("P4d --force-today 不绕过禁用过滤", p4a.SkippedDisabled.SequenceEqual(new[] { "plan-b" }),
            $"实际 [{string.Join(",", p4a.SkippedDisabled)}]");

        // P5：全禁用 / 空列表
        var cfgAllOff = new AppConfig
        {
            Accounts = new List<AccountConfig> { new() { Id = "plan-a", Enabled = false } },
        };
        var p5 = DailyRunner.BuildPlan(root, new List<AccountStatus> { new() { Id = "plan-a" } }, cfgAllOff, options);
        Check("P5a 全禁用时 Accounts 为空", p5.Accounts.Count == 0);
        Check("P5b 全禁用只进 SkippedDisabled（今日/间隔为空）",
            p5.SkippedDisabled.SequenceEqual(new[] { "plan-a" }) &&
            p5.SkippedToday.Count == 0 && p5.SkippedInterval.Count == 0,
            $"实际 disabled=[{string.Join(",", p5.SkippedDisabled)}] today={p5.SkippedToday.Count} interval={p5.SkippedInterval.Count}");
        var p5c = DailyRunner.BuildPlan(root, new List<AccountStatus>(), cfg, options);
        Check("P5c 空账号列表计划为空且三分类为空",
            p5c.Accounts.Count == 0 && p5c.SkippedDisabled.Count == 0 &&
            p5c.SkippedToday.Count == 0 && p5c.SkippedInterval.Count == 0);

        // P6：plan.json 兼容——新增 skippedDisabled 为 camelCase，旧字段不变
        var planPath = Path.Combine(root, "out", "plan-test.json");
        DailyRunner.WritePlanFile(planPath, p4a);
        var json = File.ReadAllText(planPath);
        Check("P6a plan.json 含 camelCase skippedDisabled",
            json.Contains("\"skippedDisabled\"", StringComparison.Ordinal), "实际未找到 skippedDisabled");
        Check("P6b plan.json 旧字段名不变",
            json.Contains("\"skippedToday\"", StringComparison.Ordinal) &&
            json.Contains("\"skippedInterval\"", StringComparison.Ordinal) &&
            json.Contains("\"accounts\"", StringComparison.Ordinal));
    }

    private static string PlanIds(DailyPlan plan)
        => string.Join(",", plan.Accounts.Select(a => a.Id));

    // ── 第 8 项：每日状态 JSON 跨编排器兼容（ReadDoneState / AddDoneState） ──────
    // 只用 tmpRoot 下独立临时目录写 out\state\<yyyyMMdd>.json，跑完随 tmpRoot 一起删，
    // 绝不触碰项目 out\state；覆盖旧 Run-MultiDaily.ps1 裸字符串历史格式、标准数组、
    // 损坏 JSON 的原有语义（按没跑过→空表，勿把损坏当成功）与「新写入始终数组」。

    private static void RunDoneStateTests(string tmpRoot)
    {
        Console.WriteLine("── DailyRunner.ReadDoneState / AddDoneState（状态 JSON 兼容）──");

        var root = Path.Combine(tmpRoot, "donestate-" + Guid.NewGuid().ToString("N"));
        var stateDir = Path.Combine(root, "out", "state");
        var dayKey = DateTime.Now.ToString("yyyyMMdd");
        var dayFile = Path.Combine(stateDir, dayKey + ".json");
        Directory.CreateDirectory(stateDir);
        void WriteState(string content) => File.WriteAllText(dayFile, content, new UTF8Encoding(false));

        // D1：旧 Run-MultiDaily.ps1 单账号裸字符串历史格式（"A" 而不是 ["A"]）→ 按一个已完成 id 读取
        WriteState("\"A\"\n");
        var d1 = DailyRunner.ReadDoneState(root, dayKey);
        Check("D1a 旧裸字符串 \"A\" → [\"A\"]",
            d1.SequenceEqual(new[] { "A" }), $"实际 [{string.Join(",", d1)}]");

        // D1b：空文件 → 空表（原有语义不变）
        WriteState("");
        Check("D1b 空文件 → 空表", DailyRunner.ReadDoneState(root, dayKey).Count == 0);

        // D2：标准单元素数组 ["A"]
        WriteState("[\"A\"]");
        var d2 = DailyRunner.ReadDoneState(root, dayKey);
        Check("D2 [\"A\"] → [\"A\"]", d2.SequenceEqual(new[] { "A" }), $"实际 [{string.Join(",", d2)}]");

        // D3：标准多元素数组 ["A","B"]
        WriteState("[\"A\",\"B\"]");
        var d3 = DailyRunner.ReadDoneState(root, dayKey);
        Check("D3 [\"A\",\"B\"] → [\"A\",\"B\"]",
            d3.SequenceEqual(new[] { "A", "B" }), $"实际 [{string.Join(",", d3)}]");

        // D4：损坏 JSON —— 原有语义：按「没跑过」返回空表，不抛异常、绝不当成功（勿把损坏当成功）
        WriteState("{ 这不是合法 JSON");
        List<string>? d4;
        var d4Err = "无";
        try { d4 = DailyRunner.ReadDoneState(root, dayKey); }
        catch (Exception ex) { d4 = null; d4Err = ex.GetType().Name; }
        Check("D4a 损坏 JSON 不抛异常", d4 is not null, $"抛出 {d4Err}");
        Check("D4b 损坏 JSON → 空表（按没跑过，不当成功）",
            d4 is not null && d4.Count == 0,
            $"实际 {(d4 is null ? "null" : $"[{string.Join(",", d4)}]")}");

        // D5：新写入始终是 JSON 数组（AddDoneState 单 id 也写 ["A"]，不回退旧裸字符串）
        File.Delete(dayFile);
        DailyRunner.AddDoneState(root, dayKey, "A");
        var raw1 = File.ReadAllText(dayFile).Trim();
        Check("D5a 单 id 新写入是 JSON 数组（非裸字符串）", raw1.StartsWith('['),
            $"实际 {raw1.Replace("\n", " ")}");
        Check("D5b 回读=[\"A\"]", DailyRunner.ReadDoneState(root, dayKey).SequenceEqual(new[] { "A" }),
            $"实际 {raw1.Replace("\n", " ")}");
        DailyRunner.AddDoneState(root, dayKey, "A");   // 幂等：重复 id 不追加
        DailyRunner.AddDoneState(root, dayKey, "B");
        Check("D5c 幂等追加后=[\"A\",\"B\"]",
            DailyRunner.ReadDoneState(root, dayKey).SequenceEqual(new[] { "A", "B" }),
            $"实际 [{string.Join(",", DailyRunner.ReadDoneState(root, dayKey))}]");

        // D6：旧裸字符串文件上 AddDoneState → 重写为数组且旧 id 不丢（修复单向断裂）
        WriteState("\"A\"");
        DailyRunner.AddDoneState(root, dayKey, "B");
        var raw2 = File.ReadAllText(dayFile).Trim();
        Check("D6a 旧裸文件追加后重写为数组", raw2.StartsWith('['), $"实际 {raw2.Replace("\n", " ")}");
        Check("D6b 旧 id 不丢（[\"A\",\"B\"]）",
            DailyRunner.ReadDoneState(root, dayKey).SequenceEqual(new[] { "A", "B" }),
            $"实际 [{string.Join(",", DailyRunner.ReadDoneState(root, dayKey))}]");

        // D7：损坏文件上 AddDoneState —— 不抛，按「没跑过」重新落盘为数组
        WriteState("{ 这不是合法 JSON");
        var d7Err = "无";
        try { DailyRunner.AddDoneState(root, dayKey, "A"); }
        catch (Exception ex) { d7Err = ex.GetType().Name; }
        var raw3 = File.ReadAllText(dayFile).Trim();
        Check("D7a 损坏文件上 AddDoneState 不抛", d7Err == "无", $"抛出 {d7Err}");
        Check("D7b 重写为数组 [\"A\"]",
            DailyRunner.ReadDoneState(root, dayKey).SequenceEqual(new[] { "A" }),
            $"实际 {raw3.Replace("\n", " ")}");
    }

    // ── QQ 推送文案样例（账号 ID 已按要求打码） ───────────────────────

    private static void RunQqBuilderDemo()
    {
        Console.WriteLine("── QqNotifyBuilder 输出样例（账号 ID 已打码，无凭证内容） ──");

        var batch = new BatchReport
        {
            RunId = "20261209-120000",
            TotalMinutes = 96.5,
            Reports = new List<RunReport>
            {
                new()
                {
                    AccountId = "1310xxxxx", Uid = "187246045", Result = "success",
                    DailyReward = NewDr(DailyRewardState.Completed, "今日奖励已领取"),
                    DailyRewardText = "已领取",
                },
                new()
                {
                    AccountId = "13107", Uid = "187246045", Result = "failed",
                    FailureReason = "每日奖励未领取（BGI 日志：未领取，请手动检查）",
                    DailyReward = NewDr(DailyRewardState.NotClaimed, "未领取，请手动检查"),
                    DailyRewardText = "未领取",
                },
                new()
                {
                    AccountId = "1310xxb", Uid = "100234567", Result = "failed",
                    FailureReason = "BetterGI 超时（61.0 分钟）；每日奖励未完成：与凯瑟琳对话失败",
                    DailyReward = NewDr(DailyRewardState.Error, "与凯瑟琳对话失败"),
                    DailyRewardText = "报错：与凯瑟琳对话失败",
                },
                new()
                {
                    AccountId = "1310xxc", Uid = "100765432", Result = "failed",
                    FailureReason = "每日奖励任务被跳过：一条龙「一条龙A」未启用「领取每日奖励」",
                    DailyReward = new DailyRewardResult
                    {
                        State = DailyRewardState.Skipped, TaskEnabled = false,
                        Detail = "一条龙「一条龙A」未启用「领取每日奖励」",
                    },
                    DailyRewardText = "跳过（一条龙「一条龙A」未启用「领取每日奖励」）",
                },
                new()
                {
                    AccountId = "1310xxd", Uid = "100111222", Result = "success",
                    DailyReward = null, DailyRewardText = "未执行",
                },
            },
        };
        batch.Success = batch.Reports.Count(r => r.Result == "success");
        batch.Partial = batch.Reports.Count(r => r.Result == "partial");
        batch.Failed = batch.Reports.Count(r => r.Result == "failed");
        batch.Skipped = batch.Reports.Count(r => r.Result is "skipped" or "cancelled");

        Console.WriteLine("【单账号推送】");
        Console.WriteLine(QqNotifyBuilder.BuildAccountText(batch.Reports[0]));
        Console.WriteLine();
        Console.WriteLine("【批次推送】");
        Console.WriteLine(QqNotifyBuilder.BuildBatchText(batch));
        Console.WriteLine();

        var text = QqNotifyBuilder.BuildBatchText(batch);
        // 计数口径：已领取=Completed；未领取=NotClaimed+Error；跳过=Skipped+未判定；未知=Unknown
        Check("6a 批次含每日奖励总计行", text.Contains("📅 每日奖励：已领取 1 / 未领取 2 / 跳过 2 / 未知 0"),
            "实际总计行不匹配");
        Check("6b 账号行含每日奖励结果", text.Contains("：成功 · 每日奖励 已领取") &&
            text.Contains("：失败 · 每日奖励 未领取（请手动检查）"));
        Check("6c 失败原因保留（超时+报错）", text.Contains("BetterGI 超时（61.0 分钟）；每日奖励未完成：与凯瑟琳对话失败"));
    }

    // ── QQ 配置校验 / 错误码翻译抽查 ────────────────────────────────

    private static void RunQqSettingsTests()
    {
        Console.WriteLine("── QqNotifySettings.Validate / QqNotifyService.ExplainError ──");

        var empty = new QqNotifySettings();
        var (ok1, e1) = empty.Validate();
        Check("7a 未填配置校验失败", !ok1 && e1 is not null && e1.Contains("AppId"), $"实际 {e1}");

        var groupNo = new QqNotifySettings { AppId = "102000000", ClientSecret = "secret", GroupOpenId = "187246045" };
        var (ok2, e2) = groupNo.Validate();
        Check("7b 纯数字 GroupOpenId 提示像群号", !ok2 && e2 is not null &&
            e2.Contains("像是 QQ 群号，不是 openid"), $"实际 {e2}");

        var good = new QqNotifySettings { AppId = "102000000", ClientSecret = "secret", GroupOpenId = "E7391C4C-AAAA-BBBB-CCCC-0123456789AB" };
        var (ok3, e3) = good.Validate();
        Check("7c 正常配置通过", ok3 && e3 is null, $"实际 {e3}");

        Check("8a 100016 翻译", QqNotifyService.ExplainError(100016, 200, "") == "AppSecret 无效（可能已被重置，请到 q.qq.com 重新获取）");
        Check("8b 11255 翻译", QqNotifyService.ExplainError(11255, 200, "") == "群 openid 与 AppId 不匹配，或填了 QQ 群号（应填管理端绑定群后获得的 openid）");
        Check("8c 40011028 翻译", QqNotifyService.ExplainError(40011028, 200, "") == "群 openid 与 AppId 不匹配，或填了 QQ 群号（应填管理端绑定群后获得的 openid）");
        Check("8d 11244 翻译", QqNotifyService.ExplainError(11244, 200, "") == "群不存在或机器人不在该群中");
        Check("8e 22009 翻译", QqNotifyService.ExplainError(22009, 200, "") == "消息被限流，请稍后再试");
        Check("8f 30401 翻译", QqNotifyService.ExplainError(30401, 200, "") == "参数问题（code=30401）");
        Check("8g 400 系列翻译", QqNotifyService.ExplainError(400, 200, "") == "参数问题（code=400）");
        var unknown = QqNotifyService.ExplainError(999999, 502, new string('x', 400));
        Check("8h 未知码带 HTTP+前300字", unknown.Contains("code=999999") && unknown.Contains("HTTP 502") &&
            unknown.Contains(new string('x', 300)) && !unknown.Contains(new string('x', 301)), $"实际 {unknown[..60]}…");
    }

    // ── SecretStore：DPAPI(CurrentUser) 安全存储（阶段D） ──────────────
    // 全部用临时目录（tmpRoot 下独立子目录，跑完随 tmpRoot 一起删），
    // 密钥一律用下述「测试假值」，绝不用真实 AppSecret；输出只报长度/是否一致，不打印值。

    /// <summary>测试假值（非真实 AppSecret），仅用于断言往返一致性。</summary>
    private const string FakeSecret = "test-secret-1234567890";

    private static void RunSecretStoreTests(string tmpRoot)
    {
        Console.WriteLine("── SecretStore（DPAPI CurrentUser 安全存储）──");

        var root = Path.Combine(tmpRoot, "secretstore-main-" + Guid.NewGuid().ToString("N"));
        var secretsDir = Path.Combine(root, "out", "secrets");
        var secretFile = Path.Combine(secretsDir, "qq-clientsecret.bin");

        // S1 Save→Load 往返一致（假值，非真实密钥）
        SecretStore.SaveQqSecret(root, FakeSecret);
        var loaded = SecretStore.LoadQqSecret(root);
        Check("S1a Save→Load 往返一致", loaded == FakeSecret,
            $"实际 {(loaded is null ? "null" : $"有值（长度 {loaded.Length}）")}，期望有值（长度 {FakeSecret.Length}）");
        Check("S1b 密文落在 out\\secrets\\qq-clientsecret.bin", File.Exists(secretFile), $"实际 {secretFile}");
        Check("S1c 原子写无临时文件残留", Directory.GetFiles(secretsDir, "*.tmp-*").Length == 0);

        // S2 覆盖保存后回读最新值
        SecretStore.SaveQqSecret(root, FakeSecret + "-v2");
        Check("S2 覆盖保存后回读最新值", SecretStore.LoadQqSecret(root) == FakeSecret + "-v2");

        // S3 Delete 后 Load 返回 null；重复 Delete 幂等
        SecretStore.DeleteQqSecret(root);
        Check("S3a Delete 后 Load 返回 null", SecretStore.LoadQqSecret(root) is null);
        Check("S3b 重复 Delete 幂等（返回 true 不抛）", SecretStore.DeleteQqSecret(root));

        // S4 不存在返回 null
        Check("S4 文件不存在时 Load 返回 null",
            SecretStore.LoadQqSecret(Path.Combine(tmpRoot, "secretstore-absent-" + Guid.NewGuid().ToString("N"))) is null);

        // S5 损坏文件：Load 返回 null 不抛
        var rootBad = Path.Combine(tmpRoot, "secretstore-broken-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(rootBad, "out", "secrets"));
        File.WriteAllBytes(Path.Combine(rootBad, "out", "secrets", "qq-clientsecret.bin"),
            new byte[] { 0x00, 0x11, 0x22, 0x33, 0x44, 0x55 });
        string? bad;
        try { bad = SecretStore.LoadQqSecret(rootBad); }
        catch (Exception ex) { bad = "THROWN:" + ex.GetType().Name; }
        Check("S5 损坏文件 Load 返回 null 且不抛", bad is null, $"实际 {(bad is null ? "null" : bad)}");

        // S6 Resolve：字段空但有存储 → 补全（且不改原对象）；字段非空 → 不覆盖
        SecretStore.SaveQqSecret(root, FakeSecret);
        var emptyField = new QqNotifySettings { AppId = "102000000", GroupOpenId = "E7391C4C-AAAA-BBBB-CCCC-0123456789AB" };
        var r1 = SecretStore.Resolve(root, emptyField);
        Check("S6a 字段空时 Resolve 从安全存储补全", r1.ClientSecret == FakeSecret,
            $"实际长度 {r1.ClientSecret.Length}，期望 {FakeSecret.Length}");
        Check("S6b Resolve 不改原对象", emptyField.ClientSecret == "");
        var filled = new QqNotifySettings { ClientSecret = "keep-existing-value" };
        var r2 = SecretStore.Resolve(root, filled);
        Check("S6c 字段非空时 Resolve 不覆盖", r2.ClientSecret == "keep-existing-value");

        // S7 迁移：明文 → 加密存储 + 回读校验通过后清内存明文
        var rootMig = Path.Combine(tmpRoot, "secretstore-migrate-" + Guid.NewGuid().ToString("N"));
        var qq = new QqNotifySettings
        {
            AppId = "102000000",
            ClientSecret = FakeSecret,
            GroupOpenId = "E7391C4C-AAAA-BBBB-CCCC-0123456789AB",
        };
        var (migOk, migErr) = SecretStore.MigrateFromPlaintext(rootMig, qq);
        Check("S7a 迁移成功", migOk && migErr is null, $"实际 Ok={migOk} Err={migErr ?? "无"}");
        Check("S7b 迁移后内存字段已清空（去明文）", qq.ClientSecret == "");
        Check("S7c 迁移后安全存储回读=原明文", SecretStore.LoadQqSecret(rootMig) == FakeSecret);

        // S8 迁移失败（写入被阻断）→ 保留明文 + 返回原因，绝不丢数据
        var rootBlocked = Path.Combine(tmpRoot, "secretstore-blocked-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(rootBlocked, "out"));
        File.WriteAllText(Path.Combine(rootBlocked, "out", "secrets"), "占位文件：使密钥目录无法创建");
        var qq2 = new QqNotifySettings { ClientSecret = FakeSecret };
        var (migOk2, migErr2) = SecretStore.MigrateFromPlaintext(rootBlocked, qq2);
        Check("S8a 迁移失败返回原因", !migOk2 && migErr2 is not null, $"实际 Ok={migOk2} Err={(migErr2 is null ? "无" : "有")}");
        Check("S8b 失败时保留明文（绝不丢数据）", qq2.ClientSecret == FakeSecret);

        // S9 无明文时迁移是安全 no-op
        var qq3 = new QqNotifySettings();
        var (migOk3, _) = SecretStore.MigrateFromPlaintext(root, qq3);
        Check("S9 无明文迁移 no-op 成功", migOk3 && qq3.ClientSecret == "");
    }

    // ── 第 3 项：UID 明确不符判定（LoginIdentity 纯逻辑） ─────────────
    // 纯字符串判定，无 IO/进程/游戏/注册表/网络；helper 为 internal，
    // 经 core 的 InternalsVisibleTo(GenshinMulti.CoreTests) 可见，公共面不变。

    private static void RunLoginIdentityTests()
    {
        Console.WriteLine("── LoginIdentity.IsExplicitUidMismatch（UID 明确不符判定）──");

        // I1：InWorld 且实际 UID 与目标一致 → 不是错号
        Check("I1 InWorld UID 一致→非错号",
            !LoginIdentity.IsExplicitUidMismatch("InWorld", "100000001", "100000001"));

        // I2：InWorld 且实际 UID 非空与目标不同 → 明确错号（禁接管、直接 failed）
        Check("I2 InWorld UID 不同→明确错号",
            LoginIdentity.IsExplicitUidMismatch("InWorld", "100000002", "100000001"));

        // I3：InWorld 但实际 UID 读取为空/null → UID 未知，不错判错号（维持既有接管语义）
        Check("I3 InWorld FinalUid 空→UID 未知不算错号",
            !LoginIdentity.IsExplicitUidMismatch("InWorld", "", "100000001"));
        Check("I3b InWorld FinalUid null→UID 未知不算错号",
            !LoginIdentity.IsExplicitUidMismatch("InWorld", null, "100000001"));

        // I4：非 InWorld（卡在开门页/加载页等）即使读到不同 UID 也不判身份错号
        Check("I4 非 InWorld 不判错号",
            !LoginIdentity.IsExplicitUidMismatch("GatePage", "100000002", "100000001"));

        // I5：LoginForm（凭证失效）走原路径，不判身份错号
        Check("I5 LoginForm 不判错号",
            !LoginIdentity.IsExplicitUidMismatch("LoginForm", "100000002", "100000001"));

        // I6：目标 UID 空 → 无法断言明确不符
        Check("I6 目标 UID 空→不算明确不符",
            !LoginIdentity.IsExplicitUidMismatch("InWorld", "100000002", ""));

        // I7：stage 大小写不敏感（PS 侧固定返回 'InWorld'，防御性断言）
        Check("I7 stage 大小写不敏感",
            LoginIdentity.IsExplicitUidMismatch("inworld", "100000002", "100000001"));
    }

    // ── 第 4 项：快照名合法性与跨账号唯一性（SnapshotNameRules 纯逻辑） ──────
    // 纯字符串比较，无 IO/配置/快照文件/游戏/网络；helper 为 internal，
    // 经 core 的 InternalsVisibleTo(GenshinMulti.CoreTests) 可见，公共面不变。
    // 合法性契约 = lib/GenshinCred.psm1 New-GenshinCredSnapshot -Name 的 ^[A-Za-z0-9_.-]+$。

    private static void RunSnapshotNameTests()
    {
        Console.WriteLine("── SnapshotNameRules（快照名合法性/默认名/跨账号唯一性）──");

        // N1：合法 ASCII（旧默认格式、默认内部名、分隔符混合）
        Check("N1a 合法：A_103654271（旧默认格式）", SnapshotNameRules.IsValid("A_103654271"));
        Check("N1b 合法：account_100000001（默认内部名）", SnapshotNameRules.IsValid("account_100000001"));
        Check("N1c 合法：点/短横线/下划线混合 a.b-c_d", SnapshotNameRules.IsValid("a.b-c_d"));
        Check("N1d 合法：单字符与全数字", SnapshotNameRules.IsValid("x") && SnapshotNameRules.IsValid("12345"));

        // N2：非法拒绝（中文、空、空格、路径分隔符、全角）
        Check("N2a 中文拒绝：小明_100000001", !SnapshotNameRules.IsValid("小明_100000001"));
        Check("N2b 纯中文拒绝：自测快照", !SnapshotNameRules.IsValid("自测快照"));
        Check("N2c 空/null 拒绝", !SnapshotNameRules.IsValid("") && !SnapshotNameRules.IsValid(null));
        Check("N2d 空格拒绝：snap 1", !SnapshotNameRules.IsValid("snap 1"));
        Check("N2e 路径分隔符拒绝：a/b 与 a\\b",
            !SnapshotNameRules.IsValid("a/b") && !SnapshotNameRules.IsValid("a\\b"));
        Check("N2f 全角字符拒绝：Ａ_1 与 １２３",
            !SnapshotNameRules.IsValid("Ａ_1") && !SnapshotNameRules.IsValid("１２３"));

        // N3：默认名（留空时）——合法旧名保持；中文代号走稳定 ASCII，不随机/不转拼音
        Check("N3a 旧默认保持：A+103654271 → A_103654271",
            SnapshotNameRules.DefaultFor("A", "103654271") == "A_103654271");
        Check("N3b 合法旧默认含分隔符保持：A.B-C+103654271 → A.B-C_103654271",
            SnapshotNameRules.DefaultFor("A.B-C", "103654271") == "A.B-C_103654271");
        Check("N3c 中文代号默认 ASCII：小明+100000001 → account_100000001",
            SnapshotNameRules.DefaultFor("小明", "100000001") == "account_100000001");
        Check("N3d 默认名始终合法（中文代号/分隔符代号）",
            SnapshotNameRules.IsValid(SnapshotNameRules.DefaultFor("小明", "100000001")) &&
            SnapshotNameRules.IsValid(SnapshotNameRules.DefaultFor("A.B-C", "103654271")));

        // N4：跨账号唯一性（Windows 文件名口径 OrdinalIgnoreCase；自更新不误判）
        var accounts = new List<AccountConfig>
        {
            new() { Id = "甲", Uid = "100000001", Snapshot = "snap_a" },
            new() { Id = "乙", Uid = "100000002", Snapshot = "snap_b" },
        };
        Check("N4a 同快照名拒绝：snap_a 撞 甲",
            SnapshotNameRules.FindDuplicate(accounts, "snap_a", null)?.Id == "甲");
        Check("N4b 不同名通过：snap_c 无冲突",
            SnapshotNameRules.FindDuplicate(accounts, "snap_c", null) is null);
        Check("N4c 自更新不误判：excludeId=甲 时 snap_a 不算冲突",
            SnapshotNameRules.FindDuplicate(accounts, "snap_a", "甲") is null);
        Check("N4d Windows 大小写冲突：SNAP_A 仍撞 甲",
            SnapshotNameRules.FindDuplicate(accounts, "SNAP_A", null)?.Id == "甲");
        Check("N4e 自更新仅大小写变化不误判：SNAP_A excludeId=甲 通过",
            SnapshotNameRules.FindDuplicate(accounts, "SNAP_A", "甲") is null);
        Check("N4f 他人大小写变体仍冲突：SNAP_A excludeId=乙 仍撞 甲",
            SnapshotNameRules.FindDuplicate(accounts, "SNAP_A", "乙")?.Id == "甲");
    }

    // ── 第 7 项：BGI 接管失败清理判定（BgiTakeoverCleanup 纯逻辑） ──────
    // 纯布尔组合，无 IO/进程/游戏/网络；helper 为 internal，
    // 经 core 的 InternalsVisibleTo(GenshinMulti.CoreTests) 可见，公共面不变。

    private static void RunBgiTakeoverCleanupTests()
    {
        Console.WriteLine("── BgiTakeoverCleanup.ShouldCleanupAfterFailedTakeover（接管失败只清本轮 BGI）──");

        // C1：本轮实际尝试启动且启动前没有 BGI → 一定是本轮拉起的实例，失败收尾清理
        Check("C1 本轮启动且接管前无 BGI→清理",
            BgiTakeoverCleanup.ShouldCleanupAfterFailedTakeover(true, false));

        // C2：接管前已有用户自己的 BGI（单实例下只是触发它跑一条龙）→ 绝不擅关
        Check("C2 接管前已有 BGI→不擅关",
            !BgiTakeoverCleanup.ShouldCleanupAfterFailedTakeover(true, true));

        // C3：未尝试启动（BetterGI.exe 不存在等）→ 不清理
        Check("C3 未尝试启动→不清理",
            !BgiTakeoverCleanup.ShouldCleanupAfterFailedTakeover(false, false));

        // C4：未尝试启动且已有 BGI → 不清理（credExpired/identityMismatch 不进接管的等价情形）
        Check("C4 未尝试启动且已有 BGI→不清理",
            !BgiTakeoverCleanup.ShouldCleanupAfterFailedTakeover(false, true));
    }

    // ── 工具 ───────────────────────────────────────────────────────

    private static DailyRewardResult NewDr(DailyRewardState state, string detail) => new()
    {
        State = state, TaskEnabled = true, Detail = detail,
    };

    private static string MakeBgiRoot(string tmpRoot, string dirName, string oneDragonName, string json)
    {
        var root = Path.Combine(tmpRoot, dirName);
        var dir = Path.Combine(root, "User", "OneDragon");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, oneDragonName + ".json"), json, new UTF8Encoding(false));
        return root;
    }

    private static List<string> Lines(string block)
        => block.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd('\r')).ToList();

    private static void RunSwitchTests(string tmpRoot)
    {
        var root = Path.Combine(tmpRoot, "switch");
        Directory.CreateDirectory(Path.Combine(root, "out"));
        File.WriteAllText(LoginHistoryService.Path(root), """{"MinIntervalHours":12,"LastLogin":{}}""");
        Check("I5 老版本配置默认开启", LoginHistoryService.Load(root).IntervalEnabled);
        Parallel.Invoke(
            () => LoginHistoryService.SetInterval(root, enabled: false),
            () => LoginHistoryService.SetInterval(root, hours: 8),
            () => LoginHistoryService.RecordLogin(root, "A", DateTimeOffset.Now, "test"));
        var history = LoginHistoryService.Load(root);
        Check("I6 并发修改不覆盖其他设置和历史", !history.IntervalEnabled && history.MinIntervalHours == 8 &&
            history.LastLogin.ContainsKey("A"));
        File.WriteAllText(LoginHistoryService.Path(root), "{broken");
        bool failed = false;
        try { LoginHistoryService.SetInterval(root, enabled: false); }
        catch (InvalidDataException) { failed = true; }
        Check("I7 读取错误时拒绝覆盖原文件", failed && File.ReadAllText(LoginHistoryService.Path(root)) == "{broken");

        // 仅创建内存中的任务定义，不写入任务计划程序。
        var sid = StartupService.UserSid();
        var exe = Path.Combine(root, "路径 含空格", "GenshinMulti.App.exe");
        var definition = StartupService.Definition(exe, sid);
        Check("S-启动1 登录当前用户后只打开助手", StartupService.Matches(definition, exe, sid));
        Check("S-启动2 不接管其他安装目录", !StartupService.Matches(definition, exe + ".old", sid));
        static (bool? Enabled, bool Mismatched) ReadStartupStateSafe()
        {
            try { return (StartupService.State(), false); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("同名启动项与当前安装不匹配", StringComparison.Ordinal))
            { return (null, true); }
        }
        var before = ReadStartupStateSafe();
        Check("S-启动4 只读查询不创建启动项（已装其他目录时正确触发防接管保护）", before == ReadStartupStateSafe());
        dynamic d = definition;
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        const int ValidateOnly = 1;
        scheduler.GetFolder(@"\").RegisterTaskDefinition("GenshinMulti-Check-" + Guid.NewGuid().ToString("N"),
            definition, ValidateOnly, sid, null, 3, null);
        Check("S-启动5 Windows 校验任务定义通过，未注册任务", before == ReadStartupStateSafe());
        Check("S-启动6 登录动作仅携带托盘参数",
            (string)d.Actions.Item(1).Arguments == "--startup-tray" && StartupService.StartsInTray(["--startup-tray"]));
        Check("S-启动7 手动启动与定时日常不走托盘入口",
            !StartupService.StartsInTray([]) && !StartupService.StartsInTray(["--run", "all", "--scheduled"]) &&
            !StartupService.StartsInTray(["--startup-tray", "--no-tray"]));
        d.Actions.Item(1).Arguments = "";
        Check("S-启动8 仍识别 0.2.3 旧任务", StartupService.Matches(definition, exe, sid));
        d.Actions.Item(1).Arguments = "--run all";
        Check("S-启动3 不把日常任务当作启动项", !StartupService.Matches(definition, exe, sid));
    }

    private static void RunHistoryTests(string tmpRoot)
    {
        var root = Path.Combine(tmpRoot, "reports");
        const string day = "20261216";
        string[] ids = ["A", "B", "C", "D"];
        void Write(string run, string id, string json)
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "out", "runs", run));
            File.WriteAllText(Path.Combine(dir.FullName, id + ".json"), json);
        }

        Check("R1 尚无报告时返回空记录", RunHistory.Latest(root, ids).Count == 0);
        Write("20261215-235959", "C", """{"result":"success"}""");
        Write(day + "-080000", "A", """{"result":"failed"}""");
        Write(day + "-080000", "B", """{"result":"partial"}""");
        Write(day + "-090000", "B", "{broken");
        Write(day + "-090000", "A", """{"accountId":"A","result":"success"}""");
        Write(day + "-090000", "D", """{"accountId":"A","result":"failed"}""");
        var latest = RunHistory.Latest(root, ids);
        Check("R2 逐账号取最新结果，坏文件回退到较早报告",
            latest["A"].Result == "success" && latest["B"].Result == "partial");
        Check("R3 兼容无账号字段的旧记录，跳过账号不符的报告",
            latest["C"].AccountId == "C" && !latest.ContainsKey("D"));
        var batch = new BatchReport
        {
            DayKey = day, RunId = day + "-083000",
            Reports = [new() { AccountId = "A", Result = "failed" }, new() { AccountId = "B", Result = "skipped" },
                       new() { AccountId = "D", Result = "skipped" }]
        };
        var today = RunHistory.Latest(root, ids, day, batch);
        Check("R4 今日记录不混入昨天的结果或被旧批次覆盖",
            today["A"].Result == "success" && !today.ContainsKey("C"));
        Check("R5 跳过提示只补充没有执行结果的账号",
            today["B"].Result == "partial" && today["D"].Result == "skipped");
        batch.RunId = day + "-100000";
        Check("R6 更新的批次结果优先", RunHistory.Latest(root, ids, day, batch)["A"].Result == "failed");
        var summary = Path.Combine(root, "lastrun.json");
        File.WriteAllText(summary, """{"AccountId":"A","Result":"success"}""", new UTF8Encoding(true));
        Check("R7 旧版单账号摘要含 BOM 和大写字段", RunHistory.ReadSummary(summary).Single?.AccountId == "A");
        File.WriteAllText(summary, """{"accountId":"B","result":"failed"}""");
        Check("R8 小写字段也可读取", RunHistory.ReadSummary(summary).Single?.Result == "failed");
        File.WriteAllText(summary, """{"reports":[{"accountId":"C","result":"partial"}]}""");
        Check("R9 读取批次摘要", RunHistory.ReadSummary(summary).Batch?.Reports.Single().AccountId == "C");
        File.WriteAllText(summary, """{"reports":[null]}""");
        Check("R10 忽略无效批次", RunHistory.ReadSummary(summary) == default);
        File.WriteAllText(summary, """{"AccountId":"","Result":"success","FailureReason":"emergency-stop"}""");
        Check("R11 历史紧急停止记录不冒充账号成功", RunHistory.ReadSummary(summary) == default);
    }

    private static void RunPersistenceTests(string tmpRoot)
    {
        var root = Directory.CreateDirectory(Path.Combine(tmpRoot, "persistence")).FullName;
        var svc = new AccountService();
        var config = new AppConfig();
        config.Game.Exe = "游戏.exe";
        svc.SaveConfig(root, config);
        var path = Path.Combine(root, "accounts.json");
        var before = File.ReadAllBytes(path);
        Check("P1 配置保留中文、版本及无 BOM 格式", before[0] == '{' &&
            Encoding.UTF8.GetString(before).Contains("游戏.exe") && svc.LoadConfig(root).Version == 2);

        bool failed = false;
        using (File.OpenRead(path))
        {
            try { svc.SaveConfig(root, new AppConfig()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
        }
        Check("P2 文件被占用时保留原配置并清理临时文件",
            failed && before.SequenceEqual(File.ReadAllBytes(path)) && Directory.GetFiles(root).Length == 1);

        const string day = "20261215";
        var now = DateTimeOffset.UtcNow;
        var ids = Enumerable.Range(0, 24).Select(i => $"test-{i}").ToArray();
        Parallel.ForEach(ids, id =>
        {
            DailyRunner.AddDoneState(root, day, id);
            LoginHistoryService.RecordLogin(root, id, now, "gui");
            DailyRunner.AddDoneState(root, day, id);
        });
        var done = DailyRunner.ReadDoneState(root, day);
        Check("P3 并发追加进度无遗漏、无重复", done.Count == ids.Length && ids.All(done.Contains));
        LoginHistoryService.RecordLogin(root, ids[0], now.AddHours(-1), "scheduled");
        var history = LoginHistoryService.Load(root);
        Check("P4 并发登录记录完整，迟到的旧记录不覆盖新时间",
            ids.All(id => history.LastLogin.TryGetValue(id, out var entry) && entry.LoginAt == now));

        var historyPath = LoginHistoryService.Path(root);
        File.WriteAllText(historyPath, "{broken");
        LoginHistoryService.RecordLogin(root, "new", now, "gui");
        var backup = Directory.GetFiles(Path.GetDirectoryName(historyPath)!, "login-history.json.bak-*");
        Check("P8 登录历史损坏时保留原件并恢复记录", backup.Length == 1 &&
            File.ReadAllText(backup[0]) == "{broken" && LoginHistoryService.Load(root).LastLogin.ContainsKey("new"));

        var dir = Directory.CreateDirectory(Path.Combine(root, "User", "OneDragon")).FullName;
        bool Allowed(string name, bool enabled, bool first = false)
        {
            var plan = new
            {
                TaskOrder = first ? new[] { "b", "a" } : new[] { "a", "b" },
                TaskEnabledList = new { a = true, b = enabled },
                TaskDefinitions = new { a = "每日委托", b = name }
            };
            File.WriteAllText(Path.Combine(dir, "test.json"), JsonSerializer.Serialize(plan));
            return svc.ValidateOneDragon(root, "test").Ok;
        }
        Check("P5 非首项也检查切号冲突", !Allowed("账户切换", true) && !Allowed("切换账号", true));
        Check("P6 跳过禁用项和无关任务", Allowed("账户切换", false) && Allowed("账户信息", true));
        Check("P7 首项切号仍被阻止", !Allowed("帐户切换", true, true));
    }

    private static void AutomationChecks(string tmp)
    {
        var dir=Directory.CreateDirectory(Path.Combine(tmp,"queue")).FullName;
        var a=new Automation{Retries=2,Slots=[new ExtraSlot("08:00",3),new ExtraSlot("12:30",2)]};
        var s=new ScheduleSettings{Enabled=true,FixedTime=true,WindowStart="10:00",RailUids=["101"],AccountIds=["b"]};
        var d=new DayRun();
        var now=DateTime.Today.AddHours(11);
        Check("开机补执行按最早时段",a.Due(s,d,now,true)?.RailOnly==true);
        d.Fired.Add("08:00");
        Check("忽略已触发的时段",a.Due(s,d,now,true)?.WindowStart=="10:00");
        a.CatchUp=false;
        Check("关闭补执行",a.Due(s,d,now,true)==null && a.Due(s,d,now,false)==null);
        Check("附加顺序与名单",a.Due(s,d,now.AddMinutes(90),false) is {RailFirst:true,BothGames:true,RailUids:["101"]});
        s.Enabled=false;
        Check("主开关关闭",a.Due(s,d,now.AddMinutes(90),false)==null);
        var row=new Outcome();
        for(int i=0;i<8;i++)if(DayRun.Eligible(row,false,DayRun.Budget(a,false,false))){DayRun.Begin(row,false);row.State="失败";}
        Check("初次加可配置重试",row.Attempts==3);
        for(int i=0;i<8;i++)if(DayRun.Eligible(row,true,1)){DayRun.Begin(row,true);row.State="失败";}
        Check("补跑最多一次",row.Repairs==1);
        d.Rows["R:101"]=row;d.Active=true;
        Automation.Save(DayRun.FileName(dir,now),d);
        var stored=DayRun.Load(dir,now);
        Check("重启仍保持次数与中断标志",stored.Active && !DayRun.Eligible(stored.Rows["R:101"],true,1));
        Check("手动补跑不级联",DayRun.Budget(a,false,true)==1);
        foreach(var state in new[]{"成功","跳过"})Check(state+"不自动重跑",!DayRun.Eligible(new Outcome{State=state},false,4) && !DayRun.Eligible(new Outcome{State=state},true,1));
        Check("未确认送达不重发",!QqDelivery.Retry("[结果未知] 超时") && QqDelivery.Retry("[未发送] TLS"));
        var config=Path.Combine(dir,"automation.json");
        Automation.Save(config,a);
        var backup=SettingsArchive.Create(dir);
        Automation.Save(config,new Automation());
        SettingsArchive.Apply(dir,backup);
        Check("配置加密恢复",Automation.Load(dir).Retries==2 && !File.ReadAllText(backup).Contains("Retries"));
        var log=Path.Combine(Directory.CreateDirectory(Path.Combine(dir,"logs")).FullName,"old.log");
        File.WriteAllText(log,"fixture");
        File.SetLastWriteTime(log,DateTime.Today.AddDays(-50));Automation.Cleanup(dir,30);
        Check("仅清理过期日志",!File.Exists(log) && File.Exists(config) && File.Exists(backup));
        var recover=Directory.CreateDirectory(Path.Combine(tmp,"recover-history")).FullName;
        var recoverRun=Directory.CreateDirectory(Path.Combine(recover,"out","runs","20261223-120535")).FullName;
        Directory.CreateDirectory(Path.Combine(recover,"out","state"));
        File.WriteAllText(Path.Combine(recover,"accounts.json"),"""{"accounts":[{"id":"甲","uid":"111"},{"id":"乙","uid":"222"},{"id":"丙","uid":"333"}]}""");
        File.WriteAllText(Path.Combine(recover,"out","state","20261223.json"),"""["甲","乙"]""");
        File.WriteAllText(Path.Combine(recoverRun,"甲.json"),"""{"accountId":"甲","result":"success","elapsedSec":120,"failureReason":null}""");
        File.WriteAllText(Path.Combine(recoverRun,"丙.json"),"""{"accountId":"丙","result":"failed","elapsedSec":60,"failureReason":"每日奖励未领取"}""");
        var recovered=DayRun.Load(recover,new DateTime(2026,12,23));
        Check("总览历史丢失后从报告恢复",recovered.Rows["G:111"].State=="成功" && recovered.Rows["G:222"].State=="跳过" &&
            recovered.Rows["G:333"].State=="失败" && recovered.Totals(recovered.Items).EndsWith("未完成 0") &&
            File.Exists(DayRun.FileName(recover,new DateTime(2026,12,23))));
        var recoveredSeconds=recovered.Rows["G:111"].Seconds;
        recovered.Rows.Clear();Automation.Save(DayRun.FileName(recover,new DateTime(2026,12,23)),recovered);
        Check("已有历史文件不被恢复覆盖",DayRun.Load(recover,new DateTime(2026,12,23)).Rows.Count==0 && recoveredSeconds==120);
        var cfg=new QqNotifySettings{Enabled=true,AppId="demo",GroupOpenId="group-test",ClientSecret="0123456789abcdef0123456789abcdef"};
        int deliveries=0;
        void Deliver(string? text,string message)=>QqDelivery.Deliver(dir,cfg,text,_=>{},body=>{
            deliveries++;
            return Task.FromResult((message=="OK",message));
        }).GetAwaiter().GetResult();
        Deliver("【联跑】mocktest","[未发送] DNS");
        Deliver("【联跑】mocktest","OK");
        var outbox=Path.Combine(dir,"out","qq-history");
        var file=Directory.GetFiles(outbox).Single();
        var pending=Automation.Read<QqDelivery.Entry>(file);
        Check("通知加密排队，重复提交抑制",deliveries==1 && pending.State=="待补发" && !File.ReadAllText(file).Contains("mocktest"));
        pending.Next=DateTime.Now.AddMinutes(-1);Automation.Save(file,pending);
        Deliver(null,"OK");Deliver(null,"OK");
        Check("补发成功清空正文",deliveries==2 && Automation.Read<QqDelivery.Entry>(file) is {State:"成功",Payload:""});
        Deliver("【联跑】unknown","[结果未知] timeout");Deliver(null,"OK");
        Check("结果不明确不再次提交",deliveries==3);
        var legacy=JsonSerializer.Deserialize<Automation>("""{"Remote":true,"Admin":"old","Timeout":77}""")!;
        Check("旧版超时继承，移除 QQ 指令",legacy.MinutesFor("R:1")==77 && !JsonSerializer.Serialize(legacy).Contains("Remote"));
        legacy.SetMinutes("R:1",8);legacy.SetMinutes("G:1",32);
        Automation.Save(config,legacy);
        var changed=Automation.Load(dir);
        Check("双游账号独立超时",changed.MinutesFor("G:1")==32 && changed.MinutesFor("R:1")==8 && changed.MinutesFor("R:2")==77);
        changed.SetMinutes("R:1",0);
        Check("取消独立超时",changed.MinutesFor("R:1")==77);
        bool rejected=false;
        try{changed.SetMinutes("G:1",361);}catch(ArgumentOutOfRangeException){rejected=true;}
        Check("超时范围",rejected && changed.MinutesFor("G:1")==32);
    }

    private static void RunGenshinLaunchArgsTests(string tmpRoot)
    {
        var empty = GenshinLaunchArgs.TryParse("   ");
        Check("启动参数空串保持默认无参", empty.Ok && empty.Args.Length == 0);

        var preset = GenshinLaunchArgs.TryParse(GenshinLaunchArgs.Preset1080pBorderless);
        Check("启动参数解析1080P无边框预设", preset.Ok && preset.Args.Length == 7
            && preset.Args[0] == "-popupwindow" && preset.Args[6] == "1080");

        var quoted = GenshinLaunchArgs.TryParse("-logFile \"D:\\My Logs\\ys.log\" -tag 'a b'");
        Check("启动参数支持引号包裹含空格值", quoted.Ok && quoted.Args.Length == 4
            && quoted.Args[1] == @"D:\My Logs\ys.log" && quoted.Args[3] == "a b");

        Check("启动参数拦截换行符", !GenshinLaunchArgs.TryParse("-popupwindow\n-monitor 2").Ok);
        Check("启动参数拦截分号注入", !GenshinLaunchArgs.TryParse("-popupwindow; calc").Ok);
        Check("启动参数拦截管道符注入", !GenshinLaunchArgs.TryParse("-popupwindow | calc").Ok);
        Check("启动参数拦截与符号注入", !GenshinLaunchArgs.TryParse("-popupwindow & calc").Ok);
        Check("启动参数拦截反引号注入", !GenshinLaunchArgs.TryParse("-popupwindow `n").Ok);
        Check("启动参数拦截子表达式注入", !GenshinLaunchArgs.TryParse("-popupwindow $(calc)").Ok);
        Check("启动参数拦截未闭合引号", !GenshinLaunchArgs.TryParse("-logFile \"D:\\ys.log").Ok);
        Check("启动参数拦截超长输入", !GenshinLaunchArgs.TryParse(new string('a', GenshinLaunchArgs.MaxLength + 1)).Ok);

        var cfgDir = Directory.CreateDirectory(Path.Combine(tmpRoot, "launch-args-settings")).FullName;
        File.WriteAllText(Path.Combine(cfgDir, AppSettingsService.FileName),
            """{"TrayHintShown":true,"StarRailExe":"D:\\Games\\StarRail.exe","Schedule":{"Enabled":false}}""");
        var legacy = AppSettingsService.Load(cfgDir, out var legacyErr);
        Check("旧版 app-settings.json 缺少启动参数时默认空串且保留 StarRailExe",
            legacyErr == null && legacy.GenshinLaunchArgs == "" && legacy.StarRailExe == @"D:\Games\StarRail.exe");

        legacy.GenshinLaunchArgs = "  -popupwindow -monitor 2  ";
        AppSettingsService.Save(cfgDir, legacy);
        var reloaded = AppSettingsService.Load(cfgDir, out var reloadErr);
        Check("启动参数保存与重新加载一致", reloadErr == null
            && reloaded.GenshinLaunchArgs == "-popupwindow -monitor 2"
            && reloaded.StarRailExe == @"D:\Games\StarRail.exe"
            && reloaded.Clone().GenshinLaunchArgs == "-popupwindow -monitor 2");
    }

    private static void RunQqNotifyCategoryTests(string tmpRoot)
    {
        Console.WriteLine();
        Console.WriteLine("── QQ 通知分类开关与统一拦截网关 ──");

        // 1) 旧版 app-settings.json 缺少 Categories 字段 → 全部默认开启 (true)
        var legacyDir = Directory.CreateDirectory(Path.Combine(tmpRoot, "qq-cat-legacy")).FullName;
        File.WriteAllText(Path.Combine(legacyDir, AppSettingsService.FileName),
            """{"QqNotify":{"Enabled":true,"AppId":"102000001","GroupOpenId":"ABCDEF123456"}}""");
        var legacy = AppSettingsService.Load(legacyDir, out var legacyErr);
        Check("旧版 app-settings.json 缺少 Categories 默认全开",
            legacyErr == null
            && legacy.QqNotify.Enabled
            && legacy.QqNotify.Categories.EnabledCount() == QqNotifyCategorySettings.TotalCount
            && legacy.QqNotify.IsCategoryEnabled(QqNotifyCategory.QueueStart)
            && legacy.QqNotify.IsCategoryEnabled(QqNotifyCategory.ManualStopAndSkip));

        // 2) Categories=null 与部分字段缺失的兼容回落
        var nullDir = Directory.CreateDirectory(Path.Combine(tmpRoot, "qq-cat-null")).FullName;
        File.WriteAllText(Path.Combine(nullDir, AppSettingsService.FileName),
            """{"QqNotify":{"Enabled":true,"Categories":null}}""");
        var nullLoaded = AppSettingsService.Load(nullDir, out var nullErr);
        Check("Categories=null 自动归一化为全开",
            nullErr == null && nullLoaded.QqNotify.Categories.EnabledCount() == QqNotifyCategorySettings.TotalCount);

        var partialDir = Directory.CreateDirectory(Path.Combine(tmpRoot, "qq-cat-partial")).FullName;
        File.WriteAllText(Path.Combine(partialDir, AppSettingsService.FileName),
            """{"QqNotify":{"Enabled":true,"Categories":{"QueueStart":false,"ManualStopAndSkip":false}}}""");
        var partialLoaded = AppSettingsService.Load(partialDir, out var partialErr);
        Check("部分分类配置保留已设值、缺失项默认开",
            partialErr == null
            && !partialLoaded.QqNotify.Categories.QueueStart
            && !partialLoaded.QqNotify.Categories.ManualStopAndSkip
            && partialLoaded.QqNotify.Categories.FailureAlert
            && partialLoaded.QqNotify.Categories.PerGameReport
            && partialLoaded.QqNotify.Categories.DualQueueSummary
            && partialLoaded.QqNotify.Categories.SingleAccountSuccess
            && partialLoaded.QqNotify.Categories.EnabledCount() == 4);

        // 3) 保存与重读、Clone 深拷贝、预设切换
        var presetCats = new QqNotifyCategorySettings();
        presetCats.ApplyAlertsAndSummaryOnly();
        Check("预设「仅异常与汇总」精确开关",
            !presetCats.QueueStart
            && !presetCats.SingleAccountSuccess
            && presetCats.FailureAlert
            && presetCats.PerGameReport
            && presetCats.DualQueueSummary
            && !presetCats.ManualStopAndSkip
            && presetCats.EnabledCount() == 3);
        partialLoaded.QqNotify.Categories = presetCats;
        var clonedQq = partialLoaded.QqNotify.Clone();
        clonedQq.Categories.SetAll(true);
        Check("QqNotifySettings.Clone 深拷贝 Categories 互不影响",
            partialLoaded.QqNotify.Categories.EnabledCount() == 3 && clonedQq.Categories.EnabledCount() == 6);
        AppSettingsService.Save(partialDir, partialLoaded);
        var reloaded = AppSettingsService.Load(partialDir, out var reloadErr);
        Check("分类开关落盘与重载一致",
            reloadErr == null
            && reloaded.QqNotify.Categories.EnabledCount() == 3
            && !reloaded.QqNotify.Categories.QueueStart
            && reloaded.QqNotify.Categories.FailureAlert);

        // 4) 归类辅助函数准确性
        Check("原神单号归类",
            QqNotifyCategoryInfo.ForGenshinSingle(new RunReport { Result = "success" }) == QqNotifyCategory.SingleAccountSuccess
            && QqNotifyCategoryInfo.ForGenshinSingle(new RunReport { Result = "failed" }) == QqNotifyCategory.FailureAlert
            && QqNotifyCategoryInfo.ForGenshinSingle(new RunReport { Result = "partial" }) == QqNotifyCategory.FailureAlert
            && QqNotifyCategoryInfo.ForGenshinSingle(new RunReport { Result = "cancelled" }) == QqNotifyCategory.ManualStopAndSkip
            && QqNotifyCategoryInfo.ForGenshinSingle(new RunReport { Result = "skipped" }) == QqNotifyCategory.ManualStopAndSkip);
        Check("星铁单号与队列中止归类",
            QqNotifyCategoryInfo.ForStarRailSingle("进游戏", 0) == QqNotifyCategory.SingleAccountSuccess
            && QqNotifyCategoryInfo.ForStarRailSingle("交棒", 6) == QqNotifyCategory.ManualStopAndSkip
            && QqNotifyCategoryInfo.ForStarRailSingle("进游戏", 6) == QqNotifyCategory.FailureAlert
            && QqNotifyCategoryInfo.ForStarRailSingle("切号", -1) == QqNotifyCategory.FailureAlert
            && QqNotifyCategoryInfo.ForQueueAbort(3) == QqNotifyCategory.ManualStopAndSkip
            && QqNotifyCategoryInfo.ForQueueAbort(1) == QqNotifyCategory.FailureAlert);

        // 5) 统一网关拦截 + 不污染 DPAPI 补发队列
        var gateDir = Directory.CreateDirectory(Path.Combine(tmpRoot, "qq-cat-gate")).FullName;
        var outbox = Path.Combine(gateDir, "out", "qq-history");
        var cfg = new QqNotifySettings
        {
            Enabled = false,
            AppId = "demo-app",
            GroupOpenId = "ABCDEF1234567890ABCDEF1234567890",
            ClientSecret = "0123456789abcdef0123456789abcdef",
        };
        int deliveries = 0;
        var logs = new List<string>();
        void DeliverCat(QqNotifyCategory? cat, string? text, string reply) =>
            QqDelivery.Deliver(gateDir, cfg, cat, text, logs.Add, _ =>
            {
                deliveries++;
                return Task.FromResult((reply == "OK", reply));
            }).GetAwaiter().GetResult();

        DeliverCat(QqNotifyCategory.FailureAlert, "【异常】总开关关闭测试", "OK");
        Check("总开关关闭时拦截且不创建补发队列",
            deliveries == 0
            && !Directory.Exists(outbox)
            && logs.Any(l => l.Contains("总开关已关闭")));

        cfg.Enabled = true;
        cfg.Categories.QueueStart = false;
        logs.Clear();
        DeliverCat(QqNotifyCategory.QueueStart, "【开始】分类关闭测试", "OK");
        Check("单分类关闭时静默跳过、写本地日志且绝不入补发队列",
            deliveries == 0
            && !Directory.Exists(outbox)
            && logs.Any(l => l.Contains("[QQ]") && l.Contains("队列启动提醒") && l.Contains("已关闭")));

        var directSkip = QqNotifyService.SendAsync(cfg, QqNotifyCategory.QueueStart, "直调跳过").GetAwaiter().GetResult();
        Check("QqNotifyService.SendAsync(category) 同走统一拦截网关",
            !directSkip.Ok && directSkip.Message.Contains("已关闭"));

        // 开启分类写入补发队列后，再关闭该分类 → 补发轮询应取消该待补发条目且不再发送
        logs.Clear();
        DeliverCat(QqNotifyCategory.FailureAlert, "【异常】待补发测试", "[未发送] DNS");
        var queuedFile = Directory.GetFiles(outbox).Single();
        var queuedEntry = Automation.Read<QqDelivery.Entry>(queuedFile);
        Check("开启分类失败后正常入队并记录 Category",
            deliveries == 1 && queuedEntry.State == "待补发" && queuedEntry.Category == QqNotifyCategory.FailureAlert);

        queuedEntry.Next = DateTime.Now.AddMinutes(-1);
        Automation.Save(queuedFile, queuedEntry);
        cfg.Categories.FailureAlert = false;
        logs.Clear();
        DeliverCat(null, null, "OK");
        var afterCancel = Automation.Read<QqDelivery.Entry>(queuedFile);
        Check("待补发条目在分类关闭后被取消且清空密文、不再重发",
            deliveries == 1
            && afterCancel.State == "已跳过（分类关闭）"
            && afterCancel.Payload == ""
            && logs.Any(l => l.Contains("取消待补发条目")));

        // 6) 测试连接按钮不受总开关与分类开关拦截（纯离线校验路径，绝不发真实请求）
        var testCfg = new QqNotifySettings
        {
            Enabled = false,
            AppId = "102000001",
            ClientSecret = "fake-secret",
            GroupOpenId = "123456789", // 故意填纯数字群号，触发本地 Validate 提前返回，不发网络请求
        };
        testCfg.Categories.SetAll(false);
        var testRes = QqNotifyService.TestConnectionAsync(testCfg).GetAwaiter().GetResult();
        Check("TestConnectionAsync 不受总开关和分类开关拦截（进入正常本地校验）",
            !testRes.Ok && testRes.Message.Contains("像是 QQ 群号"));
    }

    private static void RunV339CoreTests(string tmpRoot)
    {
        Console.WriteLine("── V3.3.9 Core (StarRailPath / ResolveRailAccounts / GenshinPickStore / Disabled / EditRail) ──");
        var root = Directory.CreateDirectory(Path.Combine(tmpRoot, "v339")).FullName;

        // 1) StarRailPath
        var gameDir = Directory.CreateDirectory(Path.Combine(root, "Star Rail Game")).FullName;
        var srExe = Path.Combine(gameDir, "StarRail.exe");
        Check("StarRailPath 空串允许", StarRailPath.Error("", allowEmpty: true) == null);
        Check("StarRailPath 空串拒绝", StarRailPath.Error("", allowEmpty: false) != null);
        Check("StarRailPath 相对路径拒绝", StarRailPath.Error("StarRail.exe", allowEmpty: false) != null);
        Check("StarRailPath 错误文件名拒绝", StarRailPath.Error(Path.Combine(gameDir, "other.exe"), allowEmpty: false) != null);
        Check("StarRailPath 文件不存在拒绝", StarRailPath.Error(srExe, allowEmpty: false) != null);
        Check("StarRailPath 目录自动补全", StarRailPath.NormalizeInput($" \"{gameDir}\" ") == Path.GetFullPath(srExe));
        File.WriteAllText(srExe, "dummy");
        Check("StarRailPath 存在文件通过", StarRailPath.Require(gameDir, allowEmpty: false) == Path.GetFullPath(srExe));

        var saved1 = StarRailPath.Save(root, $"\"{gameDir}\"");
        Check("StarRailPath.Save 写入规范化路径", saved1.StarRailExe == Path.GetFullPath(srExe));
        var rev1 = ConfigRevision.ComputeSettings(AppSettingsService.LoadStrict(root));
        var saved2 = StarRailPath.Save(root, "", rev1);
        Check("StarRailPath.Save 允许清空并支持 expectedRevision", saved2.StarRailExe == "");
        bool conflict = false;
        try { StarRailPath.Save(root, gameDir, rev1); } catch (ConfigConflictException) { conflict = true; }
        Check("StarRailPath.Save 过期 revision 抛 ConfigConflictException", conflict && AppSettingsService.LoadStrict(root).StarRailExe == "");

        // 2) ScheduleSettings.ResolveRailAccounts
        var sched = new ScheduleSettings { RailUids = new[] { " 101 ", "102", "101", "999", "", "103" } };
        var map = new Dictionary<string, bool>(StringComparer.Ordinal) { ["101"] = true, ["102"] = false, ["103"] = true };
        var resolved = sched.ResolveRailAccounts(map);
        Check("ResolveRailAccounts 分类正确且去重",
            resolved.SelectedUids.SequenceEqual(new[] { "101", "103" })
            && resolved.DisabledUids.SequenceEqual(new[] { "102" })
            && resolved.MissingUids.SequenceEqual(new[] { "999" }));

        // 3) GenshinPickStore
        var pickRoot = Directory.CreateDirectory(Path.Combine(root, "picks")).FullName;
        var accounts = new List<AccountConfig>
        {
            new() { Id = "a", Enabled = true },
            new() { Id = "b", Enabled = false },
            new() { Id = "c", Enabled = true },
        };
        Check("GenshinPickStore 缺失返回 null", GenshinPickStore.TryLoad(pickRoot) == null);
        Check("GenshinPickStore null 默认全部启用", GenshinPickStore.ResolveEffectivePicks(null, accounts).SetEquals(new[] { "a", "c" }));
        GenshinPickStore.SaveAtomic(pickRoot, new[] { "a", "b", "ghost", "a" });
        var loaded = GenshinPickStore.TryLoad(pickRoot);
        Check("GenshinPickStore 原子保存并去重无 BOM",
            loaded != null && loaded.SetEquals(new[] { "a", "b", "ghost" })
            && !File.ReadAllBytes(GenshinPickStore.GetPath(pickRoot)).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF })
            && Directory.GetFiles(Path.GetDirectoryName(GenshinPickStore.GetPath(pickRoot))!, "*.tmp").Length == 0);
        Check("GenshinPickStore 裁剪禁用与缺失账号", GenshinPickStore.ResolveEffectivePicks(loaded, accounts).SetEquals(new[] { "a" }));
        GenshinPickStore.MigrateRenamedId(pickRoot, "a", "a-new");
        Check("GenshinPickStore 改名迁移", GenshinPickStore.TryLoad(pickRoot)!.SetEquals(new[] { "a-new", "b", "ghost" }));
        File.WriteAllText(GenshinPickStore.GetPath(pickRoot), "{bad json");
        var warned = false;
        var broken = GenshinPickStore.TryLoad(pickRoot, _ => warned = true);
        Check("GenshinPickStore 损坏记录告警并返回空集", warned && broken != null && broken.Count == 0);

        // 4) AccountEditor.EditRail preserves enabled:false
        var srDir = Directory.CreateDirectory(Path.Combine(root, "sr-edit")).FullName;
        var srAccountsPath = Path.Combine(srDir, "accounts.json");
        File.WriteAllText(srAccountsPath,
            """{"schema":2,"accounts":[{"uid":"111","name":"旧名","server":"cn","snapshot":"a.lkcred","capturedAtUtc":"2026-12-28T00:00:00.000Z","note":"旧注","enabled":false,"m7a":{"exe":"C:\\m7a\\m7a.exe","installDir":"C:\\m7a","dataDir":"","displayName":"M1"}}]}""",
            new UTF8Encoding(false));
        AccountEditor.EditRail(srDir, "111", "旧名", "旧注", "新名", "新注");
        using var editedDoc = JsonDocument.Parse(File.ReadAllText(srAccountsPath, Encoding.UTF8));
        var row0 = editedDoc.RootElement.GetProperty("accounts")[0];
        Check("AccountEditor.EditRail 保留 enabled=false 与 m7a",
            row0.GetProperty("name").GetString() == "新名"
            && row0.GetProperty("note").GetString() == "新注"
            && !row0.GetProperty("enabled").GetBoolean()
            && row0.GetProperty("m7a").GetProperty("displayName").GetString() == "M1");
    }

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok)
        {
            _pass++;
            Console.WriteLine($"PASS  {name}");
        }
        else
        {
            _fail++;
            Console.WriteLine($"FAIL  {name}{(detail is null ? "" : $"  —— {detail}")}");
        }
    }
}






