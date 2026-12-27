using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace GenshinMulti.App.Services;

/// <summary>
/// 账号管理（新增/编辑/删除/启用禁用/自定义顺序）的持久化操作。
/// 界面按钮与 --acct-selftest 自测共用这组方法，行为逐条对齐旧 WPF MainWindow.xaml.cs 的
/// BtnAddAccount_Click / BtnEditAccount_Click / BtnDeleteAccount_Click / BtnToggleAccount_Click /
/// BtnAccountOrder_Click：所有写操作固定「BackupAccountsFile → 改内存配置 → SaveConfig」三步；
/// 任何异常向上抛，由调用方弹窗提示 + 写日志，绝不静默吞掉。
/// 与旧版的一处有意差异（按移植需求）：删除账号时凭证快照文件删除失败只记警告、不阻断账号删除
/// （旧版会让整个删除失败）。
/// </summary>
internal static class AccountMgmt
{
    /// <summary>
    /// 快照名核心兜底（2026-12-10 第 4 项）：合法性 + 跨账号唯一性，
    /// 任何持久化路径（含 UI 之外调用 AddAccount/UpdateAccount）都必须过这道闸，
    /// 防止绕过对话框校验把不合法或共用的快照名写进 accounts.json（续期 -Force 会互相覆盖）。
    /// 合法性契约 = lib/GenshinCred.psm1 New-GenshinCredSnapshot -Name 的
    /// ValidatePattern('^[A-Za-z0-9_.-]+$')；唯一性比较 OrdinalIgnoreCase——
    /// 快照落盘为 Windows 文件名 out\creds\&lt;快照&gt;.lkcred，NTFS 不区分大小写，
    /// 仅大小写不同的两个快照名会指向同一个文件。沿用既有错误模式：违规抛
    /// InvalidOperationException，由 UI 调用方弹「保存失败」显示可读错误。
    /// </summary>
    private static void EnsureSnapshotName(AccountConfig incoming, IEnumerable<AccountConfig> existing, string? excludeId)
    {
        if (!SnapshotNameRules.IsValid(incoming.Snapshot))
            throw new InvalidOperationException(
                $"快照名「{incoming.Snapshot}」不合法：中文代号可保留作显示名，但内部快照名只允许" +
                $"{SnapshotNameRules.AllowedCharsHint}（例 account_100000001）。请改用合法快照名后再保存。");

        var dup = SnapshotNameRules.FindDuplicate(existing, incoming.Snapshot, excludeId);
        if (dup is not null)
            throw new InvalidOperationException(
                $"快照名「{incoming.Snapshot}」已被账号 {dup.Id} 使用（Windows 文件名不区分大小写，" +
                "两个账号共用快照名会在续期/捕获 -Force 时互相覆盖凭证文件）。请改用唯一的快照名。");
    }

    /// <summary>新增账号：查重 → 备份 → 追加 → 保存。返回备份文件路径。</summary>
    public static string AddAccount(AccountService svc, string root, AppConfig config, AccountConfig acct)
    {
        if (config.Accounts.Any(a => string.Equals(a.Id, acct.Id, StringComparison.Ordinal)))
            throw new InvalidOperationException($"代号 {acct.Id} 已存在。");

        // 快照名兜底：新增一律全量校验（合法性 + 跨账号唯一性），在备份/写盘前拦截
        EnsureSnapshotName(acct, config.Accounts, excludeId: null);

        var backup = svc.BackupAccountsFile(root);
        config.Accounts.Add(acct);
        svc.SaveConfig(root, config);
        return backup;
    }

