using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Ncw.Client.Stores;
using Ncw.Client.ViewModels;
using Ncw.Protocol.Methods;
using Ncw.UI.Chrome;
using Ncw.UI.Controls;
using Ncw.UI.Views.Desktop;
using Ncw.UI.Views.Desktop.Conversation;
using TKCode.Arc;
using static Ncw.UI.Tests.ConversationFixtures;

namespace Ncw.UI.Tests;

/// <summary>
/// Octopus 第二阶段对齐(docs/design/03 §13.8)的无头 UI 测试:
/// <see cref="NcwSteppedSlider"/>、<see cref="NcwCopyButton"/>、分割引擎胶囊与可搜索模型弹层、
/// 排队折叠托盘、选区引用卡片、AskUser 胶囊选项、计划全屏预览与分层 Esc 退场。
/// </summary>
public sealed class OctopusComposerAndInteractionUiTests : IDisposable
{
    public void Dispose()
    {
        NcwMotion.Apply(UiMotionLevel.Off);
        ArcTheme.Apply(t => t.Appearance(ArcAppearance.Dark));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }

    private static void Dispatch(int rounds = 4)
    {
        for (var i = 0; i < rounds; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static (Window Window, DesktopShell Shell, ShellViewModel Vm) Render(ClientStores stores, double width = 1200, bool dark = true, double height = 860)
    {
        ArcTheme.Apply(t => t.Appearance(dark ? ArcAppearance.Dark : ArcAppearance.Light));
        Ncw.UI.Converters.RelativeTimeConverter.Clock = new FixedClock(Now);
        var vm = new ShellViewModel(stores, new FixedClock(Now));
        var shell = new DesktopShell { DataContext = vm, Chrome = new WindowChrome(78, false) };
        var window = new Window { Width = width, Height = height, Content = shell };
        window.Show();
        Dispatch();
        return (window, shell, vm);
    }

    private static void Snapshot(Window window, string name)
    {
        Dispatch();
        var dir = Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);
        window.CaptureRenderedFrame()?.Save(Path.Combine(dir, $"{name}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    [AvaloniaTheory]
    [InlineData(UiMotionLevel.Off)]
    [InlineData(UiMotionLevel.Full)]
    public void Stepped_slider_moves_with_keyboard_and_clamps_bounds(UiMotionLevel level)
    {
        NcwMotion.Apply(level);
        var slider = new NcwSteppedSlider
        {
            Labels = ["关闭", "低", "中", "高"],
            SelectedIndex = 1,
            Width = 300,
        };
        var window = new Window { Width = 360, Height = 120, Content = slider };
        window.Show();
        Dispatch();

        slider.Focus();
        Dispatch();

        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Dispatch();
        Assert.Equal(2, slider.SelectedIndex);

        window.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.None);
        Dispatch();
        Assert.Equal(3, slider.SelectedIndex);

        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Dispatch();
        Assert.Equal(3, slider.SelectedIndex);

        window.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
        Dispatch();
        Assert.Equal(0, slider.SelectedIndex);

        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
        Dispatch();
        Assert.Equal(0, slider.SelectedIndex);
    }

    [AvaloniaFact]
    public void Copy_button_flips_to_copied_state_on_click_and_resets_on_detach()
    {
        var host = new Panel();
        var button = new NcwCopyButton { Value = "hello octopus" };
        host.Children.Add(button);
        var window = new Window { Width = 200, Height = 80, Content = host };
        window.Show();
        Dispatch();

        Assert.False(button.IsCopied);
        button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Dispatch();
        Assert.True(button.IsCopied);

        // 卸载时清理计时器与反馈态,不能泄漏到下次挂载
        host.Children.Clear();
        Dispatch();
        Assert.False(button.IsCopied);
    }

    [AvaloniaFact]
    public void Composer_split_capsule_searchable_model_popover_and_cmd_m_toggle_work()
    {
        NcwMotion.Apply(UiMotionLevel.Off);
        var stores = Base("s-ncw-1");
        // 启用两个供应商(Anthropic + My Gateway)以覆盖供应商筛选胶囊与跨供应商搜索
        stores.Providers.Update(p =>
        {
            var cur = p.Devices["local"];
            var enabledOptions = cur.Options.Select(o => o with { Enabled = true }).ToArray();
            return new ProvidersMirror(p.Devices.SetItem("local", cur with { Options = [.. enabledOptions] }));
        });
        Session(stores, "s-ncw-1", [User("u1", "你好"), Assistant("a1", 1, Text("在的。"))]);
        var (window, shell, vm) = Render(stores, 1200, dark: true);

        var composer = shell.GetVisualDescendants().OfType<ComposerView>().Single(c => c.IsEffectivelyVisible);
        var composerVm = vm.Conversation.Composer;
        var modelPopup = composer.FindControl<Popup>("ModelPopup")!;
        var effortBtn = composer.FindControl<PlainButton>("EffortCycleButton")!;
        var searchBox = composer.FindControl<NcwBareTextBox>("ModelSearchBox")!;
        var modelList = composer.FindControl<StackPanel>("ModelListPanel")!;
        var providerTabs = composer.FindControl<StackPanel>("ProviderTabStrip")!;
        var favoritesTab = composer.FindControl<PlainButton>("FavoritesTab")!;
        var effortSlider = composer.FindControl<NcwSteppedSlider>("EffortSlider")!;

        // 1. 分割胶囊右侧按钮一键循环思考强度(ThinkingChoices: auto, low, medium, high)
        composerVm.ThinkingIndex = 0; // auto
        Dispatch();
        Assert.NotNull(effortBtn.Command);
        effortBtn.Command!.Execute(effortBtn.CommandParameter);
        Dispatch();
        Assert.Equal("low", composerVm.Thinking);

        // 2. 点击模型侧打开弹层:展示供应商图标页签(两个启用的供应商)与步进滑块
        var modelBtn = composer.FindControl<PlainButton>("ModelButton")!;
        modelBtn.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Dispatch();
        Assert.True(modelPopup.IsOpen);
        Assert.Equal(2, providerTabs.Children.Count);
        Assert.True(effortSlider.Sleek);
        Assert.Equal(composerVm.ThinkingIndex, effortSlider.SelectedIndex);

        // 3. 搜索跨全部供应商过滤,只保留匹配模型
        searchBox.Text = "gpt";
        Dispatch();
        var visibleRows = modelList.GetVisualDescendants().OfType<PlainButton>().Where(b => b.Classes.Contains("modelRow")).ToList();
        Assert.Single(visibleRows);
        Assert.Equal("GPT-5 mini", Assert.IsType<ModelChoice>(visibleRows[0].Tag).DisplayName);

        // 4. 收藏模型后,★ 页签只列收藏的模型
        var opusKey = composerVm.Models.Single(m => m.DisplayName == "Claude Opus 5.5").Key;
        try
        {
            composerVm.TogglePinModel(opusKey);
            searchBox.Text = "";
            Dispatch();
            favoritesTab.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Dispatch();
            var favorites = modelList.GetVisualDescendants().OfType<PlainButton>().Where(b => b.Classes.Contains("modelRow")).ToList();
            Assert.Equal(["Claude Opus 5.5"], favorites.Select(b => Assert.IsType<ModelChoice>(b.Tag).DisplayName));
            favoritesTab.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Dispatch();
            Snapshot(window, "convo-octopus-model-popup-1200-dark");

            // 5. 底栏:权限按钮打开分段浮卡,Esc 先关浮卡、不关弹层
            composer.FindControl<PlainButton>("PermissionButton")!.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Dispatch();
            Assert.True(composer.FindControl<Border>("PermissionOverlay")!.IsVisible);
            Snapshot(window, "convo-octopus-model-popup-permission-1200-dark");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatch();
            Assert.False(composer.FindControl<Border>("PermissionOverlay")!.IsVisible);
            Assert.True(modelPopup.IsOpen);
        }
        finally
        {
            if (composerVm.IsModelPinned(opusKey))
            {
                composerVm.TogglePinModel(opusKey);
            }
        }

        // 6. Esc 收起模型弹层
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatch();
        Assert.False(modelPopup.IsOpen);

        // 7. ⌘M / Ctrl+M 打开再关闭模型弹层
        var primaryMod = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        window.KeyPressQwerty(PhysicalKey.M, primaryMod);
        Dispatch();
        Assert.True(modelPopup.IsOpen);

        window.KeyPressQwerty(PhysicalKey.M, primaryMod);
        Dispatch();
        Assert.False(modelPopup.IsOpen);
    }

    [AvaloniaFact]
    public void Docked_queue_tray_and_quote_cards_render_above_composer_and_collapse_cleanly()
    {
        NcwMotion.Apply(UiMotionLevel.Off);
        var stores = Base("s-ncw-1");
        var queue = new QueueDto("s-ncw-1", 2,
        [
            new QueueItemDto("q1", [new InputPartDto(InputPartKinds.Text, "把按钮改成统一胶囊样式")], QueueStates.Pending, 0, Ms(Now.AddSeconds(-30)), null, new SendOptionsDto("claude-opus-5-5")),
            new QueueItemDto("q2", [new InputPartDto(InputPartKinds.Text, "补齐无头 UI 测试与截图")], QueueStates.Pending, 1, Ms(Now.AddSeconds(-10)), null, new SendOptionsDto("claude-opus-5-5")),
        ]);
        Session(stores, "s-ncw-1", [User("u1", "正在执行重构")], activeRunId: "run-1", queue: queue);
        Run(stores, "run-1", "s-ncw-1", v => v);

        var (window, shell, vm) = Render(stores, 1200, dark: true);
        var composer = shell.GetVisualDescendants().OfType<ComposerView>().Single(c => c.IsEffectivelyVisible);
        var composerVm = vm.Conversation.Composer;
        var tray = composer.FindControl<Border>("QueuedPromptsTray")!;

        Assert.True(tray.IsVisible);
        Assert.True(composerVm.IsQueueExpanded);

        // 挂一条选区引用卡片
        vm.Conversation.QuoteSelectionCommand.Execute("TranscriptBuilder 负责把消息与实时流投影成扁平行列表。");
        Dispatch();
        Assert.Single(composerVm.Quotes);
        Snapshot(window, "convo-octopus-quotes-queue-1200-dark");

        // 折叠排队托盘:收起列表,露出首条预览
        composerVm.ToggleQueueExpandedCommand.Execute(null);
        Dispatch();
        Assert.False(composerVm.IsQueueExpanded);
        Assert.True(composerVm.ShowCollapsedQueuePreview);
    }

    [AvaloniaFact]
    public void Approvals_render_chip_choices_and_plan_modal_suspends_airspace_until_escape()
    {
        NcwMotion.Apply(UiMotionLevel.Off);
        var stores = ConversationScreenshotTests.Approvals();
        var (window, shell, vm) = Render(stores, 1200, dark: true);

        // AskUser 选项以 Octopus chipChoice 胶囊渲染
        var chips = shell.GetVisualDescendants().OfType<PlainButton>().Where(b => b.Classes.Contains("chipChoice") && b.IsEffectivelyVisible).ToList();
        Assert.Equal(3, chips.Count);

        // 点击计划卡片上的「展开阅读」→ 弹出全屏 PlanPreviewModal 并挂起 WebView 空域
        var expandButton = shell.GetVisualDescendants().OfType<PlainButton>().Single(b => b.Classes.Contains("planExpand") && b.IsEffectivelyVisible);
        var modal = shell.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PlanPreviewModal");
        Assert.False(modal.IsVisible);

        var baseline = NcwWidgetAirspace.ActiveCount;
        Assert.NotNull(expandButton.Command);
        expandButton.Command!.Execute(expandButton.CommandParameter);
        Dispatch();

        Assert.True(vm.Conversation.HasPlanPreview);
        Assert.True(modal.IsVisible);
        Assert.Equal(baseline + 1, NcwWidgetAirspace.ActiveCount);
        Snapshot(window, "convo-octopus-plan-modal-1200-dark");

        // Esc 第一层优先关闭 PlanPreviewModal,并归还空域
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatch();

        Assert.False(vm.Conversation.HasPlanPreview);
        Assert.False(modal.IsVisible);
        Assert.Equal(baseline, NcwWidgetAirspace.ActiveCount);
    }
}
