using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ServiceLib.Models.Entities;
using ServiceLib.ViewModels;

namespace v2rayN.WinUI.Views;

public sealed class RoutingSettingsView : UserControl
{
    public RoutingSettingsView(Func<ServiceLib.Enums.EViewAction, object?, Task<bool>> updateView)
    {
        var customRules = new RoutingRuleSettingViewModel(new RoutingItem(), updateView, independentRules: true);
        var root = new Grid { RowSpacing = 12 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Spacing = 4 };
        header.Children.Add(new TextBlock
        {
            Text = "自定义分流规则",
            FontSize = 20,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        header.Children.Add(new TextBlock
        {
            Text = "单独添加网站的直连、代理或阻断规则，优先于所选基础方案。修改后自动保存并重新加载，对新连接生效。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Opacity = 0.75
        });
        root.Children.Add(header);

        var editor = new RoutingRuleEditorView(customRules);
        var editorPanel = new Border
        {
            Style = (Style)Application.Current.Resources["PanelStyle"],
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12),
            Child = editor
        };
        Grid.SetRow(editorPanel, 1);
        root.Children.Add(editorPanel);

        var presets = new Expander
        {
            Header = new TextBlock
            {
                Text = "基础路由方案与高级设置",
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            },
            Style = (Style)Application.Current.Resources["SettingsSectionExpanderStyle"],
            Content = new DynamicCollectionView(new RoutingSettingViewModel(updateView), "RoutingItems", "SelectedSource")
            {
                Height = 220
            }
        };
        Grid.SetRow(presets, 2);
        root.Children.Add(presets);
        Content = root;
        Loaded += async (_, _) => await customRules.LoadNodeNamesAsync();
    }
}