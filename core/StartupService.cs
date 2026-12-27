
using System.Security.Principal;

namespace GenshinMulti;

/// <summary>仅控制当前用户的助手登录启动项，与 GenshinMulti-Daily 分离。</summary>
internal static class StartupService
{
    internal const string TrayArgument = "--startup-tray";
    internal static bool StartsInTray(IReadOnlyList<string> args) =>
        args.Count == 1 && string.Equals(args[0], TrayArgument, StringComparison.OrdinalIgnoreCase);

    internal const string Prefix = "GenshinMulti-Startup-";
    internal const string Owner = "GenshinMulti.App/Startup";
    private const int InteractiveToken = 3, Highest = 1, LogonTrigger = 9, ExecAction = 0;
    private const int Create = 2, Update = 4;

    internal static string UserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new InvalidOperationException("无法识别当前 Windows 用户。");
    }

    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic scheduler = Activator.CreateInstance(type)!;
        scheduler.Connect();
        return scheduler;
    }

    // 定义本身可在内存中验证，不会注册或执行任务。
    internal static object Definition(string exe, string sid)
    {
        if (!Path.IsPathFullyQualified(exe) ||
            !Path.GetFileName(exe).Equals("GenshinMulti.App.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请从安装后的双游账号助手中开启自启动。");
        dynamic definition = Connect().NewTask(0);
        definition.RegistrationInfo.Source = Owner;
        definition.RegistrationInfo.Description = "登录 Windows 时仅在系统托盘启动双游账号助手，不执行日常。";
        definition.Principal.UserId = sid;
        definition.Principal.LogonType = InteractiveToken;
        definition.Principal.RunLevel = Highest; // 与主程序的 requireAdministrator 清单一致
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = "PT0S";
        dynamic trigger = definition.Triggers.Create(LogonTrigger);
        trigger.UserId = sid;
        dynamic action = definition.Actions.Create(ExecAction);
        action.Path = exe;
        action.Arguments = TrayArgument;
        action.WorkingDirectory = Path.GetDirectoryName(exe)!;
        return definition;
    }

    private static object? Find(dynamic folder, string name)
    {
        try { return folder.GetTask(name); }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { return null; }
    }

    private static bool SameUser(string user, string sid)
    {
        if (user == sid) return true;
        if (string.IsNullOrEmpty(user)) return false;
        try { return new NTAccount(user).Translate(typeof(SecurityIdentifier)).Value == sid; }
        catch (IdentityNotMappedException) { return false; }
    }

    internal static bool Matches(object taskDefinition, string exe, string sid)
    {
        dynamic d = taskDefinition;
        if (d.RegistrationInfo.Source != Owner || d.Actions.Count != 1 || d.Triggers.Count != 1)
            return false;
        dynamic action = d.Actions.Item(1);
        dynamic trigger = d.Triggers.Item(1);
        return action.Type == ExecAction && trigger.Type == LogonTrigger &&
            string.Equals((string)action.Path, exe, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace((string?)action.Arguments) || (string)action.Arguments == TrayArgument) &&
            SameUser((string)trigger.UserId, sid) &&
            SameUser((string)d.Principal.UserId, sid) && d.Principal.LogonType == InteractiveToken &&
            d.Principal.RunLevel == Highest;
    }

    // 不写入第二份开关状态，页面每次打开都读取 Windows 的实际注册状态。
    internal static bool State(bool? requested = null)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法取得程序路径。");
        string sid = UserSid();
        string name = Prefix + sid;
        dynamic folder = Connect().GetFolder(@"\");
        dynamic? task = Find((object)folder, name);
        if (task is not null && !Matches((object)task.Definition, exe, sid))
            throw new InvalidOperationException("同名启动项与当前安装不匹配，未对其做任何更改。");

        if (!requested.HasValue)
            return task is not null && (bool)task.Enabled && (bool)task.Definition.Triggers.Item(1).Enabled;
        if (requested.Value)
        {
            if (!File.Exists(exe)) throw new FileNotFoundException("找不到助手主程序。", exe);
            folder.RegisterTaskDefinition(name, Definition(exe, sid), task is null ? Create : Update,
                sid, null, InteractiveToken, null);
        }
        else if (task is not null)
        {
            folder.DeleteTask(name, 0);
        }
        return State();
    }
}




