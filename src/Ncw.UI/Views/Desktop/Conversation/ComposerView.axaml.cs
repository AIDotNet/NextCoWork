using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Ncw.Client.Services;
using Ncw.Client.ViewModels;
using Ncw.UI.Controls;
using Ncw.UI.Converters;
using Ncw.UI.Localization;
using Avalonia.Automation;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Ncw.UI.Views.Desktop.Conversation;

/// <summary>
/// 输入框视图(参考 Octopus <c>AgentComposerView</c> / <c>EnginePickerView</c>,docs/design/03 §6 / §13.8 / §13.10):
/// Enter 发送(运行中排队)、⌘/Ctrl+Enter 立刻插话、Shift+Enter 换行、↑/↓ 浏览历史提示;
/// 合并式引擎胶囊(左开引擎弹层,右一键循环思考),引擎弹层内:搜索 → 收藏/供应商页签 → 模型列表 → 思考滑块 → 底栏(模式 | 权限);
/// 引用卡片与拖放粘贴。
/// </summary>
public partial class ComposerView : UserControl
{
    private ComposerViewModel? _vm;
    private Task _pasteTask = Task.CompletedTask;
    private readonly List<(ModelChoice Choice, Border Row)> _navigableModels = [];
    private int _highlightedModelIndex = -1;
    private string? _providerTab;
    private bool _favoritesMode;
    private string _modelSearchQuery = "";
    private string? _attachMenuKey;
    private string? _modelPickerKey;
    private string? _thinkingKey;
    private string? _permissionMenuKey;

    public ComposerView()
    {
        InitializeComponent();
        // 隧道阶段先看 Enter / 历史方向键 / Esc:Arc 的多行输入框自己会把 Enter 当换行
        Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        Input.PastingFromClipboard += OnInputPasting;
        Card.AddHandler(DragDrop.DragOverEvent, OnCardDragOver);
        Card.AddHandler(DragDrop.DropEvent, OnCardDrop);
        SizeChanged += (_, e) => ApplyCompact(e.NewSize.Width);

        ModelSearchBox.PropertyChanged += OnModelSearchPropertyChanged;
        ModelSearchBox.AddHandler(KeyDownEvent, OnModelSearchKeyDown, RoutingStrategies.Tunnel);
        ModelPopup.Opened += OnModelPopupOpened;
        ModelPopup.Closed += OnModelPopupClosed;
    }

    /// <summary>最近一次粘贴处理结束时完成(测试用)。</summary>
    internal Task WhenPasted => _pasteTask;

    /// <summary>附件 / 权限菜单实际重新填充的次数(测试用:确认流式刷新不触发无谓重建)。</summary>
    internal int MenuRebuildCount { get; private set; }

    /// <summary>模型弹层实际重建的次数(测试用)。</summary>
    internal int ModelPickerRebuildCount { get; private set; }

    /// <summary>引擎弹层当前显示的供应商页签(测试用;收藏模式或搜索中时仍返回最后选中的页签)。</summary>
    internal string? ActiveProviderTab { get; private set; }

    /// <summary>引擎弹层是否处于收藏模式(测试用)。</summary>
    internal bool IsFavoritesMode => _favoritesMode;

    /// <summary>可见的模型列表(测试用)。</summary>
    internal static IReadOnlyList<ModelChoice> VisibleModels(ComposerViewModel vm) =>
        vm.Models.Where(m => m.IsAvailable || (vm.SelectedModel is { } current && current.Key == m.Key)).ToList();

    /// <summary>窄于它(或触控模式)时工具行收成紧凑版:只留图标(纯 UI 状态)。</summary>
    public const double CompactBelow = 480;

    /// <summary>窄于它时工具行收一点(模型名更短、思考不显示文字、页脚隐去快捷键),但仍是桌面版式。</summary>
    public const double TightBelow = 700;

    /// <summary>当前是否紧凑版(测试用)。</summary>
    public bool IsCompact { get; private set; }

    /// <summary>⌘M / Ctrl+M:切换可搜索模型 + 思考弹层。</summary>
    public void ToggleModelPicker() => ModelPopup.IsOpen = !ModelPopup.IsOpen;

