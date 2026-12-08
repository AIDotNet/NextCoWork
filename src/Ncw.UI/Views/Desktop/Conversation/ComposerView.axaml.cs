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
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Ncw.UI.Views.Desktop.Conversation;

/// <summary>
/// 输入框视图(参考 Octopus <c>AgentGuiTabView</c> 输入区,docs/design/03 §6 / §13.8):
/// Enter 发送(运行中排队)、⌘/Ctrl+Enter 立刻插话、Shift+Enter 换行、↑/↓ 浏览历史提示、
/// 合并式模型+思考胶囊(左开可搜索模型+思考滑块弹层,右一键循环思考)、模式胶囊、权限弹层、引用卡片与拖放粘贴。
/// </summary>
public partial class ComposerView : UserControl
{
    private const int AutoCollapseProviderThreshold = 4;
    private const int AutoCollapseModelThreshold = 12;

    private ComposerViewModel? _vm;
    private Task _pasteTask = Task.CompletedTask;
    private readonly HashSet<string> _collapsedProviders = new(StringComparer.Ordinal);
    private readonly List<(ModelChoice Choice, PlainButton Button)> _navigableModels = [];
    private int _highlightedModelIndex = -1;
    private string? _providerFilter;
    private string _modelSearchQuery = "";
    private bool _hasManualCollapseToggle;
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

