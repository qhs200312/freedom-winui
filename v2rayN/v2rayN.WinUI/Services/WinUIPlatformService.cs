using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using ServiceLib.Common;
using ServiceLib.Enums;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Dto;
using ServiceLib.Models.Entities;
using ServiceLib.Resx;
using ServiceLib.ViewModels;
using v2rayN.WinUI.Views;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace v2rayN.WinUI.Services;

public sealed class WinUIPlatformService
{
    private readonly Window _window;
    private readonly Stack<DialogContext> _dialogs = [];
    private readonly object _logLock = new();
    private readonly StringBuilder _logBuffer = new();
    private Action<string>? _logSink;

    public MainWindowViewModel? MainViewModel { get; set; }
    public ProfilesViewModel? ProfilesViewModel { get; set; }
    public Action? FocusProfiles { get; set; }
    public Action<string>? ShowMessage { get; set; }
    public Func<Task>? CheckApplicationUpdateAsync { get; set; }
    public Func<UpdateStatusSnapshot>? ApplicationUpdateStatus { get; set; }
    public Func<IReadOnlyList<UpdateStatusSnapshot>>? ComponentUpdateStatuses { get; set; }
    public bool IsDialogOpen => _dialogs.Count > 0;
    public Action<string>? LogSink
    {
        get => _logSink;
        set
        {
            string buffered;
            lock (_logLock)
            {
                _logSink = value;
                buffered = _logBuffer.ToString();
            }
            if (value is not null && buffered.Length > 0)
            {
                value(buffered);
            }
        }
    }

    public WinUIPlatformService(Window window)
    {
        _window = window;
    }