    /// <summary>Esc 分层关闭:关闭当前打开的输入框弹层并把焦点还给书写区。</summary>
    public bool TryDismissOverlays()
    {
        if (ModelPopup.IsOpen && CloseSubOverlays())
        {
            return true;
        }

        if (ModelPopup.IsOpen)
        {
            ModelPopup.IsOpen = false;
            FocusInput();
            return true;
        }

        if (ContextPopup.IsOpen)
        {
            ContextPopup.IsOpen = false;
            FocusInput();
            return true;
        }

        return false;
    }

    private void ApplyCompact(double width)
    {
        var compact = NcwDensity.GetIsTouch(this) || width < CompactBelow;
        IsCompact = compact;
        Classes.Set("compact", compact);
        Classes.Set("tight", !compact && width < TightBelow);
        UpdateModelPopupLayout(width);
    }

    private void UpdateModelPopupLayout(double hostWidth)
    {
        var available = Card.Bounds.Width > 0 ? Card.Bounds.Width : hostWidth;
        var narrow = IsCompact || (available > 0 && available < 400);
        var popupWidth = available > 0 ? Math.Min(400, Math.Max(260, available)) : 400;
        ModelPopup.PlacementTarget = narrow ? Card : SplitModelCapsule;
        ModelPopoverCard.Width = popupWidth;
        ModeOverlay.Width = Math.Min(250, Math.Max(200, popupWidth - 20));
        PermissionOverlay.Width = Math.Min(300, Math.Max(220, popupWidth - 20));
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == NcwDensity.IsTouchProperty)
        {
            ApplyCompact(Bounds.Width);
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelChanged;
            _vm.DraftReplaced -= OnDraftReplaced;
            _vm.ModelMenuRequested -= OnModelMenuRequested;
            _vm.QuoteAdded -= OnQuoteAdded;
            _vm.PinnedModelsChanged -= OnPinnedModelsChanged;
            _vm.SlashCommands.CollectionChanged -= OnSlashCommandsChanged;
            _vm.Models.CollectionChanged -= OnModelsChanged;
            _vm.ThinkingChoices.CollectionChanged -= OnThinkingChoicesChanged;
            _vm.PermissionChoices.CollectionChanged -= OnPermissionChoicesChanged;
        }