        FooterShortcutText.Text = NcwTexts.Get(OperatingSystem.IsMacOS() ? NcwTextKind.ComposerFooterShortcuts : NcwTextKind.ComposerFooterShortcutsWin);
    }

    /// <summary>最近一次粘贴处理结束时完成(测试用)。</summary>
    internal Task WhenPasted => _pasteTask;

    /// <summary>附件 / 权限菜单实际重新填充的次数(测试用:确认流式刷新不触发无谓重建)。</summary>
    internal int MenuRebuildCount { get; private set; }

    /// <summary>模型弹层实际重建的次数(测试用)。</summary>
    internal int ModelPickerRebuildCount { get; private set; }

    /// <summary>某个供应商在模型弹层中是否处于折叠状态(测试用)。</summary>
    internal bool IsProviderCollapsed(string providerId) => _collapsedProviders.Contains(providerId);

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
        _providerFilter = null;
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
        SplitModelCapsule.Classes.Set("open", true);
        ModelChevron.Classes.Set("open", true);
        Dispatcher.UIThread.Post(() => ModelSearchBox.Focus(), DispatcherPriority.Input);
    }

    private void OnModelPopupClosed(object? sender, EventArgs e)
    {
        SplitModelCapsule.Classes.Set("open", false);
        ModelChevron.Classes.Set("open", false);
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
        if (e.Property != SearchField.TextProperty)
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
            _navigableModels[i].Button.Classes.Set("kbFocus", i == index);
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
        EffortFooterBadge.Text = shortLabel;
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

        var label = NcwTexts.Get(vm.IsPlanMode ? NcwTextKind.ComposerModePlan : NcwTextKind.ComposerModeCode);
        Tooltip.SetTip(ModeButton, NcwTexts.Format(NcwTextKind.ComposerModeTip, label));
    }

    private void RebuildPermissionMenu()
    {
        if (_vm is not { } vm)
        {
            return;
        }

        PermissionText.Text = PermissionModeTextConverter.Text(vm.Permission);
        PermissionIcon.Kind = vm.Permission switch
        {
            "auto" => LucideIconKind.ShieldCheck,
            "full" => LucideIconKind.ShieldAlert,
            _ => LucideIconKind.ShieldQuestion,
        };
        PermissionButton.Classes.Set("perm-ask", vm.Permission is not ("auto" or "full"));
        PermissionButton.Classes.Set("perm-auto", vm.Permission == "auto");
        PermissionButton.Classes.Set("perm-full", vm.Permission == "full");

        var key = vm.Permission + "|" + string.Join(",", vm.PermissionChoices);
        if (key == _permissionMenuKey)
        {
            return;
        }

        _permissionMenuKey = key;
        MenuRebuildCount++;
        NcwMenus.Populate(PermissionMenu, vm.PermissionChoices.Select(mode => new NcwMenus.Item(
            PermissionModeTextConverter.Text(mode), vm.SetPermissionCommand, mode)
        {
            IsChecked = mode == vm.Permission,
            Hint = PermissionModeTextConverter.Hint(mode),
        }));
    }

    /// <summary>
    /// 升级版可搜索模型弹层(参考 Octopus ModelPickerPopover):
    /// 隐藏停用供应商模型(保留当前会话恰好选中的不可用模型)、支持搜索、星标置顶快选、供应商筛选胶囊、
    /// 以及未过滤时的按供应商分组折叠。
    /// </summary>
    private void RebuildModelPicker()
    {
        if (_vm is not { } vm)
        {
            return;
        }

        var visible = VisibleModels(vm);
        var distinctProviders = visible.Select(static m => m.ProviderId).Distinct(StringComparer.Ordinal).Count();

        if (vm.SelectedModel is { } selected)
        {
            ModelText.Text = selected.DisplayName;
            ModelLogo.Service = selected.LogoService;
            ModelLogo.FallbackText = selected.ProviderName;
            ModelProviderBadgeText.Text = selected.ProviderName;
            ModelProviderBadge.IsVisible = distinctProviders > 1 && selected.ProviderName.Length > 0;
        }
        else
        {
            ModelText.Text = NcwTexts.Get(NcwTextKind.NoModelSelected);
            ModelLogo.Service = null;
            ModelLogo.FallbackText = "?";
            ModelProviderBadge.IsVisible = false;
        }

        if (_providerFilter is not null && visible.All(m => !string.Equals(m.ProviderId, _providerFilter, StringComparison.Ordinal)))
        {
            _providerFilter = null;
        }

        var key = (vm.SelectedModel?.Key ?? "") + "|" + _modelSearchQuery + "|" + (_providerFilter ?? "") + "|"
            + string.Join(";", visible.Select(m => $"{m.Key}:{m.DisplayName}:{m.IsAvailable}:{m.WindowText}:{m.SupportsImages}:{m.CanThink}:{vm.IsModelPinned(m.Key)}"));
        if (key == _modelPickerKey)
        {
            return;
        }

        _modelPickerKey = key;
        ModelPickerRebuildCount++;
        ModelListPanel.Children.Clear();
        PinnedModelsStrip.Children.Clear();
        ProviderFilterStrip.Children.Clear();
        _navigableModels.Clear();
        _highlightedModelIndex = -1;

        // 1. 常用 / 星标快选胶囊
        var pinned = visible.Where(m => m.IsAvailable && vm.IsModelPinned(m.Key)).ToList();
        PinnedModelsStrip.IsVisible = pinned.Count > 0;
        if (pinned.Count > 0)
        {
            PinnedModelsStrip.Children.Add(new TextBlock
            {
                Classes = { "hint" },
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 4, 0),
                Text = NcwTexts.Get(NcwTextKind.ComposerModelPinned),
            });
            foreach (var p in pinned)
            {
                var isSelected = vm.SelectedModel is { } cur && cur.Key == p.Key;
                var chip = new PlainButton
                {
                    Classes = { "filterChip" },
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 4,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            new LucideIcon { Kind = LucideIconKind.Star, Size = 10, VerticalAlignment = VerticalAlignment.Center },
                            new TextBlock
                            {
                                Text = p.DisplayName,
                                FontSize = 11,
                                FontWeight = FontWeight.Medium,
                                MaxWidth = 130,
                                TextTrimming = TextTrimming.CharacterEllipsis,
                                VerticalAlignment = VerticalAlignment.Center,
                            },
                        },
                    },
                };
                chip.Classes.Set("selected", isSelected);
                chip.Click += (_, _) =>
                {
                    vm.PickModelCommand.Execute(p);
                    ModelPopup.IsOpen = false;
                    FocusInput();
                };
                PinnedModelsStrip.Children.Add(chip);
            }
        }

        // 2. 供应商筛选胶囊(≥ 2 个供应商时显示)
        var allGroups = visible.GroupBy(static m => m.ProviderId, StringComparer.Ordinal).ToList();
        ProviderFilterStrip.IsVisible = allGroups.Count >= 2;
        if (allGroups.Count >= 2)
        {
            AddProviderFilterPill(null, NcwTexts.Get(NcwTextKind.ComposerModelAllProviders), visible.Count);
            foreach (var g in allGroups)
            {
                AddProviderFilterPill(g.Key, g.First().ProviderName, g.Count());
            }
        }

        // 3. 过滤模型列表
        var filtered = visible.Where(m =>
        {
            if (_providerFilter is not null && !string.Equals(m.ProviderId, _providerFilter, StringComparison.Ordinal))
            {
                return false;
            }

            if (_modelSearchQuery.Length == 0)
            {
                return true;
            }

            return m.DisplayName.Contains(_modelSearchQuery, StringComparison.OrdinalIgnoreCase)
                || m.Alias.Contains(_modelSearchQuery, StringComparison.OrdinalIgnoreCase)
                || m.ProviderName.Contains(_modelSearchQuery, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        ModelNoMatchText.IsVisible = filtered.Count == 0;
        if (filtered.Count == 0)
        {
            return;
        }

        var vision = NcwTexts.Get(NcwTextKind.ModelVision);
        var thinking = NcwTexts.Get(NcwTextKind.ModelThinking);
        var unavailable = NcwTexts.Get(NcwTextKind.ModelUnavailable);
        var pinTip = NcwTexts.Get(NcwTextKind.ComposerModelTogglePin);

        // 搜索中或已按单个供应商筛选时平铺展示,免去再次点开折叠组
        if (_modelSearchQuery.Length > 0 || _providerFilter is not null)
        {
            foreach (var m in filtered)
            {
                ModelListPanel.Children.Add(CreateModelRow(vm, m, vision, thinking, unavailable, pinTip));
            }

            if (_navigableModels.Count > 0)
            {
                SetHighlightedModel(0);
            }

            return;
        }

        var groups = filtered.GroupBy(static m => m.ProviderId, StringComparer.Ordinal).ToList();
        if (!_hasManualCollapseToggle && groups.Count >= AutoCollapseProviderThreshold && visible.Count > AutoCollapseModelThreshold)
        {
            var activeProvider = vm.SelectedModel?.ProviderId;
            _collapsedProviders.Clear();
            foreach (var group in groups)
            {
                if (!string.Equals(group.Key, activeProvider, StringComparison.Ordinal))
                {
                    _collapsedProviders.Add(group.Key);
                }
            }
        }

        foreach (var group in groups)
        {
            var providerId = group.Key;
            var providerName = group.First().ProviderName;
            var items = group.ToList();
            var collapsed = _collapsedProviders.Contains(providerId);

            var chevron = new LucideIcon
            {
                Kind = collapsed ? LucideIconKind.ChevronRight : LucideIconKind.ChevronDown,
                Size = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var nameText = new TextBlock
            {
                Classes = { "modelGroupName" },
                Text = providerName,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var countText = new TextBlock
            {
                Classes = { "modelGroupCount" },
                Text = items.Count.ToString(CultureInfo.InvariantCulture),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 6 };
            headerGrid.Children.Add(chevron);
            Grid.SetColumn(nameText, 1);
            headerGrid.Children.Add(nameText);
            Grid.SetColumn(countText, 2);
            headerGrid.Children.Add(countText);

            var rowsPanel = new StackPanel { Spacing = 1, IsVisible = !collapsed };
            var headerButton = new PlainButton
            {
                Classes = { "modelGroupHeader" },
                Content = headerGrid,
                Tag = providerId,
            };
            headerButton.Click += (_, _) =>
            {
                _hasManualCollapseToggle = true;
                var nowCollapsed = _collapsedProviders.Add(providerId);
                if (!nowCollapsed)
                {
                    _collapsedProviders.Remove(providerId);
                }

                rowsPanel.IsVisible = !nowCollapsed;
                chevron.Kind = nowCollapsed ? LucideIconKind.ChevronRight : LucideIconKind.ChevronDown;
            };

            foreach (var m in items)
            {
                rowsPanel.Children.Add(CreateModelRow(vm, m, vision, thinking, unavailable, pinTip));
            }

            var groupPanel = new StackPanel { Spacing = 1 };
            groupPanel.Children.Add(headerButton);
            groupPanel.Children.Add(rowsPanel);
            ModelListPanel.Children.Add(groupPanel);
        }
    }

    private void AddProviderFilterPill(string? providerId, string label, int count)
    {
        var isSelected = string.Equals(_providerFilter, providerId, StringComparison.Ordinal);
        var pill = new PlainButton
        {
            Classes = { "filterChip" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock
                    {
                        Classes = { "mono" },
                        Text = count.ToString(CultureInfo.InvariantCulture),
                        FontSize = 10,
                        Opacity = 0.72,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
        };
        pill.Classes.Set("selected", isSelected);
        pill.Click += (_, _) =>
        {
            _providerFilter = providerId;
            _modelPickerKey = null;
            RebuildModelPicker();
        };
        ProviderFilterStrip.Children.Add(pill);
    }

    private Grid CreateModelRow(ComposerViewModel vm, ModelChoice m, string vision, string thinking, string unavailable, string pinTip)
    {
        var isSelected = vm.SelectedModel is { } current && current.Key == m.Key;
        var hint = string.Join(" · ", new[]
        {
            m.WindowText,
            m.SupportsImages ? vision : null,
            m.CanThink ? thinking : null,
            m.IsAvailable ? null : unavailable,
        }.Where(static x => !string.IsNullOrEmpty(x)));

        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,16"), ColumnSpacing = 7 };
        var logo = new NcwProviderLogo
        {
            Width = 15,
            Height = 15,
            Service = m.LogoService,
            FallbackText = m.ProviderName,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rowGrid.Children.Add(logo);

        var title = new TextBlock
        {
            Classes = { "modelRowTitle" },
            Text = m.DisplayName,
            FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(title, 1);
        rowGrid.Children.Add(title);

        if (hint.Length > 0)
        {
            var hintText = new TextBlock
            {
                Classes = { "modelRowHint", "mono" },
                Text = hint,
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(hintText, 2);
            rowGrid.Children.Add(hintText);
        }

        if (isSelected)
        {
            var check = new LucideIcon
            {
                Classes = { "modelRowCheck" },
                Kind = LucideIconKind.Check,
                Size = 13,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(check, 3);
            rowGrid.Children.Add(check);
        }

        var rowButton = new PlainButton
        {
            Classes = { "modelRow" },
            IsEnabled = m.IsAvailable,
            Content = rowGrid,
            Tag = m,
        };
        rowButton.Click += (_, _) =>
        {
            vm.PickModelCommand.Execute(m);
            ModelPopup.IsOpen = false;
            FocusInput();
        };

        if (m.IsAvailable)
        {
            _navigableModels.Add((m, rowButton));
        }

        var container = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 2 };
        container.Children.Add(rowButton);

        if (m.IsAvailable)
        {
            var pinned = vm.IsModelPinned(m.Key);
            var pinButton = new PlainButton
            {
                Classes = { "pinStar" },
                VerticalAlignment = VerticalAlignment.Center,
                Content = new LucideIcon { Kind = LucideIconKind.Star, Size = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            pinButton.Classes.Set("pinned", pinned);
            Tooltip.SetTip(pinButton, pinTip);
            pinButton.Click += (_, _) => vm.TogglePinModel(m.Key);
            Grid.SetColumn(pinButton, 1);
            container.Children.Add(pinButton);
        }

        return container;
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