    public async Task<bool> HandleAsync(EViewAction action, object? value)
    {
        switch (action)
        {
            case EViewAction.CloseWindow:
                if (_dialogs.TryPeek(out var closeContext))
                {
                    if (closeContext.CompleteInline(true))
                    {
                        return true;
                    }
                    closeContext.Saved = true;
                    closeContext.Dialog.Hide();
                }
                return true;

            case EViewAction.ShowYesNo:
                return await ConfirmAsync(value as string ?? ResUI.RemoveServer);

            case EViewAction.AddBatchRoutingRulesYesNo:
                return await ConfirmAsync(ResUI.AddBatchRoutingRulesYesNo);

            case EViewAction.SetClipboardData:
                SetClipboardText(value?.ToString());
                return true;

            case EViewAction.AddServerViaClipboard:
                if (MainViewModel is not null && await GetClipboardTextAsync() is { Length: > 0 } clipboardServer)
                {
                    await MainViewModel.AddServerViaClipboardAsync(clipboardServer);
                }
                return true;

            case EViewAction.ScanScreenTask:
                if (MainViewModel is not null)
                {
                    var handle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
                    ShowWindowNative(handle, 0);
                    await Task.Delay(300);
                    var capture = CaptureDesktop();
                    ShowWindowNative(handle, 9);
                    await MainViewModel.ScanScreenResult(capture);
                }
                return true;

            case EViewAction.ScanImageTask:
                if (MainViewModel is not null && await PickOpenFileAsync([".png", ".jpg", ".jpeg", ".bmp"]) is { } imagePath)
                {
                    await MainViewModel.ScanImageResult(imagePath);
                }
                return true;

            case EViewAction.SaveFileDialog:
                if (ProfilesViewModel is not null && value is ProfileItem profile && await PickSaveFileAsync("config.json", ".json") is { } configPath)
                {
                    await ProfilesViewModel.Export2ClientConfigResult(configPath, profile);
                    return true;
                }
                return false;

            case EViewAction.ProfilesFocus:
                FocusProfiles?.Invoke();
                return true;

            case EViewAction.DispatcherRefreshServersBiz:
                FocusProfiles?.Invoke();
                return true;

            case EViewAction.ShareServer:
            case EViewAction.ShareSub:
                await ShowQrCodeAsync(value?.ToString());
                return true;

            case EViewAction.AddServerWindow when value is ProfileItem server:
                return await ShowFormDialogAsync(GetServerTitle(server), new AddServerViewModel(server, HandleAsync));

            case EViewAction.AddServer2Window when value is ProfileItem customServer:
                return await ShowFormDialogAsync("自定义配置", new AddServer2ViewModel(customServer, HandleAsync));

            case EViewAction.AddGroupServerWindow when value is ProfileItem groupServer:
                return await ShowGroupDialogAsync(groupServer);

            case EViewAction.SubEditWindow when value is SubItem subscription:
                return await ShowFormDialogAsync("订阅编辑", new SubEditViewModel(subscription, HandleAsync));

            case EViewAction.SubSettingWindow:
                return await ShowCollectionDialogAsync("订阅设置", new SubSettingViewModel(HandleAsync), "SubItems", "SelectedSource");

            case EViewAction.OptionSettingWindow:
                return await ShowFormDialogAsync("参数设置", new OptionSettingViewModel(HandleAsync), 1120);

            case EViewAction.DNSSettingWindow:
                return await ShowFormDialogAsync("DNS 设置", new DNSSettingViewModel(HandleAsync), 1080);

            case EViewAction.FullConfigTemplateWindow:
                return await ShowFormDialogAsync("完整配置模板", new FullConfigTemplateViewModel(HandleAsync), 1120);

            case EViewAction.GlobalHotkeySettingWindow:
                return await ShowFormDialogAsync("全局热键", new GlobalHotkeySettingViewModel(HandleAsync), 920);

            case EViewAction.RoutingSettingWindow:
                return await ShowDialogAsync("路由设置", new object(), CreateRoutingView(), 1080);

            case EViewAction.RoutingRuleSettingWindow when value is RoutingItem routing:
                return await ShowRoutingRuleDialogAsync(routing);

            case EViewAction.ChooseRoutingApplication when value is RoutingRuleDetailsViewModel details:
                if (await PickOpenFileAsync([".exe"]) is { } application) details.AddApplication(application);
                return true;

            case EViewAction.RoutingDefaultNodeWindow or EViewAction.RoutingRuleDetailsWindow
                or EViewAction.RoutingWebsiteRuleWindow when value is RulesItem rule:
                if (_dialogs.TryPeek(out var routingContext) && routingContext.ViewModel is RoutingRuleSettingViewModel)
                {
                    return await ShowInlineRoutingRuleDetailsAsync(routingContext, rule,
                        action == EViewAction.RoutingDefaultNodeWindow,
                        action == EViewAction.RoutingWebsiteRuleWindow);
                }
                var detailsViewModel = new RoutingRuleDetailsViewModel(rule, HandleAsync,
                    action == EViewAction.RoutingDefaultNodeWindow,
                    action == EViewAction.RoutingWebsiteRuleWindow);
                await detailsViewModel.LoadOutboundChoicesAsync();
                return await ShowDialogAsync(detailsViewModel.WebsiteOnly ? "网站分流" : "路由规则详情", detailsViewModel,
                    new RoutingRuleDetailsView(detailsViewModel), detailsViewModel.WebsiteOnly ? 560 : 1120);

            case EViewAction.ImportRulesFromFile:
                if (GetRoutingRuleViewModel(value) is { } ruleVm &&
                    await PickOpenFileAsync([".json", ".yaml", ".yml"]) is { } rulesPath)
                {
                    await ruleVm.ImportRulesFromFileAsync(rulesPath);
                }
                return true;

            case EViewAction.RoutingImportOptions when value is RoutingRuleImportOptions importOptions:
                var choices = importOptions.Result.IsClassical
                    ? await ServiceLib.Services.RoutingNodeSelection.LoadChoicesAsync(importOptions.OutboundTag) : [];
                return await ShowDialogAsync("导入分流规则", importOptions,
                    new RoutingRuleImportView(importOptions, choices, CompleteImportDialog), 720, fitWindow: true);

            case EViewAction.RoutingImportUrl when value is RoutingRuleImportSource importSource:
                return await ShowRoutingImportUrlAsync(importSource);

            case EViewAction.ImportRulesFromClipboard:
                if (GetRoutingRuleViewModel(value) is { } clipboardVm &&
                    GetClipboardText() is { Length: > 0 } rulesText)
                {
                    await clipboardVm.ImportRulesFromClipboardAsync(rulesText);
                }
                return true;

            case EViewAction.BrowseServer:
                if (_dialogs.TryPeek(out var browseContext) && browseContext.ViewModel is AddServer2ViewModel customVm &&
                    await PickOpenFileAsync([".json", ".yaml", ".yml"]) is { } customPath)
                {
                    customVm.SelectedSource.Address = customPath;
                }
                return true;

            case EViewAction.DispatcherShowMsg:
                if (value is string logText)
                {
                    AppendLog(logText);
                }

                return true;

            case EViewAction.InitSettingFont:
            case EViewAction.DispatcherRefreshIcon:
                return true;
        }

        return true;
    }

