using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GenshinMulti;

public static class GenshinPath
{
    public static string? Error(GameConfig? game)
    {
        const string hint = "请到「原神设置」选择 YuanShen.exe，然后保存并验证。";
        var exe = game?.Exe;
        if (string.IsNullOrWhiteSpace(exe)) return "尚未设置原神游戏路径。" + hint;
        if (!Path.IsPathFullyQualified(exe) || !string.Equals(Path.GetFileName(exe), "YuanShen.exe", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(exe)) return "原神程序不存在或文件名错误。" + hint;
        if (!string.IsNullOrWhiteSpace(game!.WorkDir) && !Directory.Exists(game.WorkDir))
            return "原神工作目录不存在。" + hint;
        return null;
    }

    public static void Require(GameConfig? game)
    {
        if (Error(game) is string error) throw new InvalidOperationException(error);
    }

    public static string? Detect(string? saved)
    {
        if (Error(new GameConfig { Exe = saved ?? "" }) == null) return saved;
        foreach (var process in Process.GetProcessesByName("YuanShen"))
        {
            using (process)
            try
            {
                var exe = process.MainModule?.FileName;
                if (exe != null && Error(new GameConfig { Exe = exe }) == null) return exe;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
            foreach (var parent in new[]{"", "游戏", "Games", "Program Files", "Program Files (x86)"})
            foreach (var sub in new[]{@"原神\Genshin Impact Game", @"miHoYo Launcher\games\Genshin Impact Game",
                @"米哈游启动器\games\Genshin Impact Game", "Genshin Impact Game", "原神"})
            {
                var exe = Path.Combine(d.Name, parent, sub, "YuanShen.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        return null;
    }

    public static string Save(string root, string input)
    {
        var exe = input.Trim().Trim('"');
        if (Directory.Exists(exe)) exe = Path.Combine(exe, "YuanShen.exe");
        Require(new GameConfig { Exe = exe });
        exe = Path.GetFullPath(exe);
        var path = Path.Combine(root,"accounts.json");
        var original = JsonFile.Read(path);
        var doc = JsonNode.Parse(original, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })!.AsObject();
        var game = (doc["game"] ??= new JsonObject()).AsObject();
        game["exe"] = exe;
        game["workDir"] = Path.GetDirectoryName(exe);
        if (JsonFile.Read(path) != original) throw new IOException("账号配置刚刚发生变化，请重试。");
        JsonFile.Write(path, doc, new JsonSerializerOptions { WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }, newline:true);
        return exe;
    }
}
