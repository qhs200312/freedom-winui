using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using ServiceLib.Services.IpQuality;

namespace v2rayN.WinUI.Controls;

public sealed class IpQualityLabel : UserControl
{
    private TextBlock _text = new();
    private string? _colorKey;
    public static readonly DependencyProperty ResultProperty = DependencyProperty.Register(nameof(Result),
        typeof(IpQualityResult), typeof(IpQualityLabel), new PropertyMetadata(null, Changed));
    public IpQualityResult? Result
    {
        get => (IpQualityResult?)GetValue(ResultProperty);
        set => SetValue(ResultProperty, value);
    }

    public IpQualityLabel()
    {
        Content = _text;
        IsTabStop = false;
        Loaded += (_, _) => Render();
    }

    private static void Changed(DependencyObject owner, DependencyPropertyChangedEventArgs _) =>
        ((IpQualityLabel)owner).Render();

    private void Render()
    {
        var result = Result;
        Visibility = result == null ? Visibility.Collapsed : Visibility.Visible;
        var key = result?.Grade switch
        {
            IpQualityGrade.Excellent => "SystemFillColorSuccessBrush",
            IpQualityGrade.Risk => "SystemFillColorCriticalBrush",
            _ => "TextFillColorPrimaryBrush"
        };
        if (_colorKey != key)
        {
            // A ThemeResource expression follows this element's theme, including runtime and per-window overrides.
            _text = (TextBlock)XamlReader.Load(
                "<TextBlock xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" "
                + $"FontSize=\"13\" TextWrapping=\"NoWrap\" Foreground=\"{{ThemeResource {key}}}\" />");
            Content = _text;
            _colorKey = key;
        }
        _text.Text = result?.Label ?? "";
        ToolTipService.SetToolTip(this, result == null ? null :
            $"按网络类型与风险标识分类，不代表所有网站认可的纯净 IP。\n来源：{result.Source}\n"
            + $"组织：{result.Organization ?? "未知"} · {result.Asn ?? "ASN 未知"}\n"
            + $"检测时间：{result.CheckedAt.ToLocalTime():yyyy-MM-dd HH:mm}\n"
            + string.Join("\n", result.Failures.Select(f => $"{f.Source}: {f.Reason}")));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, _text.Text);
    }
}
