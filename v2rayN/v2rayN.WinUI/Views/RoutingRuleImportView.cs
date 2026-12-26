using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ServiceLib.Models.Dto;
using ServiceLib.Services;

namespace v2rayN.WinUI.Views;

public sealed class RoutingRuleImportView : UserControl
{
    public RoutingRuleImportView(RoutingRuleImportOptions options, IReadOnlyList<RoutingNodeChoice> choices,
        Action<bool> complete)
    {
        var result = options.Result;
        var panel = new StackPanel { Spacing = 16, MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock
        {
            Text = $"{(result.IsClassical ? "Clash Classical YAML" : "JSON 路由规则")} · {result.EntryCount} 项"
                + (result.DuplicateCount > 0 ? $" · 重复 {result.DuplicateCount} 项" : string.Empty),
            TextWrapping = TextWrapping.Wrap
        });
        ComboBox? outbound = null;
        if (result.IsClassical)
        {
            outbound = new ComboBox
            {
                Header = "这些规则使用的出口", ItemsSource = choices,
                DisplayMemberPath = nameof(RoutingNodeChoice.DisplayName),
                SelectedValuePath = nameof(RoutingNodeChoice.Tag), SelectedValue = options.OutboundTag,
                HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 280, MaxWidth = 640
            };
            panel.Children.Add(outbound);
            panel.Children.Add(new TextBlock
            {
                Text = "文件只定义匹配目标。命中这些域名或 IP 时，统一使用上面选择的出口。",
                TextWrapping = TextWrapping.Wrap
            });
        }
        var mode = new ComboBox
        {
            Header = $"导入方式（现有 {options.ExistingCount} 条规则）",
            ItemsSource = result.IsClassical
                ? new[] { "追加到现有规则（放在默认兜底规则之前）", "替换全部现有规则" }
                : new[] { "追加到现有规则末尾", "替换全部现有规则" },
            SelectedIndex = options.Replace ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        panel.Children.Add(mode);
        panel.Children.Add(new TextBlock
        {
            Text = $"将导入 {result.EntryCount - result.DuplicateCount} 项，显示为 {result.Rules.Count} 条规则。"
                + "同一规则内的域名或 IP 均为任选其一匹配；编辑和导出仍保留完整内容。",
            TextWrapping = TextWrapping.Wrap
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var import = new Button { Content = "导入", IsEnabled = outbound == null || outbound.SelectedItem != null };
        if (outbound != null) outbound.SelectionChanged += (_, _) => import.IsEnabled = outbound.SelectedItem != null;
        import.Click += (_, _) =>
        {
            options.Replace = mode.SelectedIndex == 1;
            if (outbound?.SelectedValue is string tag) options.OutboundTag = tag;
            complete(true);
        };
        var cancel = new Button { Content = "取消" };
        cancel.Click += (_, _) => complete(false);
        buttons.Children.Add(import);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
    }
}