        _vm = DataContext as ComposerViewModel;
        _attachMenuKey = null;
        _modelPickerKey = null;
        _thinkingKey = null;
        _permissionMenuKey = null;
        _providerTab = null;
        _favoritesMode = false;
        _modelSearchQuery = "";
        ModelSearchBox.Text = "";
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelChanged;
            _vm.DraftReplaced += OnDraftReplaced;
            _vm.ModelMenuRequested += OnModelMenuRequested;
            _vm.QuoteAdded += OnQuoteAdded;
            _vm.PinnedModelsChanged += OnPinnedModelsChanged;
            _vm.SlashCommands.CollectionChanged += OnSlashCommandsChanged;
            _vm.Models.CollectionChanged += OnModelsChanged;
            _vm.ThinkingChoices.CollectionChanged += OnThinkingChoicesChanged;
            _vm.PermissionChoices.CollectionChanged += OnPermissionChoicesChanged;
        }

        Input.MentionSource = _vm is { } source ? source.Mentions : null;
        RebuildAttachMenu();
        RebuildModelPicker();
        RefreshThinkingUi();
        RefreshModeUi();
        RebuildPermissionMenu();
    }

    /// <summary>选中了文件 / 命令:光标放到末尾并取回焦点(点候选行时焦点在弹层里的按钮上)。</summary>
    private void OnDraftReplaced(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => Input.MoveCaretToEnd(focus: true));

    private void OnQuoteAdded() =>
        Dispatcher.UIThread.Post(() => Input.MoveCaretToEnd(focus: true));

    private void OnPinnedModelsChanged()
    {
        _modelPickerKey = null;
        RebuildModelPicker();
    }

    /// <summary><c>/model</c> 没带名字:打开模型弹层(和点模型按钮一样)。</summary>
    private void OnModelMenuRequested() =>
        Dispatcher.UIThread.Post(() => ModelPopup.IsOpen = true);

    private void OnModelButtonClick(object? sender, RoutedEventArgs e) =>
        ModelPopup.IsOpen = !ModelPopup.IsOpen;

    private void OnModelPopupOpened(object? sender, EventArgs e)
    {
        UpdateModelPopupLayout(Bounds.Width);
        SplitModelCapsule.Classes.Set("open", true);
        ModelChevron.Classes.Set("open", true);
        Dispatcher.UIThread.Post(() => ModelSearchBox.Focus(), DispatcherPriority.Input);
    }

    private void OnModelPopupClosed(object? sender, EventArgs e)
    {
        SplitModelCapsule.Classes.Set("open", false);
        ModelChevron.Classes.Set("open", false);
        CloseSubOverlays();
        if (_modelSearchQuery.Length > 0)
        {
            _modelSearchQuery = "";
            ModelSearchBox.Text = "";
            _modelPickerKey = null;
            RebuildModelPicker();
        }
    }

    private void OnModelSearchPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TextBox.TextProperty)
        {
            return;
        }

        var next = (ModelSearchBox.Text ?? "").Trim();
        if (string.Equals(next, _modelSearchQuery, StringComparison.Ordinal))
        {
            return;
        }

        _modelSearchQuery = next;
        _modelPickerKey = null;
        RebuildModelPicker();
    }

    private void OnModelSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        if (e.Key == Key.Up && MoveModelHighlight(-1))
        {
            e.Handled = true;
        }
        else if (e.Key == Key.Down && MoveModelHighlight(1))
        {
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right
            && (_modelSearchQuery.Length == 0 || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            && _vm.StepThinking(e.Key == Key.Right ? 1 : -1))
        {
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && CommitHighlightedModel())
        {
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && CloseSubOverlays())
        {
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && ModelPopup.IsOpen)
        {
            ModelPopup.IsOpen = false;
            FocusInput();
            e.Handled = true;
        }
    }

    private bool MoveModelHighlight(int delta)
    {
        if (_navigableModels.Count == 0)
        {
            return false;
        }

        var next = _highlightedModelIndex < 0
            ? (delta > 0 ? 0 : _navigableModels.Count - 1)
            : (_highlightedModelIndex + delta + _navigableModels.Count) % _navigableModels.Count;
        SetHighlightedModel(next);
        return true;
    }

    private void SetHighlightedModel(int index)
    {
        _highlightedModelIndex = index;
        for (var i = 0; i < _navigableModels.Count; i++)
        {
            _navigableModels[i].Row.Classes.Set("kbFocus", i == index);
        }

        if (index >= 0 && index < _navigableModels.Count)
        {
            _navigableModels[index].Row.BringIntoView();
        }
    }

    private bool CommitHighlightedModel()
    {
        if (_vm is null || _navigableModels.Count == 0)
        {
            return false;
        }

        var idx = _highlightedModelIndex >= 0 && _highlightedModelIndex < _navigableModels.Count ? _highlightedModelIndex : 0;
        var choice = _navigableModels[idx].Choice;
        if (!choice.IsAvailable)
        {
            return false;
        }

        _vm.PickModelCommand.Execute(choice);
        ModelPopup.IsOpen = false;
        FocusInput();
        return true;
    }

    /// <summary>⌘L:把焦点放进输入框,光标到末尾。</summary>
    public void FocusInput() => Input.MoveCaretToEnd(focus: true);

    private void OnSlashCommandsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Input.Reparse();

    private void OnModelsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildModelPicker();

    private void OnThinkingChoicesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshThinkingUi();

    private void OnPermissionChoicesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildPermissionMenu();

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ComposerViewModel.ShowsSuggestions) or nameof(ComposerViewModel.HasSlashQuery) && _vm is { } open)
        {
            Input.SuggestionsExpanded = open.ShowsSuggestions || open.HasSlashQuery;
        }

        switch (e.PropertyName)
        {
            case nameof(ComposerViewModel.SelectedModel):
                RebuildModelPicker();
                break;
            case nameof(ComposerViewModel.Thinking):
                RefreshThinkingUi();
                break;
            case nameof(ComposerViewModel.SessionMode):
                RefreshModeUi();
                break;
            case nameof(ComposerViewModel.Permission) or nameof(ComposerViewModel.CanUseFull):
                RebuildPermissionMenu();
                break;
        }
    }

    private void RebuildAttachMenu()
    {
        if (_vm is not { } vm)
        {
            return;
        }

        var sources = new[]
        {
            (AttachmentSource.PhotoLibrary, NcwTextKind.AttachmentPhotoLibrary, LucideIconKind.Image),
            (AttachmentSource.Camera, NcwTextKind.AttachmentCamera, LucideIconKind.Camera),
            (AttachmentSource.File, NcwTextKind.AttachmentFile, LucideIconKind.Paperclip),
        }
        .Where(x => vm.Attachments.IsAvailable(x.Item1))
        .ToArray();

        var key = string.Join(",", sources.Select(static s => (int)s.Item1));
        if (key == _attachMenuKey)
        {
            return;
        }

        _attachMenuKey = key;
        MenuRebuildCount++;
        NcwMenus.Populate(AttachMenu, sources.Select(x => new NcwMenus.Item(NcwTexts.Get(x.Item2), vm.Attachments.PickCommand, x.Item1)
        {
            Glyph = Lucide.Geometry(x.Item3),
        }));
    }

    private void RefreshThinkingUi()
    {
        if (_vm is not { } vm)
        {
            return;
        }

        var shortLabel = ThinkingLevelTextConverter.ShortText(vm.Thinking);
        ThinkingText.Text = shortLabel;
        Tooltip.SetTip(EffortCycleButton, NcwTexts.Format(NcwTextKind.ComposerEffortCycleTip, shortLabel));

        var key = vm.Thinking + "|" + string.Join(",", vm.ThinkingChoices);
        if (key == _thinkingKey)
        {
            return;
        }

        _thinkingKey = key;
        EffortSlider.Labels = [.. vm.ThinkingChoices.Select(ThinkingLevelTextConverter.ShortText)];
    }

    private void RefreshModeUi()
    {
        if (_vm is not { } vm)
        {
            return;
        }

        ModeText.Text = NcwTexts.Get(vm.IsPlanMode ? NcwTextKind.ComposerModePlan : NcwTextKind.ComposerModeCode);
        ModeButton.Classes.Set("active", vm.IsPlanMode);
        if (ModeOverlay.IsVisible)
        {
            RebuildModeChoices();
        }
    }

    private void RebuildPermissionMenu()
    {
        if (_vm is not { } vm)
        {
            return;
        }

        PermissionText.Text = PermissionModeTextConverter.Text(vm.Permission);
        PermissionIcon.Kind = PermissionIconKind(vm.Permission);
        PermissionButton.Classes.Set("perm-ask", vm.Permission is not ("auto" or "full"));
        PermissionButton.Classes.Set("perm-auto", vm.Permission == "auto");
        PermissionButton.Classes.Set("perm-full", vm.Permission == "full");
        CapsulePermissionIcon.IsVisible = vm.Permission == "full";
        Tooltip.SetTip(CapsulePermissionIcon, NcwTexts.Format(NcwTextKind.ComposerPermissionLabel, PermissionText.Text));

        var key = vm.Permission + "|" + string.Join(",", vm.PermissionChoices);
        if (key == _permissionMenuKey)
        {
            return;
        }

        _permissionMenuKey = key;
        MenuRebuildCount++;
        PermissionSegments.Children.Clear();
        foreach (var mode in vm.PermissionChoices)
        {
            var segment = new PlainButton
            {
                Classes = { "permSeg" },
                Tag = mode,
                // 图标 + 名字(03 §14.4):三个盾牌只差一个内芯,光靠图标分不清;这是安全相关的选择,每一档都把名字写出来
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new LucideIcon { Kind = PermissionIconKind(mode), Size = 14, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Classes = { "permSegText" }, Text = PermissionModeTextConverter.Text(mode) },
                    },
                },
            };
            segment.Classes.Set("selected", mode == vm.Permission);
            segment.Classes.Set("danger", mode == "full");
            segment.Classes.Set("safe", mode == "auto");
            AutomationProperties.SetName(segment, PermissionModeTextConverter.Text(mode));
            Tooltip.SetTip(segment, PermissionModeTextConverter.Text(mode));
            segment.Click += (_, _) => vm.SetPermissionCommand.Execute(mode);
            PermissionSegments.Children.Add(segment);
        }

        PermissionDetailTitle.Text = PermissionModeTextConverter.Text(vm.Permission);
        PermissionDetailText.Text = PermissionModeTextConverter.Hint(vm.Permission);
    }

    private static LucideIconKind PermissionIconKind(string mode) => mode switch
    {
        "auto" => LucideIconKind.ShieldCheck,
        "full" => LucideIconKind.ShieldAlert,
        _ => LucideIconKind.ShieldQuestion,
    };

    // ───────────── 底栏子浮层(模式列表 / 权限分段卡,Octopus EnginePicker Layer 2) ─────────────

    private void OnModeButtonClick(object? sender, RoutedEventArgs e) => ToggleSubOverlay(ModeOverlay);

    private void OnPermissionButtonClick(object? sender, RoutedEventArgs e) => ToggleSubOverlay(PermissionOverlay);

    private void OnSubOverlayScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        CloseSubOverlays();
        e.Handled = true;
    }

    private void ToggleSubOverlay(Border overlay)
    {
        var open = !overlay.IsVisible;
        CloseSubOverlays();
        if (!open)
        {
            return;
        }

        if (overlay == ModeOverlay)
        {
            RebuildModeChoices();
        }

        overlay.IsVisible = true;
        SubOverlayScrim.IsVisible = true;
        SyncSubOverlayTriggers();
    }

    /// <summary>关掉打开着的子浮层;返回 true = 确实关了一个(Esc 分层关闭用)。</summary>
    private bool CloseSubOverlays()
    {
        var any = ModeOverlay.IsVisible || PermissionOverlay.IsVisible;
        ModeOverlay.IsVisible = false;
        PermissionOverlay.IsVisible = false;
        SubOverlayScrim.IsVisible = false;
        SyncSubOverlayTriggers();
        return any;
    }

    private void SyncSubOverlayTriggers()
    {
        ModeButton.Classes.Set("open", ModeOverlay.IsVisible);
        ModeChevron.Classes.Set("open", ModeOverlay.IsVisible);
        PermissionButton.Classes.Set("open", PermissionOverlay.IsVisible);
        PermissionChevron.Classes.Set("open", PermissionOverlay.IsVisible);
    }

    private void RebuildModeChoices()
    {
        if (_vm is not { } vm)
        {
            return;
        }

        ModeChoiceList.Children.Clear();
        foreach (var (plan, label, hint) in new[]
        {
            (false, NcwTextKind.ComposerModeCode, NcwTextKind.ComposerModeCodeHint),
            (true, NcwTextKind.ComposerModePlan, NcwTextKind.ComposerModePlanHint),
        })
        {
            var selected = vm.IsPlanMode == plan;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,18"), ColumnSpacing = 8 };
            grid.Children.Add(new LucideIcon
            {
                Kind = plan ? LucideIconKind.Map : LucideIconKind.Layers,
                Size = 13,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
            });
            var texts = new StackPanel { Spacing = 1 };
            texts.Children.Add(new TextBlock { Text = NcwTexts.Get(label), FontSize = 12, FontWeight = FontWeight.Medium });
            texts.Children.Add(new TextBlock { Classes = { "hint" }, Text = NcwTexts.Get(hint), TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);
            if (selected)
            {
                var check = new LucideIcon { Classes = { "choiceCheck" }, Kind = LucideIconKind.Check, Size = 13, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(check, 2);
                grid.Children.Add(check);
            }

            var row = new PlainButton { Classes = { "choiceRow" }, Content = grid, Tag = plan ? "plan" : "code" };
            row.Classes.Set("selected", selected);
            row.Click += (_, _) =>
            {
                if (vm.IsPlanMode != plan)
                {
                    vm.ToggleModeCommand.Execute(null);
                }

                CloseSubOverlays();
            };
            ModeChoiceList.Children.Add(row);
        }
    }

    // ───────────── 引擎弹层:页签 + 模型列表(Octopus EnginePickerView 第 2 / 3 段) ─────────────

    private void OnFavoritesTabClick(object? sender, RoutedEventArgs e)
    {
        _favoritesMode = !_favoritesMode;
        _modelPickerKey = null;
        RebuildModelPicker();
    }

    /// <summary>
    /// 引擎弹层(Octopus EnginePickerView):隐藏停用供应商的模型(保留当前会话恰好选中的不可用模型);
    /// 页签 = 收藏 + 每个供应商一个图标方块(默认停在当前模型的供应商);搜索时跨全部供应商平铺匹配结果。
    /// </summary>
    private void RebuildModelPicker()
    {
        if (_vm is not { } vm)
        {
            return;
        }

        var visible = VisibleModels(vm);
        var groups = visible.GroupBy(static m => m.ProviderId, StringComparer.Ordinal).ToList();

        if (vm.SelectedModel is { } selected)
        {
            ModelText.Text = selected.DisplayName;
            ModelLogo.Service = selected.LogoService;
            ModelLogo.FallbackText = selected.ProviderName;
            ModelProviderBadgeText.Text = selected.ProviderName;
            ModelProviderBadge.IsVisible = groups.Count > 1 && selected.ProviderName.Length > 0;
            EffortHeaderLogo.Service = selected.LogoService;
            EffortHeaderLogo.FallbackText = selected.ProviderName;
            EffortHeaderText.Text = selected.DisplayName;
        }
        else
        {
            ModelText.Text = NcwTexts.Get(NcwTextKind.NoModelSelected);
            ModelLogo.Service = null;
            ModelLogo.FallbackText = "?";
            ModelProviderBadge.IsVisible = false;
            EffortHeaderLogo.Service = null;
            EffortHeaderLogo.FallbackText = "?";
            EffortHeaderText.Text = "";
        }

        // 当前页签:用户点过的优先;否则停在当前模型的供应商;都没有就第一个供应商
        var activeTab = _providerTab is { } chosen && groups.Any(g => g.Key == chosen)
            ? chosen
            : vm.SelectedModel?.ProviderId is { } own && groups.Any(g => g.Key == own) ? own : groups.FirstOrDefault()?.Key;
        ActiveProviderTab = activeTab;

        var key = (vm.SelectedModel?.Key ?? "") + "|" + _modelSearchQuery + "|" + (activeTab ?? "") + "|" + _favoritesMode + "|"
            + string.Join(";", visible.Select(m => $"{m.Key}:{m.DisplayName}:{m.IsAvailable}:{m.WindowText}:{m.SupportsImages}:{m.CanThink}:{vm.IsModelPinned(m.Key)}"));
        if (key == _modelPickerKey)
        {
            return;
        }

        _modelPickerKey = key;
        ModelPickerRebuildCount++;
        ModelListPanel.Children.Clear();
        ProviderTabStrip.Children.Clear();
        _navigableModels.Clear();
        _highlightedModelIndex = -1;

        // 1. 页签行:收藏 + 供应商图标(带「当前模型在这里」的绿点)
        var searching = _modelSearchQuery.Length > 0;
        FavoritesTab.Classes.Set("selected", _favoritesMode && !searching);
        foreach (var g in groups)
        {
            AddProviderTab(vm, g.Key, g.First(), g.Count(), selected: !_favoritesMode && !searching && g.Key == activeTab);
        }

        // 2. 本次要列出的模型
        var list = searching
            ? visible.Where(m => m.DisplayName.Contains(_modelSearchQuery, StringComparison.OrdinalIgnoreCase)
                || m.Alias.Contains(_modelSearchQuery, StringComparison.OrdinalIgnoreCase)
                || m.ProviderName.Contains(_modelSearchQuery, StringComparison.OrdinalIgnoreCase)).ToList()
            : _favoritesMode
                ? visible.Where(m => vm.IsModelPinned(m.Key)).ToList()
                : visible.Where(m => string.Equals(m.ProviderId, activeTab, StringComparison.Ordinal)).ToList();

        ModelNoMatchText.IsVisible = list.Count == 0;
        ModelNoMatchText.Text = NcwTexts.Get(_favoritesMode && !searching ? NcwTextKind.ComposerModelFavoritesEmpty : NcwTextKind.ComposerModelNoMatch);
        if (list.Count == 0)
        {
            return;
        }

        var labels = new RowLabels(
            NcwTexts.Get(NcwTextKind.ModelVision),
            NcwTexts.Get(NcwTextKind.ModelUnavailable),
            NcwTexts.Get(NcwTextKind.ComposerModelTogglePin));
        // 跨供应商的列表(搜索 / 收藏)在徽标里带上供应商名
        var showProvider = (searching || _favoritesMode) && groups.Count > 1;
        foreach (var m in list)
        {
            ModelListPanel.Children.Add(CreateModelRow(vm, m, labels, showProvider));
        }

        if (_navigableModels.Count > 0)
        {
            var current = _navigableModels.FindIndex(x => vm.SelectedModel is { } cur && cur.Key == x.Choice.Key);
            SetHighlightedModel(searching || current < 0 ? 0 : current);
        }
    }

    private void AddProviderTab(ComposerViewModel vm, string providerId, ModelChoice sample, int count, bool selected)
    {
        var logo = new NcwProviderLogo
        {
            Width = 18,
            Height = 18,
            Service = sample.LogoService,
            FallbackText = sample.ProviderName,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var host = new Panel { Width = 20, Height = 20, Children = { logo } };
        if (vm.SelectedModel is { } cur && cur.ProviderId == providerId)
        {
            host.Children.Add(new Border
            {
                Classes = { "providerLiveDot" },
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, -3, -3),
            });
        }

        var tab = new PlainButton { Classes = { "engineTab" }, Tag = providerId, Content = host };
        tab.Classes.Set("selected", selected);
        var tip = NcwTexts.Format(NcwTextKind.ComposerProviderTabTip, sample.ProviderName, count.ToString(CultureInfo.CurrentCulture));
        Tooltip.SetTip(tab, tip);
        AutomationProperties.SetName(tab, sample.ProviderName);
        tab.Click += (_, _) =>
        {
            _providerTab = providerId;
            _favoritesMode = false;
            if (_modelSearchQuery.Length > 0)
            {
                // 点页签 = 退出搜索,回到这个供应商的完整列表
                ModelSearchBox.Text = "";
            }

            _modelPickerKey = null;
            RebuildModelPicker();
        };
        ProviderTabStrip.Children.Add(tab);
    }

    private sealed record RowLabels(string Vision, string Unavailable, string PinTip);

    private Border CreateModelRow(ComposerViewModel vm, ModelChoice m, RowLabels labels, bool showProvider)
    {
        var isSelected = vm.SelectedModel is { } current && current.Key == m.Key;
        var meta = string.Join(" · ", new[]
        {
            showProvider ? m.ProviderName : null,
            m.WindowText,
            m.SupportsImages ? labels.Vision : null,
            m.IsAvailable ? null : labels.Unavailable,
        }.Where(static x => !string.IsNullOrEmpty(x)));

        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        rowGrid.Children.Add(new NcwProviderLogo
        {
            Width = 16,
            Height = 16,
            Service = m.LogoService,
            FallbackText = m.ProviderName,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var titleGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        titleGrid.Children.Add(new TextBlock
        {
            Classes = { "modelRowTitle" },
            Text = m.DisplayName,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (isSelected)
        {
            var check = new LucideIcon
            {
                Classes = { "selectedCheck" },
                Kind = LucideIconKind.Check,
                Size = 13.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(check, 1);
            titleGrid.Children.Add(check);
        }

        Grid.SetColumn(titleGrid, 1);
        rowGrid.Children.Add(titleGrid);

        if (meta.Length > 0)
        {
            var metaPill = new Border
            {
                Classes = { "modelMeta" },
                Child = new TextBlock
                {
                    Classes = { "hint", "mono" },
                    Text = meta,
                    FontSize = 10,
                    MaxWidth = 132,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            Grid.SetColumn(metaPill, 2);
            rowGrid.Children.Add(metaPill);
        }

        var rowButton = new PlainButton
        {
            Classes = { "modelRow" },
            IsEnabled = m.IsAvailable,
            Content = rowGrid,
            Tag = m,
        };
        AutomationProperties.SetName(rowButton, m.DisplayName);
        rowButton.Click += (_, _) =>
        {
            vm.PickModelCommand.Execute(m);
            ModelPopup.IsOpen = false;
            FocusInput();
        };

        var container = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4 };
        container.Children.Add(rowButton);
        var row = new Border { Classes = { "modelRowContainer" }, Child = container };

        if (m.IsAvailable)
        {
            _navigableModels.Add((m, row));
            var pinButton = new PlainButton
            {
                Classes = { "pinStar" },
                VerticalAlignment = VerticalAlignment.Center,
                Content = new LucideIcon { Kind = LucideIconKind.Star, Size = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            pinButton.Classes.Set("pinned", vm.IsModelPinned(m.Key));
            Tooltip.SetTip(pinButton, labels.PinTip);
            AutomationProperties.SetName(pinButton, labels.PinTip);
            pinButton.Click += (_, _) => vm.TogglePinModel(m.Key);
            Grid.SetColumn(pinButton, 1);
            container.Children.Add(pinButton);
        }

        return row;
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (Input.IsComposing)
        {
            return;
        }

        // ⌘M / Ctrl+M:直接开关模型选择器(参考 Octopus AgentGuiTabView)
        var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.M && e.KeyModifiers == primaryMod && _vm is { Models.Count: > 0 })
        {
            ToggleModelPicker();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && TryDismissOverlays())
        {
            e.Handled = true;
            return;
        }

        // `@` 弹层打开时:上下移动高亮,Enter / Tab 选中候选
        if (_vm is { HasFileQuery: true } picker && picker.FileSuggestions.Count > 0)
        {
            switch (e.Key)
            {
                case Key.Down:
                    picker.MoveSuggestionCommand.Execute(1);
                    e.Handled = true;
                    return;
                case Key.Up:
                    picker.MoveSuggestionCommand.Execute(-1);
                    e.Handled = true;
                    return;
                case Key.Enter or Key.Tab when !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && picker.AcceptSuggestion():
                    e.Handled = true;
                    return;
            }
        }

        // `/` 菜单打开时:上下移动高亮,Tab / Enter 补全或执行
        if (_vm is { HasSlashQuery: true } slash)
        {
            switch (e.Key)
            {
                case Key.Down:
                    slash.MoveSlash(1);
                    e.Handled = true;
                    return;
                case Key.Up:
                    slash.MoveSlash(-1);
                    e.Handled = true;
                    return;
                case Key.Tab or Key.Enter when !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && slash.AcceptSlash(enter: e.Key == Key.Enter):
                    e.Handled = true;
                    return;
            }
        }

        // 无候选弹层且无修饰键:↑ / ↓ 浏览本会话历史输入(参考 Octopus)
        if (e.KeyModifiers == KeyModifiers.None && _vm is { HasFileQuery: false, HasSlashQuery: false } historyVm)
        {
            if (e.Key == Key.Up && historyVm.NavigateHistoryUp())
            {
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Down && historyVm.NavigateHistoryDown())
            {
                e.Handled = true;
                return;
            }
        }

        if (OperatingSystem.IsMacOS() && e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control && !Input.IsReadOnly)
        {
            StartPaste();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Enter && e.KeyModifiers == primaryMod && _vm is { State.CanSteer: true } steerVm)
        {
            steerVm.SteerCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _vm is { } vm && vm.State.Primary is ComposerPrimary.Send or ComposerPrimary.Queue)
        {
            vm.SubmitCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnCardDragOver(object? sender, DragEventArgs e)
    {
        if (_vm is null || Input.IsReadOnly)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var supported = e.DataTransfer.Contains(DataFormat.File) || e.DataTransfer.Contains(DataFormat.Bitmap) || e.DataTransfer.Contains(DataFormat.Text);
        e.DragEffects = supported ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnCardDrop(object? sender, DragEventArgs e)
    {
        if (_vm is not { } vm || Input.IsReadOnly)
        {
            return;
        }

        e.Handled = true;
        try
        {
            await ComposerClipboard.DropAsync(e.DataTransfer, vm, Input.InsertText);
        }
        catch (Exception)
        {
            // 拖拽内容读取失败时不崩界面
        }
    }

    /// <summary>供 <see cref="ConversationView"/> 全对话区拖放转发文件到输入框。</summary>
    internal async Task HandleExternalDropAsync(IDataTransfer data)
    {
        if (_vm is not { } vm || Input.IsReadOnly)
        {
            return;
        }

        try
        {
            await ComposerClipboard.DropAsync(data, vm, Input.InsertText);
            FocusInput();
        }
        catch (Exception)
        {
            // 拖拽内容读取失败时不崩界面
        }
    }

    private void OnInputPasting(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || Input.IsReadOnly || TopLevel.GetTopLevel(this)?.Clipboard is null)
        {
            return;
        }

        e.Handled = true;
        StartPaste();
    }

    private void StartPaste() => _pasteTask = PasteFromClipboardAsync();

    private async Task PasteFromClipboardAsync()
    {
        if (_vm is not { } vm || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            using var data = await clipboard.TryGetDataAsync();
            if (data is null)
            {
                return;
            }

            await ComposerClipboard.PasteAsync(data, vm, Input.InsertText);
        }
        catch (Exception)
        {
            // 剪贴板不可用或平台读取异常时不崩界面
        }
    }

    /// <summary>上下文环或页脚摘要:打开 / 关上上下文窗口卡片(纯 UI 状态)。</summary>
    private void OnContextClick(object? sender, RoutedEventArgs e) => ContextPopup.IsOpen = !ContextPopup.IsOpen;

    private void OnPromote(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is QueueItemView item)
        {
            _vm?.PromoteCommand.Execute(item);
        }
    }

    private void OnRemoveQueued(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is QueueItemView item)
        {
            _vm?.RemoveQueuedCommand.Execute(item);
        }
    }
}