    public void ClearLogHistory()
    {
        lock (_logLock) _logBuffer.Clear();
    }

    private void AppendLog(string text)
    {
        Action<string>? sink;
        lock (_logLock)
        {
            _logBuffer.Append(text);
            if (_logBuffer.Length > 500_000)
            {
                _logBuffer.Remove(0, _logBuffer.Length - 400_000);
            }
            sink = _logSink;
        }
        sink?.Invoke(text);
    }

    public DynamicFormView CreateSettingsView()
    {
        return new(new OptionSettingViewModel(HandleAsync), collapseSections: true);
    }

    public DynamicFormView CreateDnsView()
    {
        return new(new DNSSettingViewModel(HandleAsync), collapseSections: true);
    }

    public DynamicFormView CreateTemplateView()
    {
        return new(new FullConfigTemplateViewModel(HandleAsync), collapseSections: true);
    }

    public DynamicFormView CreateHotkeyView()
    {
        return new(new GlobalHotkeySettingViewModel(HandleAsync), collapseSections: true);
    }

    public UIElement CreateBackupView()
    {
        var viewModel = new BackupAndRestoreViewModel(HandleAsync);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var bar = new CommandBar { DefaultLabelPosition = CommandBarDefaultLabelPosition.Right, IsOpen = false, IsDynamicOverflowEnabled = false };
        var localBackup = new AppBarButton { Label = "本地备份", Icon = new SymbolIcon(Symbol.Save) };
        localBackup.Click += async (_, _) =>
        {
            if (await PickSaveFileAsync("freedom-backup.zip", ".zip") is { } file)
            {
                await viewModel.LocalBackup(file);
            }
        };
        var localRestore = new AppBarButton { Label = "本地还原", Icon = new SymbolIcon(Symbol.OpenFile) };
        localRestore.Click += async (_, _) =>
        {
            if (await PickOpenFileAsync([".zip"]) is { } file)
            {
                await viewModel.LocalRestore(file);
            }
        };
        bar.PrimaryCommands.Add(localBackup);
        bar.PrimaryCommands.Add(localRestore);
        root.Children.Add(bar);
        var form = new DynamicFormView(viewModel, collapseSections: true);
        Grid.SetRow(form, 1);
        root.Children.Add(form);
        return root;
    }
    public DynamicCollectionView CreateSubscriptionView()
    {
        return new(new SubSettingViewModel(HandleAsync), "SubItems", "SelectedSource");
    }

    public RoutingSettingsView CreateRoutingView()
    {
        return new(HandleAsync);
    }

    public UpdateManagerView CreateUpdateView()
    {
        return new(new CheckUpdateViewModel(HandleAsync, includeAppUpdates: false,
                reloadCore: MainViewModel == null ? null : MainViewModel.Reload),
            CheckApplicationUpdateAsync, ApplicationUpdateStatus, ComponentUpdateStatuses);
    }

    public Task<bool> ShowDiagnosticDialogAsync(string title, UIElement content)
        => ShowDialogAsync(title, new object(), content, 620);

    private async Task<bool> ShowFormDialogAsync(string title, object viewModel, double width = 920)
    {
        return await ShowDialogAsync(title, viewModel, new DynamicFormView(viewModel), width);
    }

