using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace GenshinMulti;

/// <summary>
/// 账号服务：读 accounts.json、读凭证快照列表、合并成绑定用的账号状态。
/// 所有 PowerShell 调用都假设由调用方放在后台线程执行（本类不做线程调度）。
/// </summary>
public sealed class AccountService
{
    private readonly PsEngine _ps = PsEngine.Instance;

    /// <summary>读 accounts.json（不修改它）。</summary>
    public AppConfig LoadConfig(string projectRoot)
    {
        var path = Path.Combine(projectRoot, "accounts.json");
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到 accounts.json。", path);

        var json = JsonFile.Read(path);
        var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
        if (cfg is null)
            throw new InvalidOperationException("accounts.json 反序列化为空。");

        return cfg;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// 前置检查：一条龙任一启用项若是 BetterGI 自带的「切换账号」脚本则拒绝。
    /// 读 &lt;root&gt;\User\OneDragon\&lt;name&gt;.json（共享读），遍历 TaskOrder 的 guid，
    /// 查 TaskEnabledList[guid] 是否启用，且 TaskDefinitions[guid] 名称匹配切号任务。
    /// 只读文件，不启动任何进程。
    /// </summary>
    public (bool Ok, string? Reason) ValidateOneDragon(string bgiRoot, string oneDragonName)
    {
        if (string.IsNullOrWhiteSpace(bgiRoot) || string.IsNullOrWhiteSpace(oneDragonName))
        {
            return (false, "找不到一条龙配置（root/名称 为空）");
        }

        var path = Path.Combine(bgiRoot, "User", "OneDragon", oneDragonName + ".json");
        if (!File.Exists(path))
        {
            return (false, $"找不到一条龙配置：{path}");
        }

        try
        {
            var json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("TaskOrder", out var taskOrderEl) ||
                taskOrderEl.ValueKind != JsonValueKind.Array ||
                taskOrderEl.GetArrayLength() == 0)
            {
                return (true, null);
            }

            if (!root.TryGetProperty("TaskEnabledList", out var enabled) ||
                !root.TryGetProperty("TaskDefinitions", out var definitions))
                return (true, null);

            int index = 0;
            foreach (var item in taskOrderEl.EnumerateArray())
            {
                index++;
                var id = item.GetString();
                if (string.IsNullOrWhiteSpace(id) ||
                    !enabled.TryGetProperty(id, out var flag) || flag.ValueKind != JsonValueKind.True ||
                    !definitions.TryGetProperty(id, out var task) || task.ValueKind != JsonValueKind.String)
                    continue;

                var name = task.GetString()!;
                // 首项沿用旧版的宽泛匹配，后续任务避免误拦“账户信息”等无关名称。
                bool account = name.Contains("账户") || name.Contains("帐户");
                if ((index == 1 && account) ||
                    (name.Contains("切换") && (account || name.Contains("账号") || name.Contains("帐号"))))
                    return (false, $"一条龙「{oneDragonName}」第{index}项「{name}」与助手切号冲突，请在 BetterGI 里关闭该项后再跑。");
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"读取一条龙配置失败：{path}（{ex.Message}）");
        }
    }

    /// <summary>备份 accounts.json 为 accounts.json.bak-&lt;yyyyMMdd-HHmmss&gt;，返回备份路径。</summary>
    public string BackupAccountsFile(string projectRoot)
    {
        var path = Path.Combine(projectRoot, "accounts.json");
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到 accounts.json。", path);

        var backup = Path.Combine(projectRoot, $"accounts.json.bak-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}");
        File.Copy(path, backup, overwrite: false);
        return backup;
    }