    /// <summary>编辑账号（代号是主键不可改）：备份 → 就地覆盖可改字段 → 保存。返回备份路径。</summary>
    public static string UpdateAccount(AccountService svc, string root, AppConfig config, AccountConfig edited)
    {
        var acct = config.Accounts.FirstOrDefault(a => string.Equals(a.Id, edited.Id, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"找不到账号 {edited.Id}。");

        // 快照名兜底只在「快照名真正变化」时拦截（对话框编辑时快照名只读、原样回写）：
        // 存量配置里不合法/共用的快照名属历史遗留——不自动重命名、不阻断无关字段的编辑，
        // 由捕获前的前置校验拒跑并提示人工修复；一旦要写入新快照名（含 UI 之外路径改名）
        // 就必须过合法性 + 唯一性闸门，且排除当前账号自身（自更新/仅大小写变化不误判）。
        if (!string.Equals(acct.Snapshot, edited.Snapshot, StringComparison.Ordinal))
            EnsureSnapshotName(edited, config.Accounts, excludeId: edited.Id);

        var backup = svc.BackupAccountsFile(root);
        acct.Uid = edited.Uid;
        acct.Snapshot = edited.Snapshot;
        acct.Note = edited.Note;
        acct.Enabled = edited.Enabled;
        acct.RunBetterGi = edited.RunBetterGi;
        acct.Bettergi = edited.Bettergi;
        svc.SaveConfig(root, config);
        return backup;
    }

    /// <summary>删除结果：备份路径 + 快照文件处置情况（快照删除失败不阻断账号删除）。</summary>
    public readonly record struct DeleteResult(string BackupPath, bool SnapshotDeleted, string? SnapshotWarning);

    /// <summary>
    /// 删除账号：备份 →（可选）删凭证快照文件 out\creds\&lt;快照&gt;.lkcred → 从配置移除 → 保存。
    /// 快照文件删除失败（或不存在）只记警告，账号删除照常完成。
    /// </summary>
    public static DeleteResult DeleteAccount(AccountService svc, string root, AppConfig config, string id, bool deleteSnapshot)
    {
        var acct = config.Accounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"找不到账号 {id}。");

        var backup = svc.BackupAccountsFile(root);

        var snapshotDeleted = false;
        string? snapshotWarning = null;
        if (deleteSnapshot)
        {
            var credPath = Path.Combine(root, "out", "creds", $"{acct.Snapshot}.lkcred");
            try
            {
                if (File.Exists(credPath))
                {
                    File.Delete(credPath);
                    snapshotDeleted = true;
                }
                else
                {
                    snapshotWarning = $"凭证快照不存在，跳过删除：{credPath}";
                }
            }
            catch (Exception ex)
            {
                snapshotWarning = $"凭证快照删除失败（账号已照常删除）：{credPath}（{ex.Message}）";
            }
        }

        config.Accounts.Remove(acct);
        svc.SaveConfig(root, config);
        return new DeleteResult(backup, snapshotDeleted, snapshotWarning);
    }

    /// <summary>启用/禁用切换：备份 → 翻转 Enabled → 保存。返回（备份路径，翻转后的状态）。</summary>
    public static (string BackupPath, bool Enabled) ToggleAccount(AccountService svc, string root, AppConfig config, string id)
    {
        var acct = config.Accounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"找不到账号 {id}。");

        var backup = svc.BackupAccountsFile(root);
        acct.Enabled = !acct.Enabled;
        svc.SaveConfig(root, config);
        return (backup, acct.Enabled);
    }

    /// <summary>自定义执行顺序：备份 → 写 policy.accountOrder / useAccountOrder → 保存。返回备份路径。</summary>
    public static string SaveOrder(AccountService svc, string root, AppConfig config, List<string> ids, bool useAccountOrder)
    {
        var backup = svc.BackupAccountsFile(root);
        config.Policy.AccountOrder = ids;
        config.Policy.UseAccountOrder = useAccountOrder;
        svc.SaveConfig(root, config);
        return backup;
    }
}

/// <summary>
/// 账号管理功能实证（--acct-selftest 自测）：在当前工程根上跑一遍
/// 新增 → 新增 → 编辑 → 启用禁用 → 自定义顺序 → 删除（不删快照）→ 删除（删快照）→ 其它账号未动，
/// 逐项断言 accounts.json 的真实变化与每次操作的备份文件生成，输出 evidence 文本行。
/// 安全闸门：工程根必须有 <see cref="MarkerFileName"/> 标记（只由 %TEMP% 隔离测试环境创建），
/// 否则拒绝运行——防止误在真实配置上执行（真实 accounts.json 绝不能被自测改写）。
/// 捕获凭证不在本类内：由 AccountsPage 以 dry-run 方式追加（只到调用入口，不真捕获）。
/// </summary>
internal static class AccountMgmtSelfTest
{
    /// <summary>隔离环境标记文件名（存在才允许自测写配置）。</summary>
    public const string MarkerFileName = "selftest-enabled.txt";

    /// <summary>自测账号代号前缀（收尾时按它识别测试数据）。</summary>
    public const string TestPrefix = "__selftest_";