    private async Task<bool> ShowCollectionDialogAsync(string title, object viewModel, string collection, string selected, double width = 980)
    {
        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });
        var list = new DynamicCollectionView(viewModel, collection, selected);
        content.Children.Add(list);
        var form = new DynamicFormView(viewModel, false);
        Grid.SetRow(form, 1);
        content.Children.Add(form);
        return await ShowDialogAsync(title, viewModel, content, width);
    }

    private async Task<bool> ShowRoutingRuleDialogAsync(RoutingItem routing)
    {
        var viewModel = new RoutingRuleSettingViewModel(routing, HandleAsync);
        await viewModel.LoadNodeNamesAsync();
        return await ShowDialogAsync("路由规则", viewModel, new RoutingRuleEditorView(viewModel), 1120);
    }

    private RoutingRuleSettingViewModel? GetRoutingRuleViewModel(object? value) =>
        value as RoutingRuleSettingViewModel
        ?? (_dialogs.TryPeek(out var context) ? context.ViewModel as RoutingRuleSettingViewModel : null);

    private void CompleteImportDialog(bool accepted)
    {
        if (!_dialogs.TryPeek(out var context)) return;
        if (context.CompleteInline(accepted)) return;
        context.Saved = accepted;
        context.Dialog.Hide();
    }

    private Task<bool> ShowRoutingImportUrlAsync(RoutingRuleImportSource source)
    {
        var panel = new StackPanel { Spacing = 16, MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };
        var url = new TextBox
        {
            Header = "规则文件链接", Text = source.Url, MinWidth = 240, MaxWidth = 640,
            PlaceholderText = "https://…/rules.yaml"
        };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var download = new Button { Content = "读取规则" };
        download.Click += (_, _) =>
        {
            try
            {
                source.Url = ServiceLib.Services.RoutingRuleImporter.NormalizeSourceUrl(url.Text.Trim()).AbsoluteUri;
                CompleteImportDialog(true);
            }
            catch (InvalidDataException ex) { error.Text = ex.Message; }
        };
        var cancel = new Button { Content = "取消" };
        cancel.Click += (_, _) => CompleteImportDialog(false);
        buttons.Children.Add(download);
        buttons.Children.Add(cancel);
        panel.Children.Add(url);
        panel.Children.Add(new TextBlock
        {
            Text = "支持 JSON 和 Clash Classical YAML，也可以直接粘贴 GitHub 文件页面链接。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(error);
        panel.Children.Add(buttons);
        return ShowDialogAsync("从链接导入分流规则", source, panel, 720, fitWindow: true);
    }

    private async Task<bool> ShowInlineRoutingRuleDetailsAsync(DialogContext context, RulesItem rule,
        bool defaultOnly = false, bool websiteOnly = false)
    {
        var viewModel = new RoutingRuleDetailsViewModel(rule, HandleAsync, defaultOnly, websiteOnly);
        await viewModel.LoadOutboundChoicesAsync();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!context.BeginInline(websiteOnly ? "网站分流" : "路由规则详情", new RoutingRuleDetailsView(viewModel), completion))
        {
            return false;
        }
        return await completion.Task;
    }

    private async Task<bool> ShowGroupDialogAsync(ProfileItem profile)
    {
        var viewModel = new AddGroupServerViewModel(profile, HandleAsync);
        return await ShowDialogAsync("策略组 / 代理链", viewModel, new GroupServerEditorView(viewModel), 1120);
    }

    private async Task<bool> ShowDialogAsync(string title, object viewModel, UIElement content, double width,
        bool fitWindow = false)
    {
        var height = 650d;
        if (fitWindow && _window.Content is FrameworkElement root)
        {
            width = Math.Min(width, Math.Max(240, root.ActualWidth - 96));
            height = Math.Min(height, Math.Max(200, root.ActualHeight - 180));
            content = new ScrollViewer
            {
                Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
        }
        if (_dialogs.TryPeek(out var parent))
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            parent.BeginInline(title, content, completion, viewModel);
            return await completion.Task;
        }
        var contentHost = new Border
        {
            Width = width,
            Height = height,
            MaxWidth = width,
            Child = content
        };
        var dialog = new ContentDialog
        {
            XamlRoot = (_window.Content as FrameworkElement)?.XamlRoot,
            Title = title,
            Content = contentHost,
            CloseButtonText = "关闭"
        };
        dialog.Resources["ContentDialogMinWidth"] = width + 48;
        dialog.Resources["ContentDialogMaxWidth"] = width + 48;
        var context = new DialogContext(dialog, contentHost, viewModel);
        dialog.CloseButtonClick += (_, args) =>
        {
            if (context.CompleteInline(false))
            {
                args.Cancel = true;
            }
        };
        _dialogs.Push(context);
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            while (context.CompleteInline(false)) { }
            _dialogs.Pop();
        }
        return context.Saved;
    }

    private async Task<bool> ConfirmAsync(string message)
    {
        if (_dialogs.TryPeek(out var context))
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var panel = new StackPanel { Spacing = 20 };
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            var confirm = new Button { Content = "确认" };
            var cancel = new Button { Content = "取消" };
            confirm.Click += (_, _) => context.CompleteInline(true);
            cancel.Click += (_, _) => context.CompleteInline(false);
            buttons.Children.Add(confirm);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);
            if (!context.BeginInline("确认操作", panel, completion)) return false;
            return await completion.Task;
        }
        var dialog = new ContentDialog
        {
            XamlRoot = (_window.Content as FrameworkElement)?.XamlRoot,
            Title = "确认操作",
            Content = message,
            PrimaryButtonText = "确认",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ShowQrCodeAsync(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var bytes = QRCodeUtils.GenQRCode(text);
        var image = new Microsoft.UI.Xaml.Controls.Image { Width = 280, Height = 280, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform };
        if (bytes is not null)
        {
            var bitmap = new BitmapImage();
            using var stream = new MemoryStream(bytes);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            image.Source = bitmap;
        }
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(image);
        panel.Children.Add(new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            XamlRoot = (_window.Content as FrameworkElement)?.XamlRoot,
            Title = "分享二维码",
            Content = panel,
            CloseButtonText = "关闭"
        };
        await dialog.ShowAsync();
    }

    private async Task<string?> PickOpenFileAsync(IReadOnlyList<string> extensions)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_window));
        foreach (var extension in extensions)
        {
            picker.FileTypeFilter.Add(extension);
        }

        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    private async Task<string?> PickSaveFileAsync(string suggestedName, string extension)
    {
        var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(suggestedName) };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_window));
        picker.FileTypeChoices.Add("文件", [extension]);
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    private static void SetClipboardText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    private static string? GetClipboardText()
    {
        var view = Clipboard.GetContent();
        return view.Contains(StandardDataFormats.Text) ? view.GetTextAsync().AsTask().GetAwaiter().GetResult() : null;
    }

    private static async Task<string?> GetClipboardTextAsync()
    {
        var view = Clipboard.GetContent();
        return view.Contains(StandardDataFormats.Text) ? await view.GetTextAsync() : null;
    }

    private static byte[]? CaptureDesktop()
    {
        try
        {
            var width = GetSystemMetrics(0);
            var height = GetSystemMetrics(1);
            using var bitmap = new Bitmap(width, height);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(0, 0, 0, 0, bitmap.Size);
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static string GetServerTitle(ProfileItem profile)
    {
        return $"服务器编辑 · {profile.ConfigType}";
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool ShowWindowNative(nint window, int command);

    private sealed class DialogContext(ContentDialog dialog, Border contentHost, object viewModel)
    {
        private readonly Stack<(object? Title, string CloseText, UIElement? Content, object ViewModel,
            TaskCompletionSource<bool> Completion)> _inlineViews = [];

        public ContentDialog Dialog { get; } = dialog;
        public Border ContentHost { get; } = contentHost;
        public object ViewModel { get; private set; } = viewModel;
        public bool Saved { get; set; }

        public bool BeginInline(string title, UIElement content, TaskCompletionSource<bool> completion,
            object? viewModel = null)
        {
            _inlineViews.Push((Dialog.Title, Dialog.CloseButtonText, ContentHost.Child, ViewModel, completion));
            Dialog.Title = title;
            Dialog.CloseButtonText = "返回";
            ContentHost.Child = content;
            if (viewModel is not null) ViewModel = viewModel;
            return true;
        }

        public bool CompleteInline(bool saved)
        {
            if (!_inlineViews.TryPop(out var previous))
            {
                return false;
            }

            Dialog.Title = previous.Title;
            Dialog.CloseButtonText = previous.CloseText;
            ContentHost.Child = previous.Content;
            ViewModel = previous.ViewModel;
            previous.Completion.TrySetResult(saved);
            return true;
        }
    }
}
