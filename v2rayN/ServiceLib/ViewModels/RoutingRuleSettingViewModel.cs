namespace ServiceLib.ViewModels;

public class RoutingRuleSettingViewModel : MyReactiveObject
{
    private List<RulesItem> _rules;
    private Dictionary<string, string> _nodeNames = [];
    private Dictionary<string, string> _nodeGroups = [];
    public bool IndependentRules { get; }

    [Reactive] public bool IsImporting { get; private set; }
    [Reactive] public string ImportStatus { get; private set; } = string.Empty;

    public async Task LoadNodeNamesAsync()
    {
        var nodes = await AppManager.Instance.ProfileItems(string.Empty) ?? [];
        var subscriptions = (await AppManager.Instance.SubItems() ?? [])
            .ToDictionary(sub => sub.Id, sub => sub.Remarks);
        _nodeNames = RoutingNodeSelection.BuildChoices(nodes, subscriptions)
            .ToDictionary(choice => choice.Tag, choice => choice.DisplayName);
        _nodeGroups = [];
        foreach (var node in nodes.Where(node => !node.IndexId.IsNullOrEmpty()))
        {
            var source = node.Subid.IsNullOrEmpty() ? "本地节点"
                : subscriptions.GetValueOrDefault(node.Subid) ?? "订阅节点";
            _nodeGroups[RoutingNodeSelection.Reference(node.IndexId)] = source;
        }
        RefreshRulesItems();
    }

    [Reactive]
    public RoutingItem SelectedRouting { get; set; }

    public IObservableCollection<RulesItemModel> RulesItems { get; } = new ObservableCollectionExtended<RulesItemModel>();

    [Reactive]
    public RulesItemModel SelectedSource { get; set; }

    public IList<RulesItemModel> SelectedSources { get; set; }

    public ReactiveCommand<Unit, Unit> RuleAddCmd { get; }
    public ReactiveCommand<Unit, Unit> RuleEditCmd { get; }
    public ReactiveCommand<Unit, Unit> WebsiteAddCmd { get; }
    public ReactiveCommand<Unit, Unit> ApplicationAddCmd { get; }
    public ReactiveCommand<Unit, Unit> DefaultNodeCmd { get; }
    public ReactiveCommand<Unit, Unit> ImportRulesFromFileCmd { get; }
    public ReactiveCommand<Unit, Unit> ImportRulesFromClipboardCmd { get; }
    public ReactiveCommand<Unit, Unit> ImportRulesFromUrlCmd { get; }
    public ReactiveCommand<Unit, Unit> RuleRemoveCmd { get; }
    public ReactiveCommand<Unit, Unit> RuleExportSelectedCmd { get; }
    public ReactiveCommand<Unit, Unit> MoveTopCmd { get; }
    public ReactiveCommand<Unit, Unit> MoveUpCmd { get; }
    public ReactiveCommand<Unit, Unit> MoveDownCmd { get; }
    public ReactiveCommand<Unit, Unit> MoveBottomCmd { get; }

    public ReactiveCommand<Unit, Unit> SaveCmd { get; }

