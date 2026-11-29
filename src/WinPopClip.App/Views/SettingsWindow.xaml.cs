using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WinPopClip.App.Services;
using WinPopClip.App.Views.Controls;
using WinPopClip.Core.Models;
using WinPopClip.Core.Plugins;
using WinPopClip.Core.Storage;

namespace WinPopClip.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly PluginRegistry _pluginRegistry;
    private readonly ThemeService _themeService;
    private readonly DiagnosticsLog _diagnostics;
    private readonly string _userPluginsDir;
    private readonly Dictionary<string, Func<string>> _optionGetters = new(StringComparer.OrdinalIgnoreCase);

    private bool _suppressEvents;
    private string? _activePage; // null = Overview, or "General", "Appearance", "Plugins", "Playground"
    private int _navGeneration;
    private bool _isInstallingPlugins;

    private const string PopClipExtensionsUrl = "https://www.popclip.app/extensions/";

    // Plugin list drag-and-drop reorder state
    private Point _dragStartPoint;
    private double _dragGrabOffsetY;
    private PluginListItem? _dragSourceItem;
    private ListBoxItem? _dragSourceContainer;
    private int _dragSourceIndex = -1;
    private int _dragTargetSlot = -1;
    private bool _isDraggingPlugin;
    private PluginDragAdorner? _dragAdorner;
    private AdornerLayer? _dragAdornerLayer;

    private static readonly (string Key, string Title, string Glyph)[] SubPages =
    {
        ("General", "常规设置", "\xE713"),
        ("Appearance", "外观设置", "\xE790"),
        ("Plugins", "插件扩展", "\xE945"),
        ("Playground", "划词测试", "\xE943")
    };

    private sealed class PluginListItem
    {
        public required PluginManifest Manifest { get; init; }
        public required FrameworkElement IconVisual { get; init; }
        public bool CanMoveUp { get; init; }
        public bool CanMoveDown { get; init; }
        public string Id => Manifest.Id;
        public string Name => Manifest.Name;
        public string Icon => Manifest.Icon;
        public string Description => Manifest.Description;
        public bool Enabled { get; set; }
        public string KindLabel => Manifest.Kind.ToString();
        public string KindShortLabel => Manifest.Kind switch
        {
            PluginKind.Builtin => "内置",
            PluginKind.Url => "URL",
            PluginKind.TextTransform => "文本",
            PluginKind.JavaScript => "JS",
            PluginKind.Shell => "脚本",
            PluginKind.Http => "HTTP",
            _ => Manifest.Kind.ToString()
        };
        public string SourceLabel => Manifest.Source switch
        {
            PluginSourceType.BuiltIn => "官方",
            PluginSourceType.ExternalFile => "外部",
            PluginSourceType.UserCustom => "自定义",
            _ => "插件"
        };
        public string RowToolTip => string.IsNullOrWhiteSpace(Manifest.Description)
            ? $"{Manifest.Name}（按住拖动可调整顺序）"
            : $"{Manifest.Name} — {Manifest.Description}\n按住拖动可快速调整顺序";
    }

    public SettingsWindow(
        SettingsService settingsService,
        PluginRegistry pluginRegistry,
        ThemeService themeService,
        DiagnosticsLog diagnostics,
        string userPluginsDir)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _pluginRegistry = pluginRegistry;
        _themeService = themeService;
        _diagnostics = diagnostics;
        _userPluginsDir = userPluginsDir;

        TitleLogoHost.Content = VectorIconFactory.CreateBrandLogo(18);
        _themeService.ApplyWindowTheme(this);

        PlaygroundBox.Text =
            "欢迎使用 Selector！试着划选下面不同类型的内容（或直接切换到 Edge / 记事本 / VS Code 划词测试）：\n\n" +
            "1. 普通文本：hello selector world （试试单色矢量图标与亚克力/实体/液态玻璃材质，支持为每个插件独立配置仅图标、仅名称或图标+名称）。\n" +
            "2. 链接识别：https://github.com/wangmingkun148/DropShelf\n" +
            "3. JSON 识别：{\"app\":\"Selector\",\"material\":\"LiquidGlass\",\"size\":\"Custom\"}\n" +
            "4. 选中下方整段 PopClip Snippet 可直接弹出「一键安装」按钮：\n" +
            "#popclip\n" +
            "name: 豆瓣搜索\n" +
            "icon: circle 豆\n" +
            "url: https://www.douban.com/search?q=***";

        _pluginRegistry.PluginsChanged += OnPluginsChanged;
        _settingsService.SettingsChanged += OnSettingsServiceChanged;
        _themeService.ThemeChanged += OnThemeServiceChanged;
        _themeService.ToolbarAppearanceChanged += OnToolbarAppearanceChanged;
        _diagnostics.EntryAdded += OnDiagnosticsEntryAdded;

        DiagnosticsBox.Text = string.Join(Environment.NewLine, _diagnostics.GetSnapshot());

        StateChanged += (_, _) => UpdateCaptionMaximizeGlyph();
        Closed += (_, _) =>
        {
            _diagnostics.EntryAdded -= OnDiagnosticsEntryAdded;
            _pluginRegistry.PluginsChanged -= OnPluginsChanged;
            _settingsService.SettingsChanged -= OnSettingsServiceChanged;
            _themeService.ThemeChanged -= OnThemeServiceChanged;
            _themeService.ToolbarAppearanceChanged -= OnToolbarAppearanceChanged;
        };

        LoadAllSettings();
        PopulateInspectorIconPresets();
        RefreshPluginsList();
        RefreshOverviewSummaries();
        RenderLivePreview();
    }

    // ───────────── Frameless WindowChrome Caption Handlers ─────────────

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaxRestoreClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateCaptionMaximizeGlyph();
    }

    private void OnCloseCaptionClick(object sender, RoutedEventArgs e) => Close();

    private void UpdateCaptionMaximizeGlyph()
    {
        MaxRestoreButton.ToolTip = WindowState == WindowState.Maximized ? "还原" : "最大化";
    }

    public void OpenPage(string? pageKey)
    {
        if (string.IsNullOrWhiteSpace(pageKey))
        {
            NavigateBackToOverview();
            return;
        }
        NavigateToPage(pageKey);
    }

    private void OnContentLayerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Responsive DropShelf PageTile height so tall windows crossfade cleanly into spacious cards
        var available = e.NewSize.Height - (GettingStartedSection.Visibility == Visibility.Visible ? 310 : 175);
        var tileHeight = Math.Clamp(available / 2.0, 96, 178);
        TileGeneral.Height = tileHeight;
        TileAppearance.Height = tileHeight;
        TilePlugins.Height = tileHeight;
        TilePlayground.Height = tileHeight;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_isDraggingPlugin)
            {
                EndPluginDrag(commit: false);
                e.Handled = true;
                return;
            }
            if (_activePage is not null)
            {
                NavigateBackToOverview();
                e.Handled = true;
            }
        }
    }

    // ───────────── Spatial Overview <-> Settings Sheet Navigation (DropShelf Motion) ─────────────

    private void OnPageTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string pageKey)
        {
            NavigateToPage(pageKey);
        }
    }

    private void OnBackToOverviewClick(object sender, RoutedEventArgs e) => NavigateBackToOverview();

    private void OnQuickTestToolbarClick(object sender, RoutedEventArgs e) => NavigateToPage("Playground");

    private void OnDismissGettingStartedClick(object sender, RoutedEventArgs e)
    {
        _settingsService.Settings.ShowGettingStarted = false;
        _settingsService.Save();
        GettingStartedSection.Visibility = Visibility.Collapsed;
    }

    private void NavigateToPage(string pageKey)
    {
        try
        {
            var wasOnOverview = _activePage is null;
            if (_activePage == pageKey) return;

            _navGeneration++;
            var oldIndex = _activePage is null ? -1 : Array.FindIndex(SubPages, p => p.Key == _activePage);
            var newIndex = Array.FindIndex(SubPages, p => p.Key == pageKey);
            _activePage = pageKey;

            ShowOnlySubpage(pageKey);
            RebuildStackEdgeTabs(pageKey);
            SheetHost.IsHitTestVisible = true;

            if (wasOnOverview)
            {
                SheetHost.Visibility = Visibility.Visible;
                if (SelectorMotion.Enabled)
                {
                    var dur = SelectorMotion.PageTransitionDuration;
                    var ease = SelectorMotion.CubicOutEase;

                    OverviewHost.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
                    OverviewScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.96, dur) { EasingFunction = ease });
                    OverviewScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.96, dur) { EasingFunction = ease });

                    SheetHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
                    SheetTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(28, 0, dur) { EasingFunction = SelectorMotion.StandardEase });
                    SheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1, dur) { EasingFunction = SelectorMotion.StandardEase });
                    SheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1, dur) { EasingFunction = SelectorMotion.StandardEase });
                }
                else
                {
                    OverviewHost.Opacity = 0;
                    SheetHost.Opacity = 1;
                }
                OverviewHost.IsHitTestVisible = false;
            }
            else if (SelectorMotion.Enabled)
            {
                // Card-swap glide when jumping between subpages via bottom peeking edges
                var fromX = newIndex > oldIndex ? 36.0 : -36.0;
                SheetPagesContainer.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = SelectorMotion.StandardEase });
                SheetSwapTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = SelectorMotion.StandardEase });
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Write($"[错误] 切换设置页面「{pageKey}」失败: {ex}");
        }
    }

    private void NavigateBackToOverview()
    {
        if (_activePage is null) return;
        var gen = ++_navGeneration;
        _activePage = null;
        RefreshOverviewSummaries();
        OverviewHost.IsHitTestVisible = true;
        SheetHost.IsHitTestVisible = false;

        if (SelectorMotion.Enabled)
        {
            var dur = SelectorMotion.PageBackDuration;
            var ease = SelectorMotion.CubicOutEase;

            var hideSheet = new DoubleAnimation(SheetHost.Opacity, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };
            hideSheet.Completed += (_, _) =>
            {
                if (gen == _navGeneration && _activePage is null)
                {
                    SheetHost.Visibility = Visibility.Collapsed;
                }
            };
            SheetHost.BeginAnimation(OpacityProperty, hideSheet);
            SheetTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 22, dur) { EasingFunction = ease });
            SheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.96, dur) { EasingFunction = ease });
            SheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.96, dur) { EasingFunction = ease });

            OverviewHost.BeginAnimation(OpacityProperty, new DoubleAnimation(OverviewHost.Opacity, 1, dur) { EasingFunction = ease });
            OverviewScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease });
            OverviewScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease });
        }
        else
        {
            SheetHost.Visibility = Visibility.Collapsed;
            OverviewHost.Opacity = 1;
        }
    }

    private void ShowOnlySubpage(string pageKey)
    {
        PageGeneral.Visibility = pageKey == "General" ? Visibility.Visible : Visibility.Collapsed;
        PageAppearance.Visibility = pageKey == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
        PagePlugins.Visibility = pageKey == "Plugins" ? Visibility.Visible : Visibility.Collapsed;
        PagePlayground.Visibility = pageKey == "Playground" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RebuildStackEdgeTabs(string currentPage)
    {
        StackEdgeTabsPanel.Children.Clear();
        var style = TryFindResource("StackEdgeTabStyle") as Style;
        var iconFont = TryFindResource("IconFont") as FontFamily;

        foreach (var (key, title, glyph) in SubPages)
        {
            if (key == currentPage) continue;

            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(new TextBlock
            {
                Text = glyph,
                FontFamily = iconFont,
                FontSize = 12,
                Margin = new Thickness(0, 1, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });

            var btn = new Button { Content = content, Style = style, Tag = key };
            btn.Click += (_, _) => NavigateToPage(key);
            StackEdgeTabsPanel.Children.Add(btn);
        }
    }

    // ───────────── Event Sync & Summaries ─────────────

    private void OnPluginsChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        RefreshPluginsList();
        RefreshOverviewSummaries();
    });

    private void OnSettingsServiceChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _suppressEvents = true;
            var enabled = _settingsService.Settings.Enabled;
            OverviewMasterToggle.IsChecked = enabled;
            GeneralMasterToggle.IsChecked = enabled;
            _suppressEvents = false;
            RefreshOverviewSummaries();
        });
    }

    private void OnThemeServiceChanged(object? sender, ThemeChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            SyncAppearanceControls();
            PopulateInspectorIconPresets();
            RefreshPluginsList();
            RefreshOverviewSummaries();
            RenderLivePreview();
        });
    }

    private void OnToolbarAppearanceChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            SyncAppearanceControls();
            RefreshOverviewSummaries();
            RenderLivePreview();
        });
    }

    private void OnDiagnosticsEntryAdded(object? sender, string line)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (DiagnosticsBox.Text.Length > 0) DiagnosticsBox.AppendText(Environment.NewLine);
            DiagnosticsBox.AppendText(line);
            DiagnosticsBox.ScrollToEnd();
        });
    }

    private void RefreshOverviewSummaries()
    {
        var s = _settingsService.Settings;
        StatusText.Text = s.Enabled ? "正在监听划词" : "划词监听已暂停";
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, s.Enabled ? "SuccessBrush" : "CautionBrush");
        OverviewThemePill.Text = ThemeResolver.GetDisplayName(_themeService.CurrentPreference);

        var triggerLabel = s.TriggerMode switch
        {
            TriggerMode.RequireCtrlKey => "Ctrl + 划词",
            TriggerMode.RequireAltKey => "Alt + 划词",
            _ => "鼠标拖拽划词"
        };
        var startupSegment = StartupService.IsStartupEnabled() ? " · 开机自启" : string.Empty;
        TileGeneral.Summary = $"{(s.Enabled ? "已启用" : "已暂停")} · {triggerLabel}{startupSegment} · {(s.EnableClipboardFallback ? "剪贴板回退" : "仅 UIA")}";

        var scalePercent = Math.Round(ThemeResolver.ClampToolbarScale(s.ToolbarScale) * 100);
        var popupMs = ThemeResolver.ResolvePopupDurationMs(s.ToolbarPopupSpeed, s.ToolbarPopupDurationMs);
        var popupSpeedLabel = ThemeResolver.GetPopupSpeedDisplayName(s.ToolbarPopupSpeed);
        TileAppearance.Summary = $"{ThemeResolver.GetDisplayName(_themeService.CurrentPreference)} · {ThemeResolver.GetMaterialDisplayName(s.ToolbarMaterial)} · 尺寸 {scalePercent:0}% · {popupSpeedLabel}({popupMs}ms)";

        var allPlugins = _pluginRegistry.GetAllPlugins();
        var enabledCount = allPlugins.Count(p => p.Enabled);
        TilePlugins.Summary = $"已启用 {enabledCount} / {allPlugins.Count} 个 · 兼容 PopClip";
        TilePlayground.Summary = "实时划词测试 · 捕获通道与日志诊断";
    }

    private void LoadAllSettings()
    {
        _suppressEvents = true;
        var s = _settingsService.Settings;
        GettingStartedSection.Visibility = s.ShowGettingStarted ? Visibility.Visible : Visibility.Collapsed;
        OverviewMasterToggle.IsChecked = s.Enabled;
        GeneralMasterToggle.IsChecked = s.Enabled;
        LaunchAtStartupCheck.IsChecked = StartupService.IsStartupEnabled();
        SelectListBoxByTag(TriggerModeSegmented, s.TriggerMode.ToString());
        DoubleClickCheck.IsChecked = s.EnableDoubleClickSelection;
        DialogDoubleClickCheck.IsChecked = s.EnableDialogDoubleClickSummon;
        ClipboardFallbackCheck.IsChecked = false;
        FullscreenDisableCheck.IsChecked = s.DisableInFullscreen;
        MaxActionsBox.Text = s.MaxVisibleActions.ToString();
        DragThresholdBox.Text = s.DragThresholdPixels.ToString();
        ExcludedAppsBox.Text = string.Join(", ", s.ExcludedApps);
        ClipboardBlockedAppsBox.Text = string.Join(", ", s.ClipboardFallbackBlockedApps);
        _suppressEvents = false;

        SyncAppearanceControls();
    }

    private void SyncAppearanceControls()
    {
        _suppressEvents = true;
        var s = _settingsService.Settings;
        SelectListBoxByTag(ThemeTileList, _themeService.CurrentPreference.ToString());
        SelectListBoxByTag(MaterialSegmented, s.ToolbarMaterial.ToString());
        SelectListBoxByTag(DisplayModeSegmented, s.DisplayMode.ToString());

        var scalePct = Math.Round(ThemeResolver.ClampToolbarScale(s.ToolbarScale) * 100);
        ToolbarScaleSlider.Value = scalePct;
        ToolbarScaleValueText.Text = $"{scalePct:0}%";

        var radius = ThemeResolver.ClampCornerRadius(s.ToolbarCornerRadius);
        CornerRadiusSlider.Value = radius;
        CornerRadiusValueText.Text = $"{radius:0} px";

        var popupMs = ThemeResolver.ResolvePopupDurationMs(s.ToolbarPopupSpeed, s.ToolbarPopupDurationMs);
        SelectListBoxByTag(PopupSpeedSegmented, s.ToolbarPopupSpeed.ToString());
        PopupDurationSlider.Value = popupMs;
        PopupDurationValueText.Text = popupMs == 0 ? "0 ms" : $"{popupMs} ms";
        var gapPx = ThemeResolver.ClampSelectionGapPx(s.ToolbarSelectionGapPx);
        SelectionGapSlider.Value = gapPx;
        SelectionGapValueText.Text = $"{gapPx} px";
        SelectListBoxByTag(ToolbarPlacementSegmented, s.ToolbarPlacement.ToString());
        RefreshAppPlacementChips();

        var effectiveName = _themeService.IsDarkEffective ? "深色模式" : "浅色模式";
        EffectiveThemeHintText.Text = _themeService.CurrentPreference == ToolbarTheme.System
            ? $"当前跟随 Windows 系统外观（实际生效：{effectiveName}），与划词浮窗、系统托盘右键菜单实时同步。"
            : $"当前已固定为{effectiveName}，切换后立即生效并与划词浮窗、系统托盘实时同步。";
        _suppressEvents = false;
    }

    // ───────────── Live WYSIWYG Preview Stage ─────────────

    private void RenderLivePreview()
    {
        var isDark = _themeService.IsDarkEffective;
        var s = _settingsService.Settings;
        var radius = ThemeResolver.ClampCornerRadius(s.ToolbarCornerRadius);
        var showLabel = s.DisplayMode != ToolbarDisplayMode.IconOnly;
        var showIcon = s.DisplayMode != ToolbarDisplayMode.TextOnly;
        var metrics = FloatingToolbarWindow.ComputeSizeMetrics(s, showLabel);

        PreviewStageBackdrop.Background = isDark
            ? new LinearGradientBrush(Color.FromRgb(26, 28, 34), Color.FromRgb(36, 30, 48), new Point(0, 0), new Point(1, 1))
            : new LinearGradientBrush(Color.FromRgb(246, 246, 246), Color.FromRgb(236, 238, 246), new Point(0, 0), new Point(1, 1));

        FloatingToolbarWindow.ApplyMaterialVisual(
            PreviewPillBorder,
            PreviewAcrylicNoiseLayer,
            PreviewLiquidGlassSheenLayer,
            PreviewLiquidGlassTopHighlight,
            PreviewLiquidGlassInnerRim,
            null,
            PreviewBottomPointer,
            PreviewPillShadow,
            _themeService.EffectiveTheme,
            s.ToolbarMaterial,
            radius);

        PreviewContentHost.Margin = metrics.ContainerPadding;
        PreviewPillBorder.Width = double.NaN;
        PreviewPillBorder.MinHeight = 0;

        var ptrW = Math.Round(12.0 * metrics.Scale, 1);
        var ptrH = Math.Round(6.0 * metrics.Scale, 1);
        PreviewBottomPointer.Points = new PointCollection { new(0, 0), new(ptrW, 0), new(ptrW / 2.0, ptrH) };

        PreviewContentHost.Children.Clear();
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var fg = isDark ? new SolidColorBrush(Color.FromRgb(250, 250, 250)) : new SolidColorBrush(Color.FromArgb(242, 24, 24, 27));
        var invFg = isDark ? new SolidColorBrush(Color.FromRgb(24, 24, 24)) : Brushes.White;
        var sep = isDark ? new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)) : new SolidColorBrush(Color.FromArgb(24, 0, 0, 0));

        var samples = new (string Icon, string Label)[]
        {
            ("symbol:copy", "复制"),
            ("symbol:search", "搜索"),
            ("symbol:translate", "翻译"),
            ("square AA", "转大写")
        };

        for (var i = 0; i < samples.Length; i++)
        {
            if (i > 0)
            {
                var sepMargin = Math.Round((showLabel ? 0.5 : 1.5) * metrics.Scale, 1);
                panel.Children.Add(new Border
                {
                    Width = 1,
                    Height = metrics.SeparatorHeight,
                    Margin = new Thickness(sepMargin, 0, sepMargin, 0),
                    Background = sep,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            var itemHorizPad = Math.Round((showLabel ? 6.5 : 7.5) * metrics.Scale, 1);
            var itemPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(itemHorizPad, metrics.ButtonPadding.Top * 0.52, itemHorizPad, metrics.ButtonPadding.Bottom * 0.52)
            };
            if (showIcon)
            {
                var iconEl = VectorIconFactory.CreateIcon(samples[i].Icon, fg, invFg, size: metrics.IconSize);
                if (showLabel && !string.IsNullOrEmpty(samples[i].Label))
                {
                    iconEl.Margin = new Thickness(0, 0, Math.Round(4.0 * metrics.Scale, 1), 0);
                }
                itemPanel.Children.Add(iconEl);
            }

            if (showLabel && !string.IsNullOrEmpty(samples[i].Label))
            {
                var tb = new TextBlock
                {
                    Text = samples[i].Label,
                    FontSize = showIcon ? metrics.FontSize : metrics.TextOnlyFontSize,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = fg,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 0.5)
                };
                TextOptions.SetTextFormattingMode(tb, TextFormattingMode.Display);
                itemPanel.Children.Add(tb);
            }

            panel.Children.Add(itemPanel);
        }

        PreviewContentHost.Children.Add(panel);
    }

    // ───────────── Appearance & Behavior Control Handlers ─────────────

    private void OnMasterEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        var enabled = (sender as CheckBox)?.IsChecked == true;
        _suppressEvents = true;
        OverviewMasterToggle.IsChecked = enabled;
        GeneralMasterToggle.IsChecked = enabled;
        _suppressEvents = false;

        _settingsService.Settings.Enabled = enabled;
        _settingsService.Save();
        RefreshOverviewSummaries();
    }

    private void OnLaunchAtStartupChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        var desired = LaunchAtStartupCheck.IsChecked == true;
        var (success, error) = StartupService.SetStartupEnabled(desired);
        if (!success)
        {
            _suppressEvents = true;
            LaunchAtStartupCheck.IsChecked = !desired;
            _suppressEvents = false;
            MessageBox.Show(this, $"设置开机自启失败：{error}", "Selector", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settingsService.Settings.LaunchAtStartup = desired;
        _settingsService.Save();
        _diagnostics.Write(desired ? "已开启开机自动启动（登录时静默驻留托盘）" : "已关闭开机自动启动");
        RefreshOverviewSummaries();
    }

    private void OnTriggerSegmentedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (TriggerModeSegmented.SelectedItem is ListBoxItem item &&
            Enum.TryParse<TriggerMode>(item.Tag?.ToString(), out var mode))
        {
            _settingsService.Settings.TriggerMode = mode;
            _settingsService.Save();
            RefreshOverviewSummaries();
        }
    }

    private void OnQuickBoolSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        var s = _settingsService.Settings;
        s.EnableDoubleClickSelection = DoubleClickCheck.IsChecked == true;
        s.EnableDialogDoubleClickSummon = DialogDoubleClickCheck.IsChecked == true;
        s.EnableClipboardFallback = ClipboardFallbackCheck.IsChecked == true;
        s.DisableInFullscreen = FullscreenDisableCheck.IsChecked == true;
        _settingsService.Save();
        RefreshOverviewSummaries();
    }

    private void OnSaveGeneralFieldsClick(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Settings;
        if (int.TryParse(MaxActionsBox.Text.Trim(), out var maxActions))
            s.MaxVisibleActions = Math.Clamp(maxActions, 1, 24);
        if (int.TryParse(DragThresholdBox.Text.Trim(), out var threshold))
            s.DragThresholdPixels = Math.Clamp(threshold, 3, 60);

        s.ExcludedApps = ExcludedAppsBox.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        s.ClipboardFallbackBlockedApps = ClipboardBlockedAppsBox.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        _settingsService.Save();
        _themeService.NotifyToolbarAppearanceChanged();
        RefreshOverviewSummaries();
        MessageBox.Show(this, "设置已保存并立即生效。", "Selector", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnThemeTileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (ThemeTileList.SelectedItem is ListBoxItem item &&
            Enum.TryParse<ToolbarTheme>(item.Tag?.ToString(), out var theme))
        {
            _themeService.SetTheme(theme);
        }
    }

    private void OnMaterialSegmentedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (MaterialSegmented.SelectedItem is ListBoxItem item &&
            Enum.TryParse<ToolbarMaterial>(item.Tag?.ToString(), out var material))
        {
            _themeService.SetToolbarMaterial(material);
        }
    }

    private void OnToolbarScaleChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents || ToolbarScaleValueText is null) return;
        var scale = ThemeResolver.ClampToolbarScale(e.NewValue / 100.0);
        ToolbarScaleValueText.Text = $"{Math.Round(scale * 100):0}%";
        _themeService.SetToolbarScale(scale);
    }

    private void OnToolbarScaleValueMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToolbarScaleSlider.Value = 100;
            e.Handled = true;
        }
    }

    private void OnCornerRadiusChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents || CornerRadiusValueText is null) return;
        var val = ThemeResolver.ClampCornerRadius(e.NewValue);
        CornerRadiusValueText.Text = $"{val:0} px";
        _themeService.SetToolbarCornerRadius(val);
    }

    private void OnDisplayModeSegmentedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (DisplayModeSegmented.SelectedItem is ListBoxItem item &&
            Enum.TryParse<ToolbarDisplayMode>(item.Tag?.ToString(), out var mode))
        {
            _settingsService.Settings.DisplayMode = mode;
            _settingsService.Save();
            _themeService.NotifyToolbarAppearanceChanged();
        }
    }

    private void OnPopupSpeedSegmentedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (PopupSpeedSegmented.SelectedItem is ListBoxItem item &&
            Enum.TryParse<ToolbarPopupSpeed>(item.Tag?.ToString(), out var speed))
        {
            var targetMs = speed == ToolbarPopupSpeed.Custom
                ? ThemeResolver.ClampPopupDurationMs((int)Math.Round(PopupDurationSlider.Value))
                : ThemeResolver.ResolvePopupDurationMs(speed, _settingsService.Settings.ToolbarPopupDurationMs);

            _suppressEvents = true;
            PopupDurationSlider.Value = targetMs;
            PopupDurationValueText.Text = $"{targetMs} ms";
            _suppressEvents = false;

            _themeService.SetToolbarPopupSpeed(speed, targetMs);
            PlayPreviewEntranceAnimation(targetMs);
        }
    }

    private void OnPopupDurationChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents || PopupDurationValueText is null) return;
        var ms = ThemeResolver.ClampPopupDurationMs((int)Math.Round(e.NewValue));
        PopupDurationValueText.Text = $"{ms} ms";
        var preset = ThemeResolver.ResolvePopupSpeedPreset(ms);

        _suppressEvents = true;
        SelectListBoxByTag(PopupSpeedSegmented, preset.ToString());
        _suppressEvents = false;

        _themeService.SetToolbarPopupSpeed(ToolbarPopupSpeed.Custom, ms);
    }

    private void OnPopupDurationSliderMouseUp(object sender, MouseButtonEventArgs e)
    {
        PlayPreviewEntranceAnimation(_themeService.CurrentPopupDurationMs);
    }

    private void OnPopupDurationValueMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _themeService.SetToolbarPopupSpeed(ToolbarPopupSpeed.Fast, ThemeResolver.FastPopupDurationMs);
            PlayPreviewEntranceAnimation(ThemeResolver.FastPopupDurationMs);
            e.Handled = true;
        }
    }

    private void OnReplayPopupPreviewClick(object sender, RoutedEventArgs e)
    {
        PlayPreviewEntranceAnimation(_themeService.CurrentPopupDurationMs);
    }

    private bool _isPickingWindow;

    // Shared window-picker state for the two process-list settings cards.
    private bool _isPickingList;
    private Border? _activeListPicker;
    private TextBox? _activeListTarget;
    private TextBlock? _activeListHint;

    private void OnSelectionGapChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents || SelectionGapValueText is null) return;
        var gapPx = ThemeResolver.ClampSelectionGapPx((int)Math.Round(e.NewValue));
        SelectionGapValueText.Text = $"{gapPx} px";
        _settingsService.Settings.ToolbarSelectionGapPx = gapPx;
        _settingsService.Save();
        _themeService.NotifyToolbarAppearanceChanged();
    }

    private void OnSelectionGapValueMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _suppressEvents = true;
            SelectionGapSlider.Value = ThemeResolver.DefaultSelectionGapPx;
            SelectionGapValueText.Text = $"{ThemeResolver.DefaultSelectionGapPx} px";
            _suppressEvents = false;
            _settingsService.Settings.ToolbarSelectionGapPx = ThemeResolver.DefaultSelectionGapPx;
            _settingsService.Save();
            _themeService.NotifyToolbarAppearanceChanged();
            e.Handled = true;
        }
    }

    private void OnWindowPickerMouseDown(object sender, MouseButtonEventArgs e)
    {
        StopListPicker();
        _isPickingWindow = true;
        WindowPickerTarget.Opacity = 0.45;
        WindowPickerTarget.CaptureMouse();
        Mouse.OverrideCursor = Cursors.Cross;
        WindowPickerHintText.Text = "拖拽准星到目标窗口上松开…";
        e.Handled = true;
    }

    private void OnWindowPickerMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPickingWindow) return;
        if (Native.Win32Interop.TryGetProcessNameAtCursor(out var procName, Environment.ProcessId))
        {
            var normalized = AppSettings.NormalizeProcessName(procName);
            AppPlacementProcessBox.Text = normalized;
            WindowPickerHintText.Text = $"已瞄准窗口：{normalized}（松开确认）";
        }
    }

    private void OnWindowPickerMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPickingWindow) return;
        if (Native.Win32Interop.TryGetProcessNameAtCursor(out var procName, Environment.ProcessId))
        {
            AppPlacementProcessBox.Text = AppSettings.NormalizeProcessName(procName);
        }
        StopWindowPicker();
        e.Handled = true;
    }

    private void OnWindowPickerLostCapture(object sender, MouseEventArgs e)
    {
        StopWindowPicker();
    }

    private void StopWindowPicker()
    {
        if (!_isPickingWindow) return;
        _isPickingWindow = false;
        WindowPickerTarget.Opacity = 1.0;
        if (WindowPickerTarget.IsMouseCaptured)
        {
            WindowPickerTarget.ReleaseMouseCapture();
        }
        Mouse.OverrideCursor = null;
        WindowPickerHintText.Text = string.IsNullOrWhiteSpace(AppPlacementProcessBox.Text)
            ? "提示：按住左侧准星拖拽到目标窗口上松开，自动填入进程名"
            : $"已识别应用：{AppPlacementProcessBox.Text}，选择方向后点击「添加」即可";
    }

    private string DefaultListPickerHint(Border? picker) =>
        picker == ExcludedAppsPickerTarget
            ? "提示：拖拽准星到目标窗口，自动标记并加入排除列表"
            : "提示：拖拽准星到目标窗口，自动标记并加入禁回退名单";

    private static bool ContainsProcessMark(string? csv, string processName) =>
        (csv ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(item => string.Equals(AppSettings.NormalizeProcessName(item), processName, StringComparison.OrdinalIgnoreCase));

    private static string AddProcessMark(string? csv, string processName)
    {
        var items = (csv ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (!items.Any(item => string.Equals(AppSettings.NormalizeProcessName(item), processName, StringComparison.OrdinalIgnoreCase)))
        {
            items.Add(processName);
        }
        return string.Join(", ", items);
    }

    private void OnListPickerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border picker) return;

        StopWindowPicker();
        StopListPicker();

        _activeListPicker = picker;
        if (picker == ExcludedAppsPickerTarget)
        {
            _activeListTarget = ExcludedAppsBox;
            _activeListHint = ExcludedAppsPickerHint;
        }
        else
        {
            _activeListTarget = ClipboardBlockedAppsBox;
            _activeListHint = ClipboardBlockedPickerHint;
        }

        _isPickingList = true;
        picker.Opacity = 0.45;
        picker.CaptureMouse();
        Mouse.OverrideCursor = Cursors.Cross;
        _activeListHint!.Text = "拖拽准星到目标窗口上松开…";
        e.Handled = true;
    }

    private void OnListPickerMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPickingList || _activeListHint is null) return;
        if (Native.Win32Interop.TryGetProcessNameAtCursor(out var procName, Environment.ProcessId))
        {
            var normalized = AppSettings.NormalizeProcessName(procName);
            _activeListHint.Text = ContainsProcessMark(_activeListTarget?.Text, normalized)
                ? $"已瞄准：{normalized}（已标记）"
                : $"已瞄准：{normalized}（松开即标记）";
        }
    }

    private void OnListPickerMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPickingList) return;

        string? finalHint = null;
        if (Native.Win32Interop.TryGetProcessNameAtCursor(out var procName, Environment.ProcessId))
        {
            var normalized = AppSettings.NormalizeProcessName(procName);
            if (_activeListTarget is { } target)
            {
                var alreadyMarked = ContainsProcessMark(target.Text, normalized);
                target.Text = AddProcessMark(target.Text, normalized);
                finalHint = alreadyMarked
                    ? $"已标记项：{normalized}（已存在，未重复添加）"
                    : $"已标记应用：{normalized}";
            }
        }

        StopListPicker(finalHint);
        e.Handled = true;
    }

    private void OnListPickerLostCapture(object sender, MouseEventArgs e)
    {
        StopListPicker();
    }

    private void StopListPicker(string? finalHint = null)
    {
        if (!_isPickingList) return;
        _isPickingList = false;

        if (_activeListPicker is { } picker)
        {
            picker.Opacity = 1.0;
            if (picker.IsMouseCaptured) picker.ReleaseMouseCapture();
        }

        Mouse.OverrideCursor = null;
        if (_activeListHint is { } hint)
        {
            hint.Text = finalHint ?? DefaultListPickerHint(_activeListPicker);
        }

        _activeListPicker = null;
        _activeListTarget = null;
        _activeListHint = null;
    }

    private void OnToolbarPlacementSegmentedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (ToolbarPlacementSegmented.SelectedItem is ListBoxItem item &&
            Enum.TryParse<ToolbarPlacement>(item.Tag?.ToString(), out var placement))
        {
            _settingsService.Settings.ToolbarPlacement = placement;
            _settingsService.Save();
            _themeService.NotifyToolbarAppearanceChanged();
        }
    }

    private void OnAddAppPlacementClick(object sender, RoutedEventArgs e)
    {
        var proc = AppSettings.NormalizeProcessName(AppPlacementProcessBox.Text);
        if (string.IsNullOrWhiteSpace(proc))
        {
            return;
        }

        var placement = ToolbarPlacement.Below;
        if (AppPlacementDirectionSegmented.SelectedItem is ListBoxItem item &&
            Enum.TryParse<ToolbarPlacement>(item.Tag?.ToString(), out var parsed))
        {
            placement = parsed;
        }

        var map = _settingsService.Settings.AppToolbarPlacements;
        var existingKey = map.Keys.FirstOrDefault(k => string.Equals(AppSettings.NormalizeProcessName(k), proc, StringComparison.OrdinalIgnoreCase));
        if (existingKey is not null && !string.Equals(existingKey, proc, StringComparison.Ordinal))
        {
            map.Remove(existingKey);
        }

        map[proc] = placement;
        AppPlacementProcessBox.Text = string.Empty;
        _settingsService.Save();
        RefreshAppPlacementChips();
    }

    private void RefreshAppPlacementChips()
    {
        if (AppPlacementRulesPanel is null) return;
        AppPlacementRulesPanel.Children.Clear();

        var map = _settingsService.Settings.AppToolbarPlacements;
        if (map is null || map.Count == 0)
        {
            AppPlacementRulesPanel.Children.Add(new TextBlock
            {
                Text = "暂无特定应用规则，全部跟随默认弹出位置",
                FontSize = 11.5,
                Foreground = TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray,
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }

        var subtleBg = TryFindResource("CardBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(24, 128, 128, 128));
        var borderBrush = TryFindResource("ControlBorderBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));
        var primaryText = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Black;
        var accentText = TryFindResource("AccentTextBrush") as Brush ?? Brushes.DodgerBlue;
        var secondaryText = TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray;

        foreach (var kv in map.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var procKey = kv.Key;
            var placement = kv.Value;

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = procKey,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = primaryText,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });

            var toggleBtn = new Button
            {
                Content = placement == ToolbarPlacement.Below ? "下方" : "上方",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = accentText,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 1, 4, 1),
                Cursor = Cursors.Hand,
                ToolTip = "点击切换上方/下方弹出"
            };
            toggleBtn.Click += (_, _) =>
            {
                _settingsService.Settings.AppToolbarPlacements[procKey] =
                    placement == ToolbarPlacement.Below ? ToolbarPlacement.Above : ToolbarPlacement.Below;
                _settingsService.Save();
                RefreshAppPlacementChips();
            };
            row.Children.Add(toggleBtn);

            var removeBtn = new Button
            {
                Content = "×",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = secondaryText,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(5, 0, 2, 1),
                Cursor = Cursors.Hand,
                ToolTip = "移除此应用规则"
            };
            removeBtn.Click += (_, _) =>
            {
                _settingsService.Settings.AppToolbarPlacements.Remove(procKey);
                _settingsService.Save();
                RefreshAppPlacementChips();
            };
            row.Children.Add(removeBtn);

            var chip = new Border
            {
                Background = subtleBg,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 3, 6, 3),
                Margin = new Thickness(6, 4, 0, 0),
                Child = row
            };
            AppPlacementRulesPanel.Children.Add(chip);
        }
    }

    private void PlayPreviewEntranceAnimation(int durationMs)
    {
        if (PreviewPillContainer is null) return;

        PreviewPillContainer.BeginAnimation(OpacityProperty, null);
        PreviewPopSlide.BeginAnimation(TranslateTransform.YProperty, null);
        PreviewPopScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PreviewPopScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        if (durationMs <= 0 || !SelectorMotion.Enabled)
        {
            PreviewPillContainer.Opacity = 1;
            PreviewPopSlide.Y = 0;
            PreviewPopScale.ScaleX = 1;
            PreviewPopScale.ScaleY = 1;
            return;
        }

        var dur = TimeSpan.FromMilliseconds(durationMs);
        var fadeDur = TimeSpan.FromMilliseconds(Math.Max(25, Math.Round(durationMs * 0.65)));
        var isSnappy = durationMs <= 140;
        var popEase = isSnappy ? SelectorMotion.CubicOutEase : SelectorMotion.ToolbarPopEase;
        var startScale = isSnappy ? 0.93 : 0.89;
        var travelPx = isSnappy ? 7.0 : 11.0;

        PreviewPillContainer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, fadeDur) { EasingFunction = SelectorMotion.CubicOutEase });
        PreviewPopSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(travelPx, 0, dur) { EasingFunction = SelectorMotion.StandardEase });
        PreviewPopScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(startScale, 1.0, dur) { EasingFunction = popEase });
        PreviewPopScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(startScale, 1.0, dur) { EasingFunction = popEase });
    }

    // ───────────── Plugin Management Handlers ─────────────

    private void PopulateInspectorIconPresets()
    {
        InspectorIconPresets.Children.Clear();
        var fg = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Black;
        var invFg = TryFindResource("SurfaceBrush") as Brush ?? Brushes.White;

        foreach (var preset in VectorIconFactory.Presets)
        {
            var btn = new Button
            {
                Content = VectorIconFactory.CreateIcon(preset.Value, fg, invFg, size: 15),
                ToolTip = $"{preset.Label} ({preset.Value})",
                Width = 32,
                Height = 30,
                MinHeight = 0,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 5, 5),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand
            };
            btn.Click += (_, _) =>
            {
                PluginIconBox.Text = preset.Value;
                if (PluginsListBox.SelectedItem is PluginListItem selected)
                {
                    _pluginRegistry.SetCustomIcon(selected.Id, preset.Value);
                    _themeService.NotifyToolbarAppearanceChanged();
                    _diagnostics.Write($"已更新插件「{selected.Name}」图标为: {preset.Value}");
                }
            };
            InspectorIconPresets.Children.Add(btn);
        }
    }

    private void RefreshPluginsList()
    {
        var selectedId = (PluginsListBox.SelectedItem as PluginListItem)?.Id;
        var fg = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Black;
        var invFg = TryFindResource("SurfaceBrush") as Brush ?? Brushes.White;

        var all = _pluginRegistry.GetAllPlugins();
        var count = all.Count;
        var items = all
            .Select((m, idx) => new PluginListItem
            {
                Manifest = m,
                Enabled = m.Enabled,
                CanMoveUp = idx > 0,
                CanMoveDown = idx < count - 1,
                IconVisual = VectorIconFactory.CreateIcon(m.Icon, fg, invFg, size: 16)
            })
            .ToList();

        PluginsListBox.ItemsSource = items;
        if (selectedId is not null)
        {
            PluginsListBox.SelectedItem = items.FirstOrDefault(i => i.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase));
        }
        else if (items.Count > 0)
        {
            PluginsListBox.SelectedIndex = 0;
        }
    }

    private void OnPluginToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.DataContext is PluginListItem item)
        {
            _pluginRegistry.SetEnabled(item.Id, cb.IsChecked == true);
        }
    }

    private void OnPluginSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _optionGetters.Clear();
        OptionsContainer.Children.Clear();
        SaveOptionsButton.Visibility = Visibility.Collapsed;

        if (PluginsListBox.SelectedItem is not PluginListItem item)
        {
            DetailIconHost.Content = null;
            DetailTitleText.Text = "请选择左侧插件";
            DetailMetaText.Text = string.Empty;
            DetailConditionText.Text = string.Empty;
            PluginIconBox.Text = string.Empty;
            SaveIconButton.IsEnabled = false;
            BrowseIconButton.IsEnabled = false;
            ResetIconButton.IsEnabled = false;
            PluginDisplayModeSegmented.IsEnabled = false;
            ToggleIconColorModeButton.Visibility = Visibility.Collapsed;
            return;
        }

        var m = item.Manifest;
        var fg = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Black;
        var invFg = TryFindResource("SurfaceBrush") as Brush ?? Brushes.White;

        DetailIconHost.Content = VectorIconFactory.CreateIcon(m.Icon, fg, invFg, size: 16);
        DetailTitleText.Text = m.Name;
        var displayModeLabel = m.DisplayMode switch
        {
            ToolbarDisplayMode.IconOnly => "仅图标",
            ToolbarDisplayMode.TextOnly => "仅名称",
            ToolbarDisplayMode.IconAndText => "图标+名称",
            _ => "跟随全局"
        };
        DetailMetaText.Text = $"ID: {m.Id}\n类型: {m.Kind} · 来源: {item.SourceLabel} · 展示: {displayModeLabel} · 执行后: {m.After}" +
                              (string.IsNullOrWhiteSpace(m.SourceFilePath) ? string.Empty : $"\n文件: {m.SourceFilePath}");
        DetailConditionText.Text =
            $"需求条件: {(m.Requirements.Count > 0 ? string.Join(", ", m.Requirements) : "无")}\n" +
            $"正则过滤: {(string.IsNullOrWhiteSpace(m.Regex) ? "无" : m.Regex)}\n" +
            $"限定进程: {(m.AllowedApps.Count > 0 ? string.Join(", ", m.AllowedApps) : "全部应用")}";

        _suppressEvents = true;
        PluginDisplayModeSegmented.IsEnabled = true;
        SelectListBoxByTag(PluginDisplayModeSegmented, m.DisplayMode?.ToString() ?? "FollowGlobal");
        _suppressEvents = false;

        PluginIconBox.Text = m.Icon;
        SaveIconButton.IsEnabled = true;
        BrowseIconButton.IsEnabled = true;
        ResetIconButton.IsEnabled = !string.Equals(m.Icon, m.DefaultIcon, StringComparison.Ordinal);
        if (VectorIconFactory.TryExtractImageFileSpec(m.Icon, out _, out var forceColor))
        {
            ToggleIconColorModeButton.Visibility = Visibility.Visible;
            ToggleIconColorModeButton.Content = forceColor ? "切换为自适应单色" : "保留原色";
        }
        else
        {
            ToggleIconColorModeButton.Visibility = Visibility.Collapsed;
        }

        if (m.Options.Count == 0)
        {
            var emptyHint = new TextBlock { Text = "该插件暂无可配置选项。", FontSize = 12 };
            emptyHint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            OptionsContainer.Children.Add(emptyHint);
            return;
        }

        var resolved = _pluginRegistry.GetResolvedOptions(m);
        foreach (var opt in m.Options)
        {
            var currentVal = resolved.TryGetValue(opt.Key, out var val) ? val : opt.DefaultValue;

            if (opt.Type == PluginOptionType.Boolean)
            {
                var cb = new CheckBox
                {
                    Content = opt.Label,
                    IsChecked = string.Equals(currentVal, "true", StringComparison.OrdinalIgnoreCase),
                    Margin = new Thickness(0, 2, 0, 8)
                };
                _optionGetters[opt.Key] = () => cb.IsChecked == true ? "true" : "false";
                OptionsContainer.Children.Add(cb);
                if (!string.IsNullOrWhiteSpace(opt.Description))
                {
                    var descBlock = new TextBlock { Text = opt.Description, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -4, 0, 10) };
                    descBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                    OptionsContainer.Children.Add(descBlock);
                }
                continue;
            }

            var optLabel = new TextBlock { Text = opt.Label, FontWeight = FontWeights.Medium, Margin = new Thickness(0, 0, 0, 3) };
            optLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            OptionsContainer.Children.Add(optLabel);
            if (!string.IsNullOrWhiteSpace(opt.Description))
            {
                var descBlock = new TextBlock { Text = opt.Description, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5) };
                descBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                OptionsContainer.Children.Add(descBlock);
            }

            if (opt.Type == PluginOptionType.Choice && opt.Choices.Count > 0)
            {
                var combo = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
                var selectedIdx = 0;
                for (var i = 0; i < opt.Choices.Count; i++)
                {
                    var code = opt.Choices[i];
                    var display = (i < opt.ChoiceLabels.Count && !string.IsNullOrWhiteSpace(opt.ChoiceLabels[i]))
                        ? $"{opt.ChoiceLabels[i]} ({code})"
                        : code;
                    combo.Items.Add(new ComboBoxItem { Content = display, Tag = code });
                    if (string.Equals(code, currentVal, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i;
                    }
                }
                combo.SelectedIndex = selectedIdx;
                _optionGetters[opt.Key] = () => (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? currentVal;
                OptionsContainer.Children.Add(combo);
            }
            else
            {
                var tb = new TextBox
                {
                    Text = currentVal,
                    Margin = new Thickness(0, 0, 0, 10)
                };
                _optionGetters[opt.Key] = () => tb.Text.Trim();
                OptionsContainer.Children.Add(tb);
            }
        }

        SaveOptionsButton.Visibility = Visibility.Visible;
    }

    private void OnSaveIconClick(object sender, RoutedEventArgs e)
    {
        if (PluginsListBox.SelectedItem is not PluginListItem item) return;
        var raw = PluginIconBox.Text.Trim();
        if (VectorIconFactory.TryExtractImageFileSpec(raw, out var path, out var forceColor) &&
            !raw.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("file-color:", StringComparison.OrdinalIgnoreCase))
        {
            raw = forceColor ? $"file-color:{path}" : $"file:{path}";
        }
        _pluginRegistry.SetCustomIcon(item.Id, raw);
        _themeService.NotifyToolbarAppearanceChanged();
        _diagnostics.Write($"已更新插件「{item.Name}」图标为: {raw}");
    }

    private void OnBrowsePluginIconClick(object sender, RoutedEventArgs e)
    {
        if (PluginsListBox.SelectedItem is not PluginListItem item) return;

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"为「{item.Name}」选择自定义浮窗图标",
            Filter = "图片与矢量图标 (*.png;*.svg;*.ico;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.svg;*.ico;*.jpg;*.jpeg;*.webp;*.bmp|所有文件 (*.*)|*.*",
            Multiselect = false
        };

        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName)) return;

        try
        {
            var storedPath = VectorIconFactory.SaveCustomIconFile(dlg.FileName, item.Id, AppPaths.GetCustomIconsDirectory());
            var iconSpec = $"file:{storedPath}";
            PluginIconBox.Text = iconSpec;
            _pluginRegistry.SetCustomIcon(item.Id, iconSpec);
            _themeService.NotifyToolbarAppearanceChanged();
            _diagnostics.Write($"已为插件「{item.Name}」应用自定义图标: {Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导入图标失败：{ex.Message}", "Selector", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnToggleIconColorModeClick(object sender, RoutedEventArgs e)
    {
        if (PluginsListBox.SelectedItem is not PluginListItem item) return;
        if (!VectorIconFactory.TryExtractImageFileSpec(item.Icon, out var path, out var forceColor)) return;

        var nextSpec = forceColor ? $"file:{path}" : $"file-color:{path}";
        PluginIconBox.Text = nextSpec;
        _pluginRegistry.SetCustomIcon(item.Id, nextSpec);
        _themeService.NotifyToolbarAppearanceChanged();
        _diagnostics.Write($"已切换插件「{item.Name}」图标色彩模式为: {(forceColor ? "自适应深浅色单色" : "保留原色")}");
    }

    private void OnResetPluginIconClick(object sender, RoutedEventArgs e)
    {
        if (PluginsListBox.SelectedItem is not PluginListItem item) return;
        _pluginRegistry.ResetCustomIcon(item.Id);
        _themeService.NotifyToolbarAppearanceChanged();
        _diagnostics.Write($"已恢复插件「{item.Name}」默认图标");
    }

    private void OnPluginDisplayModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (PluginsListBox.SelectedItem is not PluginListItem item) return;
        if (PluginDisplayModeSegmented.SelectedItem is not ListBoxItem selected) return;

        var tag = selected.Tag?.ToString();
        ToolbarDisplayMode? mode = tag switch
        {
            "IconOnly" => ToolbarDisplayMode.IconOnly,
            "TextOnly" => ToolbarDisplayMode.TextOnly,
            "IconAndText" => ToolbarDisplayMode.IconAndText,
            _ => null
        };

        if (item.Manifest.DisplayMode == mode) return;

        _pluginRegistry.SetDisplayMode(item.Id, mode);
        _themeService.NotifyToolbarAppearanceChanged();
        var label = mode switch
        {
            ToolbarDisplayMode.IconOnly => "仅图标",
            ToolbarDisplayMode.TextOnly => "仅名称",
            ToolbarDisplayMode.IconAndText => "图标 + 名称",
            _ => "跟随全局"
        };
        _diagnostics.Write($"已设置插件「{item.Name}」浮窗展示形式为: {label}");
    }

    private void OnSaveOptionsClick(object sender, RoutedEventArgs e)
    {
        if (PluginsListBox.SelectedItem is not PluginListItem item) return;
        var values = _optionGetters.ToDictionary(kv => kv.Key, kv => kv.Value());
        _pluginRegistry.SaveOptionValues(item.Id, values);
        MessageBox.Show(this, "插件选项已保存。", "Selector", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnAddPluginClick(object sender, RoutedEventArgs e)
    {
        var dialog = new PluginEditorDialog { Owner = this };
        _themeService.ApplyWindowTheme(dialog);
        if (dialog.ShowDialog() == true && dialog.ResultManifest is not null)
        {
            _pluginRegistry.AddOrUpdateCustomPlugin(dialog.ResultManifest);
        }
    }

    private void OnImportPopClipClick(object sender, RoutedEventArgs e)
    {
        var dialog = new PopClipImportDialog { Owner = this };
        _themeService.ApplyWindowTheme(dialog);
        if (dialog.ShowDialog() == true && dialog.ParsedManifest is not null)
        {
            var added = _pluginRegistry.AddOrUpdateCustomPlugin(dialog.ParsedManifest);
            _diagnostics.Write($"已导入 PopClip 插件: {added.Name} ({added.Kind})");
            MessageBox.Show(this, $"已成功导入并启用 PopClip 插件「{added.Name}」！", "Selector", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnEditPluginClick(object sender, RoutedEventArgs e)
    {
        if (PluginsListBox.SelectedItem is not PluginListItem item) return;
        if (item.Manifest.Source != PluginSourceType.UserCustom)
        {
            MessageBox.Show(this, "内置或外部文件插件可在右侧直接自定义图标与配置项；外部文件也可打开插件目录编辑后点击重载。", "Selector", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new PluginEditorDialog(item.Manifest) { Owner = this };
        _themeService.ApplyWindowTheme(dialog);
        if (dialog.ShowDialog() == true && dialog.ResultManifest is not null)
        {
            _pluginRegistry.AddOrUpdateCustomPlugin(dialog.ResultManifest);
        }
    }

    private void OnDeletePluginClick(object sender, RoutedEventArgs e)
    {
        if (PluginsListBox.SelectedItem is not PluginListItem item) return;

        if (item.Manifest.Source == PluginSourceType.UserCustom)
        {
            if (MessageBox.Show(this, $"确认删除自定义插件「{item.Name}」吗？", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _pluginRegistry.RemoveCustomPlugin(item.Id);
            }
            return;
        }

        if (item.Manifest.Source == PluginSourceType.ExternalFile &&
            !string.IsNullOrWhiteSpace(item.Manifest.SourceFilePath) &&
            Path.GetFullPath(item.Manifest.SourceFilePath).StartsWith(Path.GetFullPath(_userPluginsDir), StringComparison.OrdinalIgnoreCase))
        {
            if (MessageBox.Show(this, $"确认卸载已安装的扩展「{item.Name}」并删除其插件目录吗？", "确认卸载", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _pluginRegistry.RemoveInstalledExternalPlugin(item.Id, _userPluginsDir);
                SetPluginDropStatus("SuccessBrush", $"已卸载扩展「{item.Name}」");
            }
            return;
        }

        MessageBox.Show(this, "官方内置或随程序附带的插件不可删除，你可以取消勾选将其停用。", "Selector", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnRowMoveUpClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.DataContext is PluginListItem item)
        {
            _pluginRegistry.MovePlugin(item.Id, -1);
        }
    }

    private void OnRowMoveDownClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.DataContext is PluginListItem item)
        {
            _pluginRegistry.MovePlugin(item.Id, +1);
        }
    }

    // ───────────── Tactile Lifted Drag-and-Drop Plugin Reordering ─────────────

    private void OnPluginsListPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInteractiveListChild(e.OriginalSource as DependencyObject))
        {
            ResetDragCandidate();
            return;
        }

        var container = FindVisualAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is not PluginListItem item)
        {
            ResetDragCandidate();
            return;
        }

        var idx = PluginsListBox.ItemContainerGenerator.IndexFromContainer(container);
        if (idx < 0)
        {
            ResetDragCandidate();
            return;
        }

        _dragStartPoint = e.GetPosition(PluginsListBox);
        _dragGrabOffsetY = e.GetPosition(container).Y;
        _dragSourceContainer = container;
        _dragSourceItem = item;
        _dragSourceIndex = idx;
        _dragTargetSlot = idx;
    }

    private void OnPluginsListPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragSourceItem is null || _dragSourceContainer is null)
        {
            if (_isDraggingPlugin) EndPluginDrag(commit: false);
            return;
        }

        var pos = e.GetPosition(PluginsListBox);
        if (!_isDraggingPlugin)
        {
            if (Math.Abs(pos.Y - _dragStartPoint.Y) < 5 && Math.Abs(pos.X - _dragStartPoint.X) < 5)
            {
                return;
            }
            BeginPluginDrag(pos);
        }

        UpdatePluginDrag(pos);
        e.Handled = true;
    }

    private void OnPluginsListPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingPlugin)
        {
            EndPluginDrag(commit: true);
            e.Handled = true;
        }
        else
        {
            ResetDragCandidate();
        }
    }

    private void OnPluginsListLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDraggingPlugin)
        {
            EndPluginDrag(commit: false);
        }
    }

    private void BeginPluginDrag(Point pos)
    {
        if (_dragSourceContainer is null) return;

        try
        {
            _isDraggingPlugin = true;
            _dragAdornerLayer = AdornerLayer.GetAdornerLayer(PluginsListBox);
            if (_dragAdornerLayer is not null)
            {
                var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.CornflowerBlue;
                var surface = TryFindResource("FlyoutBrush") as Brush ?? Brushes.White;
                _dragAdorner = new PluginDragAdorner(PluginsListBox, _dragSourceContainer, accent, surface);
                _dragAdornerLayer.Add(_dragAdorner);
            }

            _dragSourceContainer.Opacity = 0.25;
            PluginsListBox.Cursor = Cursors.SizeNS;
            PluginsListBox.CaptureMouse();
            UpdatePluginDrag(pos);
        }
        catch (Exception ex)
        {
            _diagnostics.Write($"插件拖拽启动异常：{ex.Message}");
            EndPluginDrag(commit: false);
        }
    }

    private void UpdatePluginDrag(Point pos)
    {
        if (_dragSourceContainer is null) return;

        // Smooth edge auto-scroll when dragging near top or bottom of the list
        var scrollViewer = FindVisualDescendant<ScrollViewer>(PluginsListBox);
        if (scrollViewer is not null)
        {
            const double edgeZone = 30.0;
            if (pos.Y < edgeZone && scrollViewer.VerticalOffset > 0)
            {
                scrollViewer.ScrollToVerticalOffset(Math.Max(0, scrollViewer.VerticalOffset - 12));
            }
            else if (pos.Y > PluginsListBox.ActualHeight - edgeZone && scrollViewer.VerticalOffset < scrollViewer.ScrollableHeight)
            {
                scrollViewer.ScrollToVerticalOffset(Math.Min(scrollViewer.ScrollableHeight, scrollViewer.VerticalOffset + 12));
            }
        }

        var count = PluginsListBox.Items.Count;
        var targetSlot = count;
        var insertY = PluginsListBox.ActualHeight - 2;

        for (var i = 0; i < count; i++)
        {
            if (PluginsListBox.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem itemContainer ||
                itemContainer.ActualHeight <= 0)
            {
                continue;
            }

            var top = itemContainer.TranslatePoint(new Point(0, 0), PluginsListBox).Y;
            var mid = top + itemContainer.ActualHeight * 0.5;
            if (pos.Y < mid)
            {
                targetSlot = i;
                insertY = Math.Clamp(top, 2, PluginsListBox.ActualHeight - 2);
                break;
            }

            targetSlot = i + 1;
            insertY = Math.Clamp(top + itemContainer.ActualHeight, 2, PluginsListBox.ActualHeight - 2);
        }

        _dragTargetSlot = targetSlot;

        var ghostHeight = Math.Max(36, _dragSourceContainer.ActualHeight);
        var ghostTop = Math.Clamp(pos.Y - _dragGrabOffsetY, -4, Math.Max(0, PluginsListBox.ActualHeight - ghostHeight + 4));
        _dragAdorner?.UpdatePosition(ghostTop, insertY);
    }

    private void EndPluginDrag(bool commit)
    {
        var draggedId = _dragSourceItem?.Id;
        var sourceIdx = _dragSourceIndex;
        var targetSlot = _dragTargetSlot;

        if (_dragAdornerLayer is not null && _dragAdorner is not null)
        {
            _dragAdornerLayer.Remove(_dragAdorner);
        }
        _dragAdorner = null;
        _dragAdornerLayer = null;

        if (_dragSourceContainer is not null)
        {
            _dragSourceContainer.Opacity = 1.0;
        }

        _isDraggingPlugin = false;
        PluginsListBox.Cursor = null;
        if (PluginsListBox.IsMouseCaptured)
        {
            PluginsListBox.ReleaseMouseCapture();
        }
        ResetDragCandidate();

        if (commit && draggedId is not null && sourceIdx >= 0 && targetSlot >= 0)
        {
            var finalIndex = targetSlot > sourceIdx ? targetSlot - 1 : targetSlot;
            if (finalIndex != sourceIdx)
            {
                _pluginRegistry.MovePluginToIndex(draggedId, finalIndex);
                RefreshPluginsList();
                SelectPluginById(draggedId);
            }
        }
    }

    private void ResetDragCandidate()
    {
        _dragSourceItem = null;
        _dragSourceContainer = null;
        _dragSourceIndex = -1;
        _dragTargetSlot = -1;
    }

    private static DependencyObject? GetParentObject(DependencyObject dep) =>
        dep is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(dep)
            : LogicalTreeHelper.GetParent(dep);

    private static bool IsInteractiveListChild(DependencyObject? dep)
    {
        while (dep is not null && dep is not ListBoxItem)
        {
            if (dep is ButtonBase or ScrollBar or Thumb)
            {
                return true;
            }
            dep = GetParentObject(dep);
        }
        return false;
    }

    private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = GetParentObject(current);
        }
        return null;
    }

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var found = FindVisualDescendant<T>(child);
            if (found is not null) return found;
        }
        return null;
    }

    private void OnOpenPopClipExtensionsClick(object sender, RoutedEventArgs e) => OpenExternalUrl(PopClipExtensionsUrl);

    private void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开浏览器链接：{ex.Message}", "Selector", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnInstallPluginFilesClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 PopClip / Selector 扩展文件",
            Multiselect = true,
            Filter = "支持的所有扩展 (*.popclipextz;*.zip;*.json;*.ts;*.js;*.popcliptxt;*.yaml;*.yml)|*.popclipextz;*.zip;*.json;*.ts;*.js;*.popcliptxt;*.yaml;*.yml|PopClip 扩展包 (*.popclipextz;*.zip)|*.popclipextz;*.zip|PopClip 脚本/Snippet (*.ts;*.js;*.popcliptxt;*.yaml;*.yml;*.txt)|*.ts;*.js;*.popcliptxt;*.yaml;*.yml;*.txt|Selector JSON (*.json)|*.json|所有文件 (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0)
        {
            await InstallPluginPathsAsync(dialog.FileNames);
        }
    }

    private void OnPluginsPageDragEnter(object sender, DragEventArgs e)
    {
        if (IsExternalPluginDrop(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            PluginDropOverlay.Visibility = Visibility.Visible;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void OnPluginsPageDragOver(object sender, DragEventArgs e)
    {
        if (IsExternalPluginDrop(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            PluginDropOverlay.Visibility = Visibility.Visible;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void OnPluginsPageDragLeave(object sender, DragEventArgs e)
    {
        var pos = e.GetPosition(PagePlugins);
        if (pos.X <= 1 || pos.Y <= 1 || pos.X >= PagePlugins.ActualWidth - 1 || pos.Y >= PagePlugins.ActualHeight - 1)
        {
            PluginDropOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnPluginsPageDrop(object sender, DragEventArgs e)
    {
        PluginDropOverlay.Visibility = Visibility.Collapsed;
        if (!IsExternalPluginDrop(e.Data)) return;
        e.Handled = true;

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            await InstallPluginPathsAsync(files);
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.UnicodeText) &&
            e.Data.GetData(DataFormats.UnicodeText) is string text &&
            PopClipSnippetParser.LooksLikePopClipSnippet(text))
        {
            if (_pluginRegistry.TryImportPopClipSnippet(text, out var imported, out var err) && imported is not null)
            {
                SetPluginDropStatus("SuccessBrush", $"已安装并启用 PopClip Snippet「{imported.Name}」");
                _diagnostics.Write($"通过拖入文本安装 PopClip Snippet：{imported.Name} ({imported.Kind})");
                SelectPluginById(imported.Id);
            }
            else
            {
                SetPluginDropStatus("CriticalBrush", $"Snippet 安装失败：{err}");
            }
        }
    }

    private static bool IsExternalPluginDrop(IDataObject data)
    {
        if (data.GetDataPresent(DataFormats.FileDrop)) return true;
        if (data.GetDataPresent(DataFormats.UnicodeText) &&
            data.GetData(DataFormats.UnicodeText) is string text &&
            PopClipSnippetParser.LooksLikePopClipSnippet(text))
        {
            return true;
        }
        return false;
    }

    private async Task InstallPluginPathsAsync(string[] paths)
    {
        if (_isInstallingPlugins)
        {
            SetPluginDropStatus("CautionBrush", "正在安装上一个扩展包，请稍候...");
            return;
        }

        _isInstallingPlugins = true;
        ChoosePluginFileBtn.IsEnabled = false;
        SetPluginDropStatus("CautionBrush", $"正在解析/重编译并安装 {paths.Length} 个扩展项...");

        try
        {
            var batch = await Task.Run(() =>
                PluginPackageInstaller.InstallFromPaths(paths, _userPluginsDir, _pluginRegistry));

            if (batch.SucceededCount > 0 && batch.FailedCount == 0)
            {
                var names = string.Join("、", batch.Items.Where(i => i.Success).Select(i => i.Recompiled ? $"「{i.PluginName}」(已自动重编译)" : $"「{i.PluginName}」"));
                SetPluginDropStatus("SuccessBrush", $"已安装并启用 {batch.SucceededCount} 个扩展：{names}");
                _diagnostics.Write($"拖入安装扩展成功：{names}");
            }
            else if (batch.SucceededCount > 0 && batch.FailedCount > 0)
            {
                var firstErr = batch.Items.First(i => !i.Success);
                SetPluginDropStatus("CautionBrush", $"成功安装 {batch.SucceededCount} 个，失败 {batch.FailedCount} 个（{firstErr.SourceName}: {firstErr.ErrorMessage}）");
                _diagnostics.Write($"批量安装部分失败：{firstErr.SourceName} - {firstErr.ErrorMessage}");
            }
            else
            {
                var firstErr = batch.Items.FirstOrDefault();
                var reason = firstErr is null ? "未检测到有效扩展文件" : $"{firstErr.SourceName}：{firstErr.ErrorMessage}";
                SetPluginDropStatus("CriticalBrush", $"安装失败：{reason}");
                _diagnostics.Write($"安装扩展失败：{reason}");
            }

            // Synchronously refresh list on UI thread before selecting to prevent PluginsChanged InvokeAsync race
            RefreshPluginsList();
            RefreshOverviewSummaries();

            var lastInstalledId = batch.Items.LastOrDefault(i => i.Success)?.PluginId;
            if (!string.IsNullOrWhiteSpace(lastInstalledId))
            {
                SelectPluginById(lastInstalledId);
            }
        }
        catch (Exception ex)
        {
            SetPluginDropStatus("CriticalBrush", $"安装异常：{ex.Message}");
            _diagnostics.Write($"安装扩展异常：{ex.Message}");
        }
        finally
        {
            _isInstallingPlugins = false;
            ChoosePluginFileBtn.IsEnabled = true;
        }
    }

    private void SetPluginDropStatus(string dotBrushKey, string message)
    {
        PluginDropStatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotBrushKey);
        PluginDropStatusText.Text = message;
    }

    private void SelectPluginById(string pluginId)
    {
        if (PluginsListBox.ItemsSource is IEnumerable<PluginListItem> items)
        {
            var match = items.FirstOrDefault(i => i.Id.Equals(pluginId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                PluginsListBox.SelectedItem = match;
                PluginsListBox.ScrollIntoView(match);
            }
        }
    }

    private void OnReloadPluginsClick(object sender, RoutedEventArgs e)
    {
        _pluginRegistry.Reload();
        _diagnostics.Write($"已重新扫描 plugins/ 目录，当前共 {_pluginRegistry.GetAllPlugins().Count} 个插件");
        MessageBox.Show(this, "已重新扫描并加载全部插件。", "Selector", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnOpenPluginsFolderClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_userPluginsDir);
        Process.Start(new ProcessStartInfo { FileName = _userPluginsDir, UseShellExecute = true });
    }

    private void OnClearLogClick(object sender, RoutedEventArgs e)
    {
        _diagnostics.Clear();
        DiagnosticsBox.Clear();
    }

    private static void SelectListBoxByTag(ListBox listBox, string tag)
    {
        foreach (ListBoxItem item in listBox.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                listBox.SelectedItem = item;
                return;
            }
        }
    }
}