    /// <summary>
    /// 跑完整自测并把每一行证据通过 <paramref name="emit"/> 即时输出（调用方负责落盘）。
    /// 遇到硬异常直接抛给调用方（已输出的行保留）。
    /// </summary>
    public static void Run(AccountService svc, string root, Action<string> emit)
    {
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail = "")
        {
            if (ok) pass++; else fail++;
            emit($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? $"：{detail}" : "")}");
        }

        var acctsPath = Path.Combine(root, "accounts.json");
        emit("=== 账号管理移植 · 功能实证（--acct-selftest 自测）===");
        emit($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        emit($"工程根（隔离环境）：{root}");
        emit("说明：全部操作走界面按钮同款 AccountMgmt 代码路径（BackupAccountsFile → SaveConfig）；");
        emit("      捕获凭证为 dry-run（只走到调用入口，不真捕获，隔离环境无游戏）。");
        emit($"accounts.json SHA256（自测开始）：{Sha256(acctsPath)}");
        emit("");

        // 基线：非自测账号（收尾验证「只动目标账号，其它账号一字不改」）
        var cfg = svc.LoadConfig(root);
        var othersBefore = cfg.Accounts
            .Where(a => !a.Id.StartsWith(TestPrefix, StringComparison.Ordinal))
            .Select(Serialize)
            .ToList();

        // 假凭证快照文件（隔离环境造的假数据，供「删/不删快照」两条路径验证）
        var credDir = Path.Combine(root, "out", "creds");
        Directory.CreateDirectory(credDir);
        var snapA = Path.Combine(credDir, "selftest_a_snap.lkcred");
        var snapB = Path.Combine(credDir, "selftest_b_snap.lkcred");
        File.WriteAllText(snapA, "selftest-fake-cred-A");
        File.WriteAllText(snapB, "selftest-fake-cred-B");
        emit($"前置：伪造凭证快照 {Path.GetFileName(snapA)} / {Path.GetFileName(snapB)}（自测用假数据）");
        emit("");

        // 备份文件名按秒打时间戳，1 秒内两次保存会撞名（core 不覆盖）——每步之间隔 1.2 秒
        const int gapMs = 1200;

        // ── 1) 新增账号 A ────────────────────────────────────────────
        emit("步骤 1/7 新增账号 __selftest_a__（uid=10001 快照=selftest_a_snap 备注=初始备注 runBetterGi=false bettergi={空,日常-自测}）");
        var b1 = Backups(root);
        var acctA = new AccountConfig
        {
            Id = TestPrefix + "a__",
            Uid = "10001",
            Snapshot = "selftest_a_snap",
            Enabled = true,
            Note = "初始备注",
            RunBetterGi = false,
            Bettergi = new BettergiConfig { Root = "", OneDragon = "日常-自测" },
        };
        var backup1 = AccountMgmt.AddAccount(svc, root, cfg, acctA);
        Check("新增保存成功", true, $"备份 {Path.GetFileName(backup1)}");
        Check("保存前已生成新备份文件", Backups(root).Count == b1.Count + 1 && Backups(root).Contains(Path.GetFileName(backup1)),
            $"{b1.Count} → {Backups(root).Count} 个");
        var onDisk = svc.LoadConfig(root);
        var a1 = onDisk.Accounts.FirstOrDefault(x => x.Id == acctA.Id);
        Check("accounts.json 里真的多了一条 __selftest_a__", a1 is not null,
            $"共 {onDisk.Accounts.Count} 条（基线 {cfg.Accounts.Count - 1} 条）");
        Check("新增字段全部正确",
            a1 is not null && a1.Uid == "10001" && a1.Snapshot == "selftest_a_snap" && a1.Enabled &&
            a1.Note == "初始备注" && !a1.RunBetterGi && a1.Bettergi?.Root == "" && a1.Bettergi?.OneDragon == "日常-自测",
            a1 is null ? "账号不存在" : $"uid={a1.Uid} snapshot={a1.Snapshot} enabled={a1.Enabled} note={a1.Note} runBetterGi={a1.RunBetterGi} oneDragon={a1.Bettergi?.OneDragon}");
        emit("");

        // ── 2) 新增账号 B（B 更多默认值：bettergi=null、runBetterGi=true）────────
        Thread.Sleep(gapMs);
        emit("步骤 2/7 新增账号 __selftest_b__（uid=10002 快照=selftest_b_snap runBetterGi=true bettergi=null）");
        var b2 = Backups(root);
        var acctB = new AccountConfig
        {
            Id = TestPrefix + "b__",
            Uid = "10002",
            Snapshot = "selftest_b_snap",
            Enabled = true,
            Note = "B 备注",
            RunBetterGi = true,
            Bettergi = null,
        };
        var backup2 = AccountMgmt.AddAccount(svc, root, cfg, acctB);
        Check("新增保存成功", true, $"备份 {Path.GetFileName(backup2)}");
        Check("保存前已生成新备份文件", Backups(root).Count == b2.Count + 1, $"{b2.Count} → {Backups(root).Count} 个");
        onDisk = svc.LoadConfig(root);
        var bAcct = onDisk.Accounts.FirstOrDefault(x => x.Id == acctB.Id);
        Check("新增字段全部正确（含 bettergi=null 原样保留）",
            bAcct is not null && bAcct.Uid == "10002" && bAcct.Snapshot == "selftest_b_snap" &&
            bAcct.Note == "B 备注" && bAcct.RunBetterGi && bAcct.Bettergi is null,
            bAcct is null ? "账号不存在" : $"runBetterGi={bAcct.RunBetterGi} bettergi={(bAcct.Bettergi is null ? "null" : "非 null")}");
        emit("");

        // ── 3) 编辑账号 A（改备注 + runBetterGi）───────────────────────
        Thread.Sleep(gapMs);
        emit("步骤 3/7 编辑 __selftest_a__（备注 初始备注→修改后备注；runBetterGi false→true）");
        var b3 = Backups(root);
        var edited = new AccountConfig
        {
            Id = acctA.Id,
            Uid = "10001",
            Snapshot = "selftest_a_snap",
            Enabled = true,
            Note = "修改后备注",
            RunBetterGi = true,
            Bettergi = new BettergiConfig { Root = "", OneDragon = "日常-自测" },
        };
        var backup3 = AccountMgmt.UpdateAccount(svc, root, cfg, edited);
        Check("编辑保存成功", true, $"备份 {Path.GetFileName(backup3)}");
        Check("保存前已生成新备份文件", Backups(root).Count == b3.Count + 1, $"{b3.Count} → {Backups(root).Count} 个");
        onDisk = svc.LoadConfig(root);
        var a2 = onDisk.Accounts.FirstOrDefault(x => x.Id == acctA.Id);
        Check("配置已更新（备注/runBetterGi 变化）",
            a2 is not null && a2.Note == "修改后备注" && a2.RunBetterGi,
            a2 is null ? "账号不存在" : $"note={a2.Note} runBetterGi={a2.RunBetterGi}");
        Check("未改字段保持不变（uid/snapshot）",
            a2 is not null && a2.Uid == "10001" && a2.Snapshot == "selftest_a_snap",
            a2 is null ? "账号不存在" : $"uid={a2.Uid} snapshot={a2.Snapshot}");
        emit("");

        // ── 4) 启用/禁用（禁用 A）────────────────────────────────────
        Thread.Sleep(gapMs);
        emit("步骤 4/7 启用/禁用：禁用 __selftest_a__");
        var b4 = Backups(root);
        var (backup4, nowEnabled) = AccountMgmt.ToggleAccount(svc, root, cfg, acctA.Id);
        Check("切换保存成功", true, $"备份 {Path.GetFileName(backup4)}");
        Check("保存前已生成新备份文件", Backups(root).Count == b4.Count + 1, $"{b4.Count} → {Backups(root).Count} 个");
        onDisk = svc.LoadConfig(root);
        var a3 = onDisk.Accounts.FirstOrDefault(x => x.Id == acctA.Id);
        Check("accounts.json 里 enabled:false", a3 is not null && !a3.Enabled && !nowEnabled,
            a3 is null ? "账号不存在" : $"enabled={a3.Enabled.ToString().ToLowerInvariant()}");
        emit("");

        // ── 5) 自定义顺序（B 排最前、A 次之）───────────────────────────
        Thread.Sleep(gapMs);
        emit("步骤 5/7 自定义顺序：order=[__selftest_b__, __selftest_a__, …其余原顺序] 并启用 useAccountOrder");
        var b5 = Backups(root);
        var ids = new List<string> { acctB.Id, acctA.Id };
        ids.AddRange(cfg.Accounts
            .Where(a => a.Id != acctB.Id && a.Id != acctA.Id)
            .Select(a => a.Id));
        var backup5 = AccountMgmt.SaveOrder(svc, root, cfg, ids, useAccountOrder: true);
        Check("顺序保存成功", true, $"备份 {Path.GetFileName(backup5)}");
        Check("保存前已生成新备份文件", Backups(root).Count == b5.Count + 1, $"{b5.Count} → {Backups(root).Count} 个");
        onDisk = svc.LoadConfig(root);
        Check("policy.useAccountOrder=true", onDisk.Policy.UseAccountOrder);
        Check("policy.accountOrder 数组顺序正确", onDisk.Policy.AccountOrder.SequenceEqual(ids),
            $"[{string.Join(", ", onDisk.Policy.AccountOrder)}]");
        emit("");

        // ── 6) 删除 A（不勾删快照）───────────────────────────────────
        Thread.Sleep(gapMs);
        emit("步骤 6/7 删除 __selftest_a__（不勾「同时删除凭证快照」）");
        var b6 = Backups(root);
        var delA = AccountMgmt.DeleteAccount(svc, root, cfg, acctA.Id, deleteSnapshot: false);
        Check("删除成功", true, $"备份 {Path.GetFileName(delA.BackupPath)}");
        Check("保存前已生成新备份文件", Backups(root).Count == b6.Count + 1, $"{b6.Count} → {Backups(root).Count} 个");
        onDisk = svc.LoadConfig(root);
        Check("配置里已没有 __selftest_a__", onDisk.Accounts.All(x => x.Id != acctA.Id), $"共 {onDisk.Accounts.Count} 条");
        Check("凭证快照文件还在（selftest_a_snap.lkcred）", File.Exists(snapA), snapA);
        Check("未误删快照（SnapshotDeleted=false）", !delA.SnapshotDeleted);
        emit("");

        // ── 7) 删除 B（勾删快照）─────────────────────────────────────
        Thread.Sleep(gapMs);
        emit("步骤 7/7 删除 __selftest_b__（勾选「同时删除凭证快照」）");
        var b7 = Backups(root);
        var delB = AccountMgmt.DeleteAccount(svc, root, cfg, acctB.Id, deleteSnapshot: true);
        Check("删除成功", true, $"备份 {Path.GetFileName(delB.BackupPath)}");
        Check("保存前已生成新备份文件", Backups(root).Count == b7.Count + 1, $"{b7.Count} → {Backups(root).Count} 个");
        onDisk = svc.LoadConfig(root);
        Check("配置里已没有 __selftest_b__", onDisk.Accounts.All(x => x.Id != acctB.Id), $"共 {onDisk.Accounts.Count} 条");
        Check("凭证快照文件已删除（selftest_b_snap.lkcred）", !File.Exists(snapB) && delB.SnapshotDeleted, snapB);
        Check("无快照删除警告", delB.SnapshotWarning is null, delB.SnapshotWarning ?? "无");
        emit("");

        // ── 8) 其它账号一字未动（只动了自测目标账号）───────────────────────
        emit("附加检查：其它账号（非自测）未被改动");
        var othersAfter = onDisk.Accounts
            .Where(a => !a.Id.StartsWith(TestPrefix, StringComparison.Ordinal))
            .Select(Serialize)
            .ToList();
        Check("其它账号数量与顺序不变", othersAfter.Count == othersBefore.Count,
            $"{othersBefore.Count} → {othersAfter.Count}");
        Check("其它账号逐字段一字不变", othersAfter.SequenceEqual(othersBefore));
        emit("");

        emit($"accounts.json SHA256（自测结束）：{Sha256(acctsPath)}");
        emit($"（自测开始/结束的 SHA256 不同是预期的——被测的就是这份隔离副本；");
        emit("  用户真实 accounts.json 的 SHA256 前后一致性由测试脚本另行验证并附在本文件末尾。）");
        emit("");
        emit($"自测断言合计：{pass} 项 PASS / {fail} 项 FAIL");
    }

    private static string Serialize(AccountConfig a)
        => JsonSerializer.Serialize(a);

    /// <summary>当前已有备份文件名集合（accounts.json.bak-*）。</summary>
    private static HashSet<string> Backups(string root)
        => Directory.GetFiles(root, "accounts.json.bak-*")
            .Select(f => Path.GetFileName(f)!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string Sha256(string path)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }
}