    public RoutingRuleSettingViewModel(RoutingItem routingItem, Func<EViewAction, object?, Task<bool>>? updateView,
        bool independentRules = false)
    {
        IndependentRules = independentRules;
        _config = AppManager.Instance.Config;
        _updateView = updateView;

        var canEditRemove = this.WhenAnyValue(
            x => x.SelectedSource,
            selectedSource => selectedSource != null && !selectedSource.OutboundTag.IsNullOrEmpty());

        RuleAddCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await RuleEditAsync(true);
        });
        RuleEditCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await RuleEditAsync(false);
        }, canEditRemove);
        WebsiteAddCmd = ReactiveCommand.CreateFromTask(() => AddTargetRuleAsync("网站分流", EViewAction.RoutingWebsiteRuleWindow));
        ApplicationAddCmd = ReactiveCommand.CreateFromTask(() => AddTargetRuleAsync("应用分流"));
        DefaultNodeCmd = ReactiveCommand.CreateFromTask(EditDefaultNodeAsync);
        var canImport = this.WhenAnyValue(model => model.IsImporting).Select(importing => !importing);
        ImportRulesFromFileCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await _updateView?.Invoke(EViewAction.ImportRulesFromFile, this);
        }, canImport);
        ImportRulesFromClipboardCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await ImportRulesFromClipboardAsync(null);
        }, canImport);
        ImportRulesFromUrlCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await ImportRulesFromUrl();
        }, canImport);

        RuleRemoveCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await RuleRemoveAsync();
        }, canEditRemove);
        RuleExportSelectedCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await RuleExportSelectedAsync();
        }, canEditRemove);

        MoveTopCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await MoveRule(EMove.Top);
        }, canEditRemove);
        MoveUpCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await MoveRule(EMove.Up);
        }, canEditRemove);
        MoveDownCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await MoveRule(EMove.Down);
        }, canEditRemove);
        MoveBottomCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await MoveRule(EMove.Bottom);
        }, canEditRemove);

        SaveCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await SaveRoutingAsync();
        });

        SelectedSource = new();
        SelectedRouting = routingItem;
        _rules = IndependentRules
            ? JsonUtils.DeepCopy(_config.RoutingBasicItem.CustomRules ?? [])
            : routingItem.Id.IsNullOrEmpty() ? [] : JsonUtils.Deserialize<List<RulesItem>>(SelectedRouting.RuleSet) ?? [];

        RefreshRulesItems();
    }

    public void RefreshRulesItems()
    {
        var selectedId = SelectedSource?.Id;
        SelectedSources = [];
        SelectedSource = null;
        RulesItems.Clear();

        var models = new List<RulesItemModel>();
        foreach (var item in _rules)
        {
            var it = new RulesItemModel()
            {
                Id = item.Id,
                RuleTypeName = item.RuleType?.ToString(),
                OutboundTag = item.OutboundTag,
                OutboundDisplayName = item.OutboundTag is { } tag ? _nodeNames.GetValueOrDefault(tag, tag) : null,
                GroupName = item.OutboundTag switch
                {
                    null or "" => "未指定出口",
                    "proxy" => "当前节点",
                    "direct" => "直连",
                    "block" => "阻断",
                    _ => _nodeGroups.GetValueOrDefault(item.OutboundTag, "其他")
                },
                Port = item.Port,
                Network = item.Network,
                Protocols = Utils.List2String(item.Protocol),
                InboundTags = Utils.List2String(item.InboundTag),
                Domains = DescribeTargets(item),
                Enabled = item.Enabled,
                Remarks = item.Remarks,
            };
            models.Add(it);
        }
        RulesItems.AddRange(models);
        SelectedSource = models.FirstOrDefault(model => model.Id == selectedId);
    }

    private static string DescribeTargets(RulesItem item)
    {
        var simple = RoutingRuleDetailsViewModel.IsSimpleWebsiteRule(item);
        var count = (item.Domain?.Count ?? 0) + (item.Ip?.Count ?? 0) + (item.Process?.Count ?? 0);
        var preview = string.Join(", ", (item.Domain ?? [])
            .Select(domain => simple ? domain[7..] : domain)
            .Concat(item.Ip ?? []).Concat(item.Process ?? []).Take(3)
            .Select(value => value.Length <= 100 ? value : value[..100] + "..."));
        return count > 3 ? $"{preview} ...（共 {count} 项）" : preview;
    }

    public async Task RuleEditAsync(bool blNew)
    {
        RulesItem? item;
        if (blNew)
        {
            item = new();
        }
        else
        {
            item = JsonUtils.DeepCopy(_rules.FirstOrDefault(t => t.Id == SelectedSource?.Id));
            if (item is null)
            {
                return;
            }
        }
        var action = !blNew && RoutingRuleDetailsViewModel.IsSimpleWebsiteRule(item)
            ? EViewAction.RoutingWebsiteRuleWindow
            : !blNew && RoutingNodeSelection.IsDefaultRule(item)
                ? EViewAction.RoutingDefaultNodeWindow : EViewAction.RoutingRuleDetailsWindow;
        if (await _updateView?.Invoke(action, item) == true)
        {
            if (blNew)
            {
                _rules.Insert(0, item);
            }
            else
            {
                _rules[_rules.FindIndex(rule => rule.Id == item.Id)] = item;
            }
            RefreshRulesItems();
            await SaveIndependentRulesAsync();
        }
    }

    private async Task AddTargetRuleAsync(string remarks, EViewAction action = EViewAction.RoutingRuleDetailsWindow)
    {
        var rule = new RulesItem { Remarks = remarks };
        if (await _updateView?.Invoke(action, rule) == true)
        {
            _rules.Insert(0, rule);
            RefreshRulesItems();
            await SaveIndependentRulesAsync();
        }
    }

    private async Task EditDefaultNodeAsync()
    {
        var current = _rules.FirstOrDefault(RoutingNodeSelection.IsDefaultRule);
        var rule = current is null
            ? new RulesItem { Remarks = "默认流量", Network = "tcp,udp" }
            : JsonUtils.DeepCopy(current);
        if (await _updateView?.Invoke(EViewAction.RoutingDefaultNodeWindow, rule) != true) return;
        // Replace existing catch-all rules only when the user saves this choice.
        _rules.RemoveAll(RoutingNodeSelection.IsDefaultRule);
        _rules.Add(rule);
        RefreshRulesItems();
        await SaveIndependentRulesAsync();
    }

    public async Task RuleRemoveAsync()
    {
        if (SelectedSource is null || SelectedSource.OutboundTag.IsNullOrEmpty())
        {
            NoticeManager.Instance.Enqueue(ResUI.PleaseSelectRules);
            return;
        }
        var selectedIds = (SelectedSources?.Count > 0 ? SelectedSources : [SelectedSource])
            .Select(item => item.Id).ToHashSet();
        if (await _updateView?.Invoke(EViewAction.ShowYesNo, "确定删除选中的分流规则？") != true)
        {
            return;
        }
        _rules.RemoveAll(item => selectedIds.Contains(item.Id));
        RefreshRulesItems();
        await SaveIndependentRulesAsync();
    }

    public async Task RuleExportSelectedAsync()
    {
        if (SelectedSource is null || SelectedSource.OutboundTag.IsNullOrEmpty())
        {
            NoticeManager.Instance.Enqueue(ResUI.PleaseSelectRules);
            return;
        }

        var lst = new List<RulesItem>();
        var sources = SelectedSources ?? [SelectedSource];
        foreach (var it in _rules)
        {
            if (sources.Any(t => t.Id == it?.Id))
            {
                var item2 = JsonUtils.DeepCopy(it);
                item2.Id = null;
                lst.Add(item2 ?? new());
            }
        }
        if (lst.Count > 0)
        {
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            };
            await _updateView?.Invoke(EViewAction.SetClipboardData, JsonUtils.Serialize(lst, options));
        }
    }

    public async Task MoveRule(EMove eMove)
    {
        if (SelectedSource is null || SelectedSource.OutboundTag.IsNullOrEmpty())
        {
            NoticeManager.Instance.Enqueue(ResUI.PleaseSelectRules);
            return;
        }

        var item = _rules.FirstOrDefault(t => t.Id == SelectedSource?.Id);
        if (item == null)
        {
            return;
        }
        var index = _rules.IndexOf(item);
        if (await ConfigHandler.MoveRoutingRule(_rules, index, eMove) == 0)
        {
            RefreshRulesItems();
            await SaveIndependentRulesAsync();
        }
    }

    private async Task<bool> SaveIndependentRulesAsync()
    {
        if (!IndependentRules) return true;
        var previous = _config.RoutingBasicItem.CustomRules;
        _config.RoutingBasicItem.CustomRules = JsonUtils.DeepCopy(_rules);
        if (await ConfigHandler.SaveConfig(_config) != 0)
        {
            _config.RoutingBasicItem.CustomRules = previous;
            _rules = JsonUtils.DeepCopy(previous ?? []);
            RefreshRulesItems();
            NoticeManager.Instance.Enqueue(ResUI.OperationFailed);
            return false;
        }
        AppEvents.ReloadRequested.Publish();
        return true;
    }

    private async Task SaveRoutingAsync()
    {
        if (IndependentRules)
        {
            await SaveIndependentRulesAsync();
            return;
        }
        var remarks = SelectedRouting.Remarks;
        if (remarks.IsNullOrEmpty())
        {
            NoticeManager.Instance.Enqueue(ResUI.PleaseFillRemarks);
            return;
        }
        var item = SelectedRouting;
        foreach (var it in _rules)
        {
            it.Id = Utils.GetGuid(false);
        }
        item.RuleNum = _rules.Count;
        item.RuleSet = JsonUtils.Serialize(_rules, false);

        if (await ConfigHandler.SaveRoutingItem(_config, item) == 0)
        {
            NoticeManager.Instance.Enqueue(ResUI.OperationSuccess);
            AppEvents.RoutingsMenuRefreshRequested.Publish();
            if (item.IsActive) AppEvents.ReloadRequested.Publish();
            await _updateView?.Invoke(EViewAction.CloseWindow, null);
        }
        else
        {
            NoticeManager.Instance.Enqueue(ResUI.OperationFailed);
        }
    }

    #region Import rules

    public async Task ImportRulesFromFileAsync(string fileName)
    {
        if (fileName.IsNullOrEmpty())
        {
            return;
        }

        await ImportAsync(async () =>
        {
            if (new FileInfo(fileName).Length > 32 * 1024 * 1024)
                throw new InvalidDataException("规则文件超过 32 MiB 限制。");
            using var reader = new StreamReader(fileName, Encoding.UTF8, true);
            return await RoutingRuleImporter.ReadTextAsync(reader);
        });
    }

    public async Task ImportRulesFromClipboardAsync(string? clipboardData)
    {
        if (clipboardData == null)
        {
            await _updateView?.Invoke(EViewAction.ImportRulesFromClipboard, this);
            return;
        }
        await ImportAsync(() => Task.FromResult(clipboardData));
    }

    private async Task ImportRulesFromUrl()
    {
        if (IsImporting) return;
        var source = new RoutingRuleImportSource { Url = SelectedRouting.Url ?? string.Empty };
        if (_updateView == null || !await _updateView(EViewAction.RoutingImportUrl, source)) return;
        await ImportRulesFromUrlAsync(source.Url);
    }

    public async Task ImportRulesFromUrlAsync(string url)
    {
        await ImportAsync(() => new DownloadService().DownloadRoutingRulesAsync(url));
    }

    private async Task ImportAsync(Func<Task<string>> load)
    {
        if (IsImporting) return;
        IsImporting = true;
        ImportStatus = "正在读取规则...";
        try
        {
            var text = await load();
            ImportStatus = "正在解析规则...";
            var result = await Task.Run(() => RoutingRuleImporter.Parse(text));
            var options = new RoutingRuleImportOptions { Result = result, ExistingCount = _rules.Count };
            ImportStatus = "请选择导入方式";
            if (_updateView == null || !await _updateView(EViewAction.RoutingImportOptions, options))
            {
                ImportStatus = "已取消导入";
                return;
            }
            if (result.IsClassical)
            {
                if (options.OutboundTag.IsNullOrEmpty()) throw new InvalidDataException("请选择导入规则的出口。");
                foreach (var rule in result.Rules) rule.OutboundTag = options.OutboundTag;
            }
            if (options.Replace) _rules = result.Rules;
            else
            {
                // Imported providers must remain reachable before a preset's catch-all.
                var fallback = result.IsClassical ? _rules.FindIndex(RoutingNodeSelection.IsDefaultRule) : -1;
                _rules.InsertRange(fallback >= 0 ? fallback : _rules.Count, result.Rules);
            }
            RefreshRulesItems();
            if (!await SaveIndependentRulesAsync())
            {
                ImportStatus = "规则保存失败，已恢复原规则";
                return;
            }
            ImportStatus = $"已导入 {result.EntryCount - result.DuplicateCount} 项，合并为 {result.Rules.Count} 条规则"
                + (result.DuplicateCount > 0 ? $"，去重 {result.DuplicateCount} 项" : string.Empty);
            NoticeManager.Instance.Enqueue(ImportStatus);
        }
        catch (Exception ex)
        {
            ImportStatus = "导入失败：" + ex.Message;
            NoticeManager.Instance.Enqueue(ImportStatus);
        }
        finally { IsImporting = false; }
    }

    #endregion Import rules
}
