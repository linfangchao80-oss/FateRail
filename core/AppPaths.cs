using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace GenshinMulti;

/// <summary>
/// 定位「真实的」程序所在目录。
/// </summary>
/// <remarks>
/// 不能直接用 <see cref="AppContext.BaseDirectory"/>：本项目用
/// PublishSingleFile + IncludeAllContentForSelfExtract 发布（PowerShell SDK 在单文件
/// 内嵌模式下会崩，必须解压到磁盘，见 build.ps1 注释），此时
/// AppContext.BaseDirectory 指向的是 %TEMP%\.net\GenshinMulti\&lt;hash&gt;\ 解压目录，
/// 而不是用户双击的 exe 所在目录。用它向上找 lib\GenshinCred.psm1 必然找不到。
/// 因此优先用 ProcessPath / 入口程序集位置，最后才回退到 BaseDirectory。
/// </remarks>
// 2026-12-09 抽取 core 类库：原为 internal，WPF 工程（App/MainWindow/NotifyIconHost）
// 跨程序集也要用它定位 exe 目录，故提升为 public（改动最小的兼容方案）。
public static class AppPaths
{
    private static readonly Lazy<string> LazyBaseDirectory = new(Resolve, isThreadSafe: true);

    /// <summary>真实 exe 所在目录（末尾带分隔符，与 AppContext.BaseDirectory 语义一致）。</summary>
    public static string BaseDirectory => LazyBaseDirectory.Value;

    private static string Resolve()
    {
        // 0) 若当前进程是被通用宿主（dotnet.exe）拉起来的（开发期 `dotnet GenshinMulti.dll`），
        //    MainModule 会指向 dotnet.exe 的安装目录，那不是我们的目录，必须跳过。
        try
        {
            var main = Process.GetCurrentProcess().MainModule;
            var fileName = main?.FileName;
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                var baseName = Path.GetFileNameWithoutExtension(fileName);
                if (!string.Equals(baseName, "dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    var dir = Path.GetDirectoryName(fileName);
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                        return EnsureTrailingSeparator(dir);
                }
            }
        }
        catch
        {
            // 拿不到就继续往下试。
        }

        // 1) 非单文件 / 由 dotnet.exe 宿主时，入口程序集所在目录就是我们的目录。
        try
        {
            var location = Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrWhiteSpace(location))
            {
                var dir = Path.GetDirectoryName(location);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    return EnsureTrailingSeparator(dir);
            }
        }
        catch
        {
            // 忽略。
        }

        // 2) 兜底：BaseDirectory（单文件解压模式下是解压目录）。
        return EnsureTrailingSeparator(AppContext.BaseDirectory);
    }

    private static string EnsureTrailingSeparator(string dir)
        => dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
}