    /// <summary>
    /// 写回 accounts.json：System.Text.Json 序列化（WriteIndented），version 写 2，
    /// 丢弃 pickerSlotIndex/pickerClickX/pickerClickY（读取时未建模，序列化时自然不输出）。
    /// </summary>
    public void SaveConfig(string projectRoot, AppConfig config)
    {
        var path = Path.Combine(projectRoot, "accounts.json");
        config.Version = 2;

        JsonFile.Write(path, config, WriteOptions, newline: true);
    }

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>读取 &lt;root&gt;\User\OneDragon\*.json 里每条龙的 Name 字段，供「从副本读取」下拉。</summary>
    public List<string> ListOneDragonNames(string bgiRoot)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(bgiRoot)) return names;

        var dir = Path.Combine(bgiRoot, "User", "OneDragon");
        if (!Directory.Exists(dir)) return names;

        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            {
                try
                {
                    var json = File.ReadAllText(file);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("Name", out var nameEl) &&
                        nameEl.GetString() is string name && !string.IsNullOrWhiteSpace(name))
                    {
                        names.Add(name);
                    }
                }
                catch
                {
                    // 单个文件损坏跳过
                }
            }
        }
        catch
        {
            // 目录读不到就返回空
        }

        return names.Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 调 Get-GenshinCredSnapshotList 读取快照列表，过滤掉 Name 以 '_' 开头的安全备份，
    /// 返回 name → SnapshotInfo 的字典。
    /// </summary>
    public Dictionary<string, SnapshotInfo> LoadSnapshots(string projectRoot)
    {
        var credDir = Path.Combine(projectRoot, "out", "creds");
        var outDirEscaped = EscapePsString(credDir);

        // 每个条目输出 Name|Uid|AgeHours|IsExpired|ValueCount，用 tab 分隔；整体用换行合并。
        // 用 Invoke<string> 一次性拿到，避免多次往返。
        var script =
            "$d = '" + outDirEscaped + "'; " +
            "$list = @(Get-GenshinCredSnapshotList -OutDir $d); " +
            "$rows = @($list | ForEach-Object { " +
            "  '{0}\t{1}\t{2}\t{3}\t{4}' -f $_.Name, [string]$_.Uid, " +
            "  ([double]$_.AgeHours).ToString([Globalization.CultureInfo]::InvariantCulture), " +
            "  ([bool]$_.IsExpired), [int]$_.ValueCount }); " +
            "($rows -join \"`n\")";

        var raw = _ps.Invoke<string>(script);
        var result = new Dictionary<string, SnapshotInfo>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(raw))
            return result;

        foreach (var line in raw.Split('\n'))
        {
            var trimmed = line.Trim('\r', ' ');
            if (string.IsNullOrWhiteSpace(trimmed)) continue;

            var parts = trimmed.Split('\t');
            if (parts.Length < 3) continue;

            var name = parts[0];
            // 过滤安全备份（_ 开头）
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('_')) continue;

            var info = new SnapshotInfo
            {
                Name = name,
                Uid = parts.Length > 1 && parts[1] != "" ? parts[1] : null,
                AgeHours = parts.Length > 2 && double.TryParse(parts[2],
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var age) ? age : 0,
                IsExpired = parts.Length > 3 && bool.TryParse(parts[3], out var exp) && exp,
                ValueCount = parts.Length > 4 && int.TryParse(parts[4], out var vc) ? vc : 0,
            };
            result[name] = info;
        }

        return result;
    }

    /// <summary>把账号配置 + 快照字典合并成 ObservableCollection&lt;AccountStatus&gt;。</summary>
    public ObservableCollection<AccountStatus> BuildStatusList(
        AppConfig config, IReadOnlyDictionary<string, SnapshotInfo> snapshots)
    {
        var warnHours = config.Policy.CredentialWarnHours;
        var expireHours = config.Policy.CredentialExpireHours;

        var list = new ObservableCollection<AccountStatus>();

        foreach (var acct in config.Accounts)
        {
            var status = new AccountStatus
            {
                Id = acct.Id,
                Uid = acct.Uid,
                Snapshot = acct.Snapshot,
            };

            if (!snapshots.TryGetValue(acct.Snapshot, out var snap))
            {
                status.AgeHoursText = "—";
                status.ExpiredText = "快照缺失";
                status.StatusBrush = "#C00000"; // 红
            }
            else
            {
                status.AgeHoursText = $"{snap.AgeHours:F1}h";
                if (snap.AgeHours > expireHours)
                {
                    status.ExpiredText = "已过期";
                    status.StatusBrush = "#C00000"; // 红
                }
                else if (snap.AgeHours > warnHours)
                {
                    status.ExpiredText = "接近过期";
                    status.StatusBrush = "#C08000"; // 黄
                }
                else
                {
                    status.ExpiredText = "正常";
                    status.StatusBrush = "#008000"; // 绿
                }
            }

            list.Add(status);
        }

        return list;
    }

    /// <summary>
    /// 只读采集环境事实，供前置检查面板与 --selftest 使用。
    /// 2026-12-09 根治缺陷：原实现用 PowerShell 跑
    /// <c>Add-Type -AssemblyName System.Windows.Forms; [Screen]::AllScreens</c>，
    /// core 去 WinForms 化后 WinUI3 宿主里加载不到 System.Windows.Forms.dll，
    /// 该单点失败会把 Elevated/GameRunning/注册表等已拿到的事实一起带走。
    /// 现在：屏幕走 NativeDisplay（GetSystemMetrics P/Invoke，物理像素，无 UI 框架依赖）、
    /// 注册表走 Microsoft.Win32.Registry，四块子检查各自 try/catch——
    /// 任一块失败只让该字段回落默认值并记入 <see cref="EnvironmentFacts.Warnings"/>，
    /// 本方法绝不抛出。
    /// </summary>
    public EnvironmentFacts CollectEnvironment(string projectRoot)
    {
        var facts = new EnvironmentFacts();

        // 子检查 1：管理员令牌（lib 的 Test-IsElevated）。失败回落 false。
        try
        {
            facts.Elevated = _ps.Invoke<bool>("Test-IsElevated");
        }
        catch (Exception ex)
        {
            facts.Warnings.Add($"Elevated 检查失败，回落 false：{FirstLine(ex.Message)}");
        }

        // 子检查 2：原神/BetterGI 是否在跑（只查进程，不启动任何东西）。失败回落 false。
        try
        {
            facts.GameRunning = _ps.Invoke<bool>("(Test-GenshinGameRunning).Running");
        }
        catch (Exception ex)
        {
            facts.Warnings.Add($"GameRunning 检查失败，回落 false：{FirstLine(ex.Message)}");
        }

        // 子检查 3：主屏分辨率 + 显示器数（GetSystemMetrics，物理像素口径，见 NativeDisplay 注释）。
        // 旧的 ParseScreenInfo 解析 PowerShell 输出的用法已随之删除（不留死代码）。
        try
        {
            var (w, h) = NativeDisplay.GetPrimaryScreenSize();
            facts.ScreenWidth = w;
            facts.ScreenHeight = h;
            facts.ScreenCount = NativeDisplay.GetMonitorCount();

            if (w <= 0 || h <= 0)
                facts.Warnings.Add("屏幕分辨率读取失败：GetSystemMetrics(SM_CXSCREEN/SM_CYSCREEN) 返回 0，回落 0x0。");
            if (facts.ScreenCount <= 0)
                facts.Warnings.Add("显示器数量读取失败：GetSystemMetrics(SM_CMONITORS) 返回 0，回落 0。");
        }
        catch (Exception ex)
        {
            facts.Warnings.Add($"屏幕信息读取失败，回落 0x0/0：{FirstLine(ex.Message)}");
        }

        // 子检查 4：原神全屏注册表标记（Microsoft.Win32.Registry，不再走 PowerShell）。
        // 找不到键/值返回空串，不抛异常。
        try
        {
            facts.RegFullscreen = ReadRegFullscreen();
        }
        catch (Exception ex)
        {
            facts.Warnings.Add($"注册表全屏标记读取失败，回落空串：{FirstLine(ex.Message)}");
        }

        return facts;
    }

    /// <summary>
    /// 读 HKCU\Software\miHoYo\原神 的 "Screenmanager Is Fullscreen mode_h3981298716"。
    /// 键或值不存在返回空串（不是错误）；读取异常也收敛为空串，由调用方按需记录。
    /// </summary>
    private static string ReadRegFullscreen()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\miHoYo\原神");
        if (key is null)
            return "";

        var value = key.GetValue("Screenmanager Is Fullscreen mode_h3981298716");
        return value?.ToString() ?? "";
    }

    /// <summary>取异常消息首行，避免多行堆栈把 Warnings 撑爆。</summary>
    private static string FirstLine(string message)
        => message.Split('\n')[0].TrimEnd('\r', ' ');

    /// <summary>把单引号里的字符串安全转义成 PowerShell 单引号字面量。</summary>
    private static string EscapePsString(string s)
        => s.Replace("'", "''");
}

/// <summary>前置检查所需的只读环境事实。</summary>
public sealed class EnvironmentFacts
{
    public bool Elevated { get; set; }
    public bool GameRunning { get; set; }
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    public int ScreenCount { get; set; }
    public string RegFullscreen { get; set; } = "";

    /// <summary>
    /// 2026-12-09 新增（追加字段，不破坏既有调用方）：
    /// CollectEnvironment 各子检查失败时的原因记录（成功采集时为空）。
    /// 字段回落默认值 + 这里的原因 = 单点失败不再拖垮整包环境事实。
    /// </summary>
    public List<string> Warnings { get; set; } = new();
}
