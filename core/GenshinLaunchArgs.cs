using System;
using System.Collections.Generic;
using System.Text;

namespace GenshinMulti;

/// <summary>
/// 原神全局统一启动参数的轻量拆分与安全校验（仅用于拉起 YuanShen.exe）。
/// </summary>
public static class GenshinLaunchArgs
{
    public const int MaxLength = 1024;

    public const string Preset1080pBorderless =
        "-popupwindow -screen-fullscreen 0 -screen-width 1920 -screen-height 1080";

    /// <summary>
    /// 拆分并校验启动参数字符串：
    /// - 空白返回空数组（严格保持默认无参启动）；
    /// - 拦截换行、控制字符及 ; | &amp; ` &lt; &gt; $( ${ 等危险命令注入字符；
    /// - 支持双引号与单引号包裹含空格参数，双引号内支持 \" 与 \\ 转义。
    /// </summary>
    public static (bool Ok, string[] Args, string? Error) TryParse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (true, Array.Empty<string>(), null);

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxLength)
            return (false, Array.Empty<string>(), $"启动参数长度不能超过 {MaxLength} 个字符。");

        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c == '\r' || c == '\n')
                return (false, Array.Empty<string>(), "启动参数不能包含换行符。");
            if (c == '\0' || (char.IsControl(c) && c != '\t'))
                return (false, Array.Empty<string>(), "启动参数包含非法控制字符。");
            if (c is ';' or '|' or '&' or '`' or '<' or '>')
                return (false, Array.Empty<string>(), $"启动参数包含不允许的特殊字符「{c}」。");
            if (c == '$' && i + 1 < trimmed.Length && trimmed[i + 1] is '(' or '{')
                return (false, Array.Empty<string>(), $"启动参数包含不允许的表达式语法「${trimmed[i + 1]}」。");
        }

        var args = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        var tokenStarted = false;

        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (quote == '\0')
            {
                if (c is ' ' or '\t')
                {
                    if (tokenStarted)
                    {
                        if (current.Length == 0)
                            return (false, Array.Empty<string>(), "启动参数包含空的引号项，请检查。");
                        args.Add(current.ToString());
                        current.Clear();
                        tokenStarted = false;
                    }
                }
                else if (c is '"' or '\'')
                {
                    quote = c;
                    tokenStarted = true;
                }
                else
                {
                    current.Append(c);
                    tokenStarted = true;
                }
            }
            else
            {
                if (quote == '"' && c == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] is '"' or '\\')
                {
                    current.Append(trimmed[++i]);
                }
                else if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }
            }
        }

        if (quote != '\0')
            return (false, Array.Empty<string>(), "启动参数中存在未闭合的引号，请检查。");

        if (tokenStarted)
        {
            if (current.Length == 0)
                return (false, Array.Empty<string>(), "启动参数包含空的引号项，请检查。");
            args.Add(current.ToString());
        }

        return (true, args.ToArray(), null);
    }

    /// <summary>校验并拆分参数，失败时抛出带明确中文说明的异常。</summary>
    public static string[] ParseOrThrow(string? raw)
    {
        var (ok, args, error) = TryParse(raw);
        if (!ok)
            throw new InvalidOperationException(error ?? "原神启动参数无效。");
        return args;
    }

    /// <summary>将拆分后的参数格式化为可读日志文本（含空格或引号的项自动加双引号）。</summary>
    public static string FormatForLog(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return "";
        var sb = new StringBuilder();
        for (var i = 0; i < args.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            var arg = args[i];
            var needQuote = false;
            foreach (var c in arg)
            {
                if (char.IsWhiteSpace(c) || c == '"')
                {
                    needQuote = true;
                    break;
                }
            }

            if (!needQuote)
            {
                sb.Append(arg);
            }
            else
            {
                sb.Append('"');
                sb.Append(arg.Replace("\\", "\\\\").Replace("\"", "\\\""));
                sb.Append('"');
            }
        }
        return sb.ToString();
    }
}
