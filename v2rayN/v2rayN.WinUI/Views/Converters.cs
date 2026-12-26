using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace v2rayN.WinUI.Views;

/// <summary>把组件更新状态类别映射为主题画刷。parameter=foreground 取实色，否则取标签底色。</summary>
public sealed class StatusKindBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var kind = value as string ?? "idle";
        var key = (parameter as string) switch
        {
            "foreground" => kind switch
            {
                "up" => "StateUpBrush",
                "available" => "StateAvailableBrush",
                "busy" => "StateBusyBrush",
                "failed" => "StateFailedBrush",
                _ => "StateIdleBrush"
            },
            _ => kind switch
            {
                "up" => "StateUpTagBrush",
                "available" => "StateAvailableTagBrush",
                "busy" => "StateBusyTagBrush",
                "failed" => "StateFailedTagBrush",
                _ => "StateIdleTagBrush"
            }
        };
        var app = Application.Current;
        if (app is null)
        {
            return null!;
        }
        var themeKey = app.RequestedTheme == ApplicationTheme.Dark ? "Dark" : "Light";
        if (!app.Resources.ThemeDictionaries.TryGetValue(themeKey, out var themeDict)
            || themeDict is not ResourceDictionary themeResources
            || !themeResources.TryGetValue(key, out var found))
        {
            return null!;
        }
        return found as Brush ?? null!;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class EnabledStateTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? "已启用" : "已停用";

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class SubscriptionUpdateTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var seconds = value is long ticks ? ticks : 0;
        if (seconds <= 0)
        {
            return "尚未更新";
        }
        try
        {
            return $"更新于 {DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime:yyyy-MM-dd HH:mm}";
        }
        catch (ArgumentOutOfRangeException)
        {
            return "尚未更新";
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class EmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is int count && count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

/// <summary>取组件显示名的首字母，用作台账行的字形标识。</summary>
public sealed class InitialLetterConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is string text && text.Length > 0)
        {
            return text[..1].ToUpperInvariant();
        }
        return string.Empty;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}