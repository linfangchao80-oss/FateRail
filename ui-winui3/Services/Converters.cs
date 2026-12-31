using System;
using System.Globalization;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace GenshinMulti.App.Services;

/// <summary>
/// 十六进制颜色字符串（core 的 AccountStatus.StatusBrush / LastLoginBrush 形如 "#008000"）→ Brush。
/// WPF 能自动把 hex 字符串转成 Brush，WinUI3 绑定不行，必须走 IValueConverter。
/// 顺带把 core 的白底旧配色（#008000/#208020/#C08000/#C87800/#C00000/#888888）
/// 映射到本主题亮色（Success/Warn/Danger/TextTertiary），保证深色主题下可读。
/// </summary>
public sealed class HexToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => FromHex(value as string);

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException("HexToBrushConverter 只支持单向绑定。");

    /// <summary>优先从应用资源取共享语义画刷，确保主题热切换时原地变色；非 UI/单测环境返回 null。</summary>
    private static SolidColorBrush? TryGetThemeBrush(string key)
    {
        try
        {
            if (Microsoft.UI.Xaml.Application.Current?.Resources is { } res &&
                res.TryGetValue(key, out var obj) && obj is SolidColorBrush brush)
                return brush;
        }
        catch
        {
            // 非 UI / 单测环境回退静态色值
        }
        return null;
    }

    /// <summary>把 "#RRGGBB" 转成 Brush；语义色优先返回共享画刷以配合主题实时切换，识别不了的值给中性灰兜底，绝不抛异常。</summary>
    public static SolidColorBrush FromHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return TryGetThemeBrush("TextTertiaryBrush") ?? FromThemeHex("#7C8AA8");

        var t = hex.Trim();

        // core 旧配色与主题语义色 → 优先返回共享画刷（热切换主题时同步变色）
        switch (t.ToUpperInvariant())
        {
            case "#008000":
            case "#208020":
            case "#4ADE80":
                return TryGetThemeBrush("SuccessBrush") ?? FromThemeHex("#4ADE80");   // SuccessColor：绿
            case "#C08000":
            case "#C87800":
            case "#FBBF24":
                return TryGetThemeBrush("WarnBrush") ?? FromThemeHex("#FBBF24");      // WarnColor：黄/橙
            case "#C00000":
            case "#F87171":
                return TryGetThemeBrush("DangerBrush") ?? FromThemeHex("#F87171");    // DangerColor：红
            case "#888888":
            case "#7C8AA8":
                return TryGetThemeBrush("TextTertiaryBrush") ?? FromThemeHex("#7C8AA8"); // TextTertiaryColor：灰
        }

        return FromThemeHex(t);
    }

    /// <summary>解析 "#RRGGBB" / "#AARRGGBB"；失败给中性灰。</summary>
    private static SolidColorBrush FromThemeHex(string hex)
    {
        try
        {
            var s = hex.Trim().TrimStart('#');
            if (s.Length == 6 || s.Length == 8)
            {
                var rgb = uint.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                byte a = s.Length == 8 ? (byte)((rgb >> 24) & 0xFF) : (byte)0xFF;
                var c = Windows.UI.Color.FromArgb(
                    a,
                    (byte)((rgb >> 16) & 0xFF),
                    (byte)((rgb >> 8) & 0xFF),
                    (byte)(rgb & 0xFF));
                return new SolidColorBrush(c);
            }
        }
        catch
        {
            // 解析失败走兜底
        }
        return new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x7C, 0x8A, 0xA8));
    }
}

/// <summary>
/// 「上次结果」文本（success/partial/failed/skipped/cancelled…）→ Brush：
/// success 绿 / partial 黄 / failed 红 / 其余灰（与旧 WPF RunSingle 之后的着色语义一致）。
/// 说明：XAML 里**不能**实例化本工程的转换器类型（XamlCompiler pass2 拿不到 LocalAssembly 会 NRE，
/// 实测 WMC9999），所以页面走「行 VM 预计算 Brush」，本类保留静态入口供 VM 调用。
/// </summary>
public sealed class ResultToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => FromResult(value as string);

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException("ResultToBrushConverter 只支持单向绑定。");

    /// <summary>结果文本 → Brush（行 VM 用）。</summary>
    public static SolidColorBrush FromResult(string? result)
        => result?.Trim().ToLowerInvariant() switch
        {
            "success" => HexToBrushConverter.FromHex("#4ADE80"),
            "partial" => HexToBrushConverter.FromHex("#FBBF24"),
            "failed" => HexToBrushConverter.FromHex("#F87171"),
            _ => HexToBrushConverter.FromHex("#7C8AA8"),
        };
}
