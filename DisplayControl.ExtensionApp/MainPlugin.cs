using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WidBar.SDK;
using Windows.UI.ViewManagement;

namespace DisplayControl.ExtensionApp;

public sealed class MainPlugin : WidgetPluginBase, IConfigurableWidgetPlugin, IWidgetFlyoutLifecycle
{
    private readonly DisplayControlService _service = new();
    private readonly UISettings _uiSettings = new();
    private readonly ObservableCollection<MonitorState> _monitors = [];
    private readonly Dictionary<string, MonitorRowElements> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _writeLock = new();
    private readonly Dictionary<WriteTarget, uint> _pendingWrites = new();

    private Settings _settings = new();
    private DispatcherQueue? _dispatcher;
    private Grid? _previewRoot;
    private StackPanel? _previewItemsPanel;
    private readonly Dictionary<string, TextBlock> _previewValueTexts = new(StringComparer.OrdinalIgnoreCase);
    private TextBlock? _linkedPreviewValueText;
    private string _previewStructureKey = string.Empty;
    private Action? _settingsPreviewUpdater;
    private Grid? _flyoutRoot;
    private Grid? _flyoutHeader;
    private ScrollViewer? _flyoutScroll;
    private StackPanel? _flyoutBody;
    private Microsoft.UI.Windowing.AppWindow? _flyoutAppWindow;
    private XamlRoot? _flyoutXamlRoot;
    private IntPtr _flyoutHwnd;
    private FlyoutWindowInterop.SubclassProc? _flyoutSubclassProc;
    private double _desiredContentHeightDip;
    private StackPanel? _monitorList;
    private ToggleButton? _linkButton;
    private TextBlock? _statusText;
    private StackPanel? _sharedPanel;
    private Slider? _sharedSlider;
    private TextBlock? _sharedValueText;
    private TextBlock? _sharedHintText;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _settleTimer;
    private DispatcherTimer? _systemRefreshTimer;
    private bool _refreshing;
    private bool _updatingControls;
    private bool _disposed;
    private bool _writerRunning;
    private bool _hasReadOnce;
    private bool _hasExplicitSettings;
    private bool _baseSettingsLinkMonitors;
    private LinkOverrideState? _linkOverride;
    private bool _confirmDialogOpen;
    private DateTimeOffset _writeErrorUntilUtc = DateTimeOffset.MinValue;
    private string? _writeErrorText;
    private bool _suppressInitialFocus;
    private bool _isFlyoutOpen;
    private bool _isFlyoutUserSizing;
    private bool _pendingOpenResize = true;
    private bool _flyoutResizeQueued;
    private bool _flyoutLayoutRecheckHooked;
    private bool _preRevealGuardHooked;
    private int _preRevealGuardFrames;
    private bool _measureDirty = true;
    private bool _adjustingFlyoutHeight;
    private bool _resizeAnimActive;
    private IntPtr _resizeAnimHwnd;
    private int _resizeAnimLeft;
    private int _resizeAnimWidth;
    private int _resizeAnimStartHeight;
    private int _resizeAnimTargetHeight;
    private int _resizeAnimAnchorEdge;
    private bool _resizeAnimTopAnchored;
    private double _resizeAnimDurationMs;
    private Stopwatch? _resizeAnimWatch;
    private Storyboard? _contentFadeStoryboard;
    private int _lastChromePx = -1;
    private double _lastChromeScale;
    private int _lastPreviewWidth;
    private string _rowStructureKey = string.Empty;
    private DateTimeOffset _lastUserChangeUtc = DateTimeOffset.MinValue;
    private int _changeGeneration;

    public override string Id => "com.jasperpell.displaycontrol";
    public override string Name => "Display Control";
    public override int PreviewLogicalWidth => ComputePreviewWidth();
    public override int FlyoutWidth => 390;
    public override int FlyoutHeight => ComputeInitialFlyoutHeight();

    private readonly record struct WriteTarget : IEquatable<WriteTarget>
    {
        public string MonitorId { get; }
        public string FeatureKey { get; }

        public WriteTarget(string monitorId, string featureKey)
        {
            MonitorId = monitorId;
            FeatureKey = featureKey;
        }

        public bool Equals(WriteTarget other) =>
            string.Equals(MonitorId, other.MonitorId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(FeatureKey, other.FeatureKey, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(MonitorId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(FeatureKey));
    }

    private sealed class Settings
    {
        public bool LinkMonitors { get; set; }
        public int MaxPreviewDisplays { get; set; } = 2;
        public bool ShowTaskbarIcons { get; set; } = true;
        public bool ShowPercentSign { get; set; } = true;
        public Dictionary<string, Dictionary<string, bool>> EnabledControls { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsControlEnabled(string monitorId, string featureKey, bool defaultValue)
        {
            if (EnabledControls.TryGetValue(monitorId, out var map) &&
                map.TryGetValue(featureKey, out var enabled))
            {
                return enabled;
            }
            return defaultValue;
        }

        public void SetControlEnabled(string monitorId, string featureKey, bool enabled, bool defaultValue)
        {
            if (!EnabledControls.TryGetValue(monitorId, out var map))
            {
                map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                EnabledControls[monitorId] = map;
            }

            if (enabled == defaultValue)
                map.Remove(featureKey);
            else
                map[featureKey] = enabled;

            if (map.Count == 0)
                EnabledControls.Remove(monitorId);
        }

        public bool HasAnyEnabledExtraControl()
        {
            foreach (var map in EnabledControls.Values)
            {
                foreach (var (featureKey, enabled) in map)
                {
                    if (enabled && !string.Equals(featureKey, DisplayFeatureCatalog.BrightnessKey, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        public bool ControlsEqual(Settings other)
        {
            if (EnabledControls.Count != other.EnabledControls.Count)
                return false;

            foreach (var (monitorId, map) in EnabledControls)
            {
                if (!other.EnabledControls.TryGetValue(monitorId, out var otherMap) || map.Count != otherMap.Count)
                    return false;
                foreach (var (featureKey, enabled) in map)
                {
                    if (!otherMap.TryGetValue(featureKey, out var otherEnabled) || enabled != otherEnabled)
                        return false;
                }
            }
            return true;
        }

        public Settings Clone()
        {
            var copy = new Settings
            {
                LinkMonitors = LinkMonitors,
                MaxPreviewDisplays = MaxPreviewDisplays,
                ShowTaskbarIcons = ShowTaskbarIcons,
                ShowPercentSign = ShowPercentSign,
            };
            foreach (var (monitorId, map) in EnabledControls)
                copy.EnabledControls[monitorId] = new Dictionary<string, bool>(map, StringComparer.OrdinalIgnoreCase);
            return copy;
        }

        private void Normalize()
        {
            if (MaxPreviewDisplays < 1)
                MaxPreviewDisplays = 2;

            var normalized = new Dictionary<string, Dictionary<string, bool>>(StringComparer.OrdinalIgnoreCase);
            if (EnabledControls is not null)
            {
                foreach (var (monitorId, map) in EnabledControls)
                {
                    if (string.IsNullOrWhiteSpace(monitorId) || map is null || map.Count == 0)
                        continue;
                    var inner = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (featureKey, enabled) in map)
                    {
                        if (!string.IsNullOrWhiteSpace(featureKey))
                            inner[featureKey] = enabled;
                    }
                    if (inner.Count > 0)
                        normalized[monitorId] = inner;
                }
            }
            EnabledControls = normalized;
        }

        public static Settings FromJson(string? json)
        {
            try
            {
                var parsed = string.IsNullOrWhiteSpace(json)
                    ? new Settings()
                    : JsonSerializer.Deserialize<Settings>(json) ?? new Settings();
                parsed.Normalize();
                return parsed;
            }
            catch
            {
                return new Settings();
            }
        }

        public string ToJson() => JsonSerializer.Serialize(this);
    }

    private sealed record LinkOverrideState(bool LinkMonitors, bool BaseSettingsLink);

    private sealed class ExtraControlElements
    {
        public FontIcon? Icon { get; init; }
        public TextBlock? ValueText { get; init; }
        public Slider? Slider { get; init; }
        public ToggleSwitch? Toggle { get; init; }
        public ComboBox? Combo { get; init; }
        public uint? LastConfirmedValue { get; set; }
    }

    private sealed class MonitorRowElements
    {
        public required TextBlock NameText { get; init; }
        public TextBlock? ValueText { get; init; }
        public Slider? Slider { get; init; }
        public Dictionary<string, ExtraControlElements> ExtraControls { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public override async Task InitializeAsync(IWidgetContext context)
    {
        await base.InitializeAsync(context);
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _hasExplicitSettings = !string.IsNullOrWhiteSpace(context.SettingsJson) && context.SettingsJson.Trim() != "{}";
        _settings = _hasExplicitSettings
            ? Settings.FromJson(context.SettingsJson)
            : LoadLocalState();
        _baseSettingsLinkMonitors = _settings.LinkMonitors;
        _linkOverride = LoadLinkOverride();
        if (_hasExplicitSettings && _linkOverride is not null && _linkOverride.BaseSettingsLink == _baseSettingsLinkMonitors)
            _settings.LinkMonitors = _linkOverride.LinkMonitors;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        _pollTimer.Tick += OnPoll;
        context.PreviewVisibilityChanged += OnPreviewVisibilityChanged;

        _settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _settleTimer.Tick += OnSettleTick;

        _systemRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _systemRefreshTimer.Tick += OnSystemRefreshTick;

        UpdatePollTimerState();
        await RefreshAsync();
    }

    public override UIElement? CreatePreviewContent()
    {
        _previewItemsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(10, 0, 10, 0),
        };

        _previewRoot = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        _previewRoot.PointerWheelChanged += OnPreviewPointerWheelChanged;
        _previewRoot.Children.Add(_previewItemsPanel);
        _previewStructureKey = string.Empty;
        SyncPreviewItems();
        _lastPreviewWidth = ComputePreviewWidth();
        UpdatePreviewToolTip();
        return _previewRoot;
    }

    private void OnPreviewPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;

        var delta = e.GetCurrentPoint(_previewRoot).Properties.MouseWheelDelta;
        var change = GetWheelBrightnessChange(delta);
        if (change == 0) return;

        var supported = GetBrightnessEnabledMonitors();
        if (supported.Length == 0 || _previewItemsPanel is null) return;

        if (_settings.LinkMonitors)
        {
            var current = GetLinkedDisplayPercent(supported);
            var requested = (byte)Math.Clamp(current + change, 0, 100);
            foreach (var monitor in supported)
                SetMonitorBrightnessLocal(monitor, requested);
            UpdateMonitorRowsInPlace();
            UpdateSharedPanel();

            UpdatePreview();
            QueueBrightnessWrites(supported.Select(m => m.Id), requested);
            e.Handled = true;
            return;
        }

        if (supported.Length == 1)
        {
            var single = supported[0];
            var requestedOnly = (byte)Math.Clamp(single.Percent + change, 0, 100);
            SetMonitorBrightnessLocal(single, requestedOnly);
            UpdateMonitorRowsInPlace();
            UpdateSharedPanel();

            UpdatePreview();
            QueueBrightnessWrites([single.Id], requestedOnly);
            e.Handled = true;
            return;
        }

        var point = e.GetCurrentPoint(_previewRoot).Position;
        MonitorState? target = null;
        double bestDistance = double.MaxValue;
        foreach (var monitor in supported)
        {
            if (_previewValueTexts.TryGetValue(monitor.Id, out var valueText) && valueText.ActualWidth > 0)
            {
                var bounds = valueText.TransformToVisual(_previewRoot)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, valueText.ActualWidth, valueText.ActualHeight));
                var centerX = bounds.X + bounds.Width / 2.0;
                var distance = Math.Abs(point.X - centerX);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    target = monitor;
                }
            }
        }
        if (target is null) return;

        var requestedSingle = (byte)Math.Clamp(target.Percent + change, 0, 100);
        SetMonitorBrightnessLocal(target, requestedSingle);
        UpdateMonitorRowsInPlace();
        UpdateSharedPanel();

        UpdatePreview();
        QueueBrightnessWrites([target.Id], requestedSingle);
        e.Handled = true;
    }

    public override UIElement? CreateFlyoutContent()
    {
        _monitorList = new StackPanel { Spacing = 10 };
        _statusText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
        _statusText.TextWrapping = TextWrapping.Wrap;
        _statusText.Margin = new Thickness(2, 0, 2, 0);
        _statusText.Visibility = Visibility.Collapsed;

        _sharedValueText = CreateThemedTextBlock("BodyTextBlockStyle", "TextFillColorPrimaryBrush");
        _sharedValueText.TextWrapping = TextWrapping.NoWrap;
        _sharedValueText.VerticalAlignment = VerticalAlignment.Center;
        Typography.SetNumeralAlignment(_sharedValueText, FontNumeralAlignment.Tabular);

        _sharedHintText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
        _sharedHintText.TextWrapping = TextWrapping.Wrap;
        _sharedHintText.Margin = new Thickness(0, 0, 0, 6);
        _sharedHintText.Visibility = Visibility.Collapsed;

        _sharedSlider = new NoWheelSlider
        {
            Minimum = 0,
            Maximum = 100,
            StepFrequency = 1,
            SmallChange = 1,
            LargeChange = 5,
        };
        AutomationProperties.SetName(_sharedSlider, "Shared brightness for all displays");
        _sharedSlider.ValueChanged += OnSharedSliderChanged;

        var sharedLabel = CreateThemedTextBlock("BodyStrongTextBlockStyle");
        sharedLabel.Text = "All displays";
        sharedLabel.TextWrapping = TextWrapping.NoWrap;
        sharedLabel.VerticalAlignment = VerticalAlignment.Center;

        var sharedContent = new StackPanel
        {
            Spacing = 0,
            Children = { sharedLabel, CreateSliderRow(_sharedSlider, _sharedValueText), _sharedHintText },
        };
        var sharedCard = CreateDisplayCard(sharedContent, endsWithSlider: true);
        sharedCard.Visibility = Visibility.Collapsed;
        _sharedPanel = new StackPanel
        {
            Visibility = Visibility.Collapsed,
            Children = { sharedCard },
        };

        var body = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(16, 0, 16, 12),
            VerticalAlignment = VerticalAlignment.Top,
        };
        body.Children.Add(_sharedPanel);
        body.Children.Add(_monitorList);
        body.Children.Add(_statusText);

        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(scroll, 1);

        var title = CreateThemedTextBlock("BodyLargeTextBlockStyle");
        title.Text = Name;
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;

        _linkButton = CreateLinkButton();

        var header = new StackPanel
        {
            Spacing = 0,
            Margin = new Thickness(16, 9, 76, 12),
            VerticalAlignment = VerticalAlignment.Top,
            Children = { title },
        };

        // Keep the link button in the header container ahead of scroll so Tab and reading order match visual layout.
        var headerRow = new Grid { MinHeight = 45 };
        headerRow.Children.Add(header);
        headerRow.Children.Add(_linkButton);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(headerRow);
        root.Children.Add(scroll);

        _flyoutRoot = root;
        _flyoutHeader = headerRow;
        _flyoutScroll = scroll;
        _flyoutBody = body;
        _isFlyoutOpen = false;
        _pendingOpenResize = true;
        _measureDirty = true;

        body.SizeChanged += (_, _) => ScheduleFlyoutResize(recheckAfterLayout: false);
        headerRow.SizeChanged += (_, _) => ScheduleFlyoutResize(recheckAfterLayout: false);
        root.SizeChanged += (_, _) =>
        {
            CaptureFlyoutChromePx();
            if (!_isFlyoutOpen || _pendingOpenResize)
                AdjustFlyoutHeight();
        };
        root.Loaded += (_, _) =>
        {
            AttachFlyoutWindowHooks();
            CaptureFlyoutChromePx();
            if (!_isFlyoutOpen || _pendingOpenResize)
                AdjustFlyoutHeight();
            else
                ScheduleFlyoutResize(recheckAfterLayout: true);
        };

        _suppressInitialFocus = true;
        root.GettingFocus += OnFlyoutGettingFocus;
        root.KeyDown += (_, _) => _suppressInitialFocus = false;
        root.PointerPressed += (_, _) => _suppressInitialFocus = false;

        SyncMonitorUi(forceRebuild: true);
        return root;
    }

    public UIElement? CreateSettingsContent(IWidgetSettingsContext context)
    {
        var draft = !string.IsNullOrWhiteSpace(context.SettingsJson) && context.SettingsJson.Trim() != "{}"
            ? Settings.FromJson(context.SettingsJson)
            : _settings.Clone();
        // Always reflect the effective link mode (including flyout toggle overrides).
        draft.LinkMonitors = _settings.LinkMonitors;

        var updating = false;
        var hostAlive = true;
        var previewStructureKey = string.Empty;
        var previewValueTexts = new Dictionary<string, TextBlock>(StringComparer.OrdinalIgnoreCase);
        TextBlock? linkedPreviewValueText = null;

        var livePreviewCard = CreateSettingsLivePreviewCard(out var previewItemsPanel, out var previewWidthText);

        void UpdateSettingsPreview(IReadOnlyList<MonitorState>? displaysOverride = null)
        {
            var displays = displaysOverride ?? _monitors;
            previewWidthText.Text = $"{ComputePreviewWidth(displays, draft)} px";
            SyncPreviewItemsCore(
                previewItemsPanel,
                displays,
                draft,
                ref previewStructureKey,
                previewValueTexts,
                ref linkedPreviewValueText);
        }

        var maxDisplaysCombo = new NoWheelComboBox
        {
            MinWidth = 180,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(maxDisplaysCombo, "Number of displays");

        var maxOption = Math.Max(4, Math.Max(_monitors.Count, draft.MaxPreviewDisplays));
        var maxItems = new List<ComboBoxItem>();
        for (var i = 1; i <= maxOption; i++)
        {
            var item = new ComboBoxItem { Content = i.ToString(), Tag = i };
            maxDisplaysCombo.Items.Add(item);
            maxItems.Add(item);
        }
        maxDisplaysCombo.SelectedItem = maxItems.FirstOrDefault(item => item.Tag is int val && val == draft.MaxPreviewDisplays)
            ?? maxItems.FirstOrDefault(item => item.Tag is int val && val == 2)
            ?? maxItems[0];
        maxDisplaysCombo.SelectionChanged += (_, _) =>
        {
            if (updating) return;
            if (maxDisplaysCombo.SelectedItem is ComboBoxItem item && item.Tag is int val)
            {
                draft.MaxPreviewDisplays = val;
                UpdateSettingsPreview();
                context.SaveSettings(draft.ToJson());
                context.RequestPreviewRefresh();
            }
        };

        var linkToggle = new ToggleSwitch
        {
            OnContent = "On",
            OffContent = "Off",
            MinWidth = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            IsOn = draft.LinkMonitors,
            AllowFocusOnInteraction = false,
        };
        AutomationProperties.SetName(linkToggle, "Link displays");
        linkToggle.Toggled += (_, _) =>
        {
            if (updating) return;
            draft.LinkMonitors = linkToggle.IsOn;
            ClearLinkOverride();
            UpdateSettingsPreview();
            context.SaveSettings(draft.ToJson());
            context.RequestPreviewRefresh();
        };

        var showIconsToggle = new ToggleSwitch
        {
            OnContent = "On",
            OffContent = "Off",
            MinWidth = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            IsOn = draft.ShowTaskbarIcons,
            AllowFocusOnInteraction = false,
        };
        AutomationProperties.SetName(showIconsToggle, "Show icons");
        showIconsToggle.Toggled += (_, _) =>
        {
            if (updating) return;
            draft.ShowTaskbarIcons = showIconsToggle.IsOn;
            UpdateSettingsPreview();
            context.SaveSettings(draft.ToJson());
            context.RequestPreviewRefresh();
        };

        var showPercentToggle = new ToggleSwitch
        {
            OnContent = "On",
            OffContent = "Off",
            MinWidth = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            IsOn = draft.ShowPercentSign,
            AllowFocusOnInteraction = false,
        };
        AutomationProperties.SetName(showPercentToggle, "Show percent sign");
        showPercentToggle.Toggled += (_, _) =>
        {
            if (updating) return;
            draft.ShowPercentSign = showPercentToggle.IsOn;
            UpdateSettingsPreview();
            context.SaveSettings(draft.ToJson());
            context.RequestPreviewRefresh();
        };

        var percentGlyph = CreateThemedTextBlock("BodyStrongTextBlockStyle", "TextFillColorSecondaryBrush");
        percentGlyph.Text = "%";
        percentGlyph.FontSize = 15;
        percentGlyph.HorizontalAlignment = HorizontalAlignment.Center;
        percentGlyph.VerticalAlignment = VerticalAlignment.Center;

        var linkDisplaysCard = CreateSettingsRowCard(
            CreateSymbolIcon("\uE71B", 16, "TextFillColorSecondaryBrush"),
            "Link displays",
            "Show and adjust one shared brightness level for all displays.",
            linkToggle);

        var taskbarSectionHeader = CreateSettingsSectionHeader("Taskbar preview");
        var taskbarSection = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                taskbarSectionHeader,
                CreateSettingsRowCard(
                    CreateSymbolIcon("\uE80A", 16, "TextFillColorSecondaryBrush"),
                    "Number of displays",
                    "How many displays the taskbar shows at most.",
                    maxDisplaysCombo),
                CreateSettingsRowCard(
                    CreateSymbolIcon("\uE7F4", 16, "TextFillColorSecondaryBrush"),
                    "Show icons",
                    null,
                    showIconsToggle),
                CreateSettingsRowCard(
                    percentGlyph,
                    "Show percent sign",
                    null,
                    showPercentToggle),
            },
        };

        const double minColumnWidth = 220;
        const double cardSpacing = 10;
        var displayCardsPanel = new Grid
        {
            ColumnSpacing = cardSpacing,
            RowSpacing = cardSpacing,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var currentCardElements = new List<FrameworkElement>();
        var currentColumnCount = 0;

        void LayoutDisplayCards(double availableWidth, bool force)
        {
            if (currentCardElements.Count == 0)
            {
                currentColumnCount = 0;
                return;
            }

            var maxColumns = Math.Max(1, currentCardElements.Count);
            var fittingColumns = availableWidth > 0
                ? Math.Max(1, (int)Math.Floor((availableWidth + cardSpacing) / (minColumnWidth + cardSpacing)))
                : 1;
            var columns = Math.Clamp(fittingColumns, 1, maxColumns);

            if (!force && columns == currentColumnCount)
                return;

            currentColumnCount = columns;
            displayCardsPanel.ColumnDefinitions.Clear();
            displayCardsPanel.RowDefinitions.Clear();

            for (var c = 0; c < columns; c++)
                displayCardsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var rows = (int)Math.Ceiling(currentCardElements.Count / (double)columns);
            for (var r = 0; r < rows; r++)
                displayCardsPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            for (var i = 0; i < currentCardElements.Count; i++)
            {
                var el = currentCardElements[i];
                Grid.SetColumn(el, i % columns);
                Grid.SetRow(el, i / columns);
            }
        }

        displayCardsPanel.SizeChanged += (_, e) => LayoutDisplayCards(e.NewSize.Width, force: false);

        void RebuildDisplayCards(IReadOnlyList<MonitorState> displays, bool loading)
        {
            updating = true;
            try
            {
                displayCardsPanel.Children.Clear();
                displayCardsPanel.ColumnDefinitions.Clear();
                displayCardsPanel.RowDefinitions.Clear();
                currentCardElements.Clear();
                currentColumnCount = 0;

                if (displays.Count == 0)
                {
                    displayCardsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    displayCardsPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var message = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
                    message.Text = loading ? "Detecting display features…" : "No displays detected.";
                    message.TextWrapping = TextWrapping.Wrap;
                    displayCardsPanel.Children.Add(message);
                    return;
                }

                foreach (var display in displays)
                {
                    var card = CreateSettingsDisplayCard(display, draft, context, () => updating, () => UpdateSettingsPreview());
                    if (card is FrameworkElement fe)
                    {
                        fe.HorizontalAlignment = HorizontalAlignment.Stretch;
                        fe.VerticalAlignment = VerticalAlignment.Top;
                        currentCardElements.Add(fe);
                        displayCardsPanel.Children.Add(fe);
                    }
                }

                LayoutDisplayCards(displayCardsPanel.ActualWidth, force: true);
            }
            finally
            {
                updating = false;
            }
        }

        var displaysSectionHeader = CreateSettingsSectionHeader("Displays");
        var refreshIcon = CreateSymbolIcon("\uE72C", 13, "TextFillColorSecondaryBrush");
        AutomationProperties.SetAccessibilityView(refreshIcon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var refreshButton = new Button
        {
            Width = 28,
            Height = 28,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Content = refreshIcon,
        };
        ToolTipService.SetToolTip(refreshButton, "Re-scan display capabilities");
        AutomationProperties.SetName(refreshButton, "Re-scan display capabilities");

        var displaysHeaderRow = new Grid();
        displaysHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        displaysHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        displaysHeaderRow.Children.Add(displaysSectionHeader);
        Grid.SetColumn(refreshButton, 1);
        displaysHeaderRow.Children.Add(refreshButton);

        var displaysSection = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                displaysHeaderRow,
                displayCardsPanel,
            },
        };

        UpdateSettingsPreview();
        RebuildDisplayCards(_monitors, loading: !_hasReadOnce);

        const double minSettingsContentWidthDip = 480;
        const double settingsHostHorizontalPaddingDip = 48; // SettingsHostWindow ScrollViewer padding: 24 left + 24 right.

        var root = new StackPanel
        {
            Spacing = 16,
            MinWidth = minSettingsContentWidthDip,
            Children = { livePreviewCard, linkDisplaysCard, taskbarSection, displaysSection },
        };

        XamlRoot? hookedXamlRoot = null;
        var lastMinWidthPx = 0;

        void ApplySettingsMinWidth()
        {
            var xamlRoot = root.XamlRoot;
            if (xamlRoot is null) return;

            var scale = xamlRoot.RasterizationScale;
            if (scale <= 0) scale = 1.0;

            var appWindowId = xamlRoot.ContentIslandEnvironment.AppWindowId;
            if (appWindowId.Value == 0) return;

            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(appWindowId);
            if (appWindow?.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            {
                var frameWidthPx = Math.Max(0, appWindow.Size.Width - appWindow.ClientSize.Width);
                var minWidthPx = (int)Math.Ceiling((minSettingsContentWidthDip + settingsHostHorizontalPaddingDip) * scale) + frameWidthPx;
                if (minWidthPx != lastMinWidthPx)
                {
                    presenter.PreferredMinimumWidth = minWidthPx;
                    lastMinWidthPx = minWidthPx;
                }
            }
        }

        void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplySettingsMinWidth();

        root.Loaded += (_, _) =>
        {
            if (root.XamlRoot is not null && !ReferenceEquals(hookedXamlRoot, root.XamlRoot))
            {
                if (hookedXamlRoot is not null)
                    hookedXamlRoot.Changed -= OnXamlRootChanged;
                hookedXamlRoot = root.XamlRoot;
                hookedXamlRoot.Changed += OnXamlRootChanged;
            }
            ApplySettingsMinWidth();
        };

        _settingsPreviewUpdater = () =>
        {
            if (!_disposed && hostAlive)
                UpdateSettingsPreview();
        };
        root.Unloaded += (_, _) =>
        {
            hostAlive = false;
            _settingsPreviewUpdater = null;
            if (hookedXamlRoot is not null)
            {
                hookedXamlRoot.Changed -= OnXamlRootChanged;
                hookedXamlRoot = null;
            }
        };

        void ProbeAndUpdateDisplayCards(bool forceProbe)
        {
            refreshButton.IsEnabled = false;
            var currentSettingsSnapshot = _settings.Clone();
            bool ShouldReadLocal(string monitorId, string featureKey)
            {
                var defaultEnabled = DisplayFeatureCatalog.ByKey.TryGetValue(featureKey, out var def) && def.DefaultEnabled;
                return currentSettingsSnapshot.IsControlEnabled(monitorId, featureKey, defaultEnabled);
            }

            _ = Task.Run(() => _service.ReadAll(ShouldReadLocal, forceProbeCapabilities: forceProbe))
                .ContinueWith(task =>
                {
                    if (task.IsFaulted || task.IsCanceled)
                    {
                        Trace.WriteLine($"[DisplayControl] Settings capability probe failed: {task.Exception?.GetBaseException().Message}");
                        _dispatcher?.TryEnqueue(() =>
                        {
                            if (!_disposed && hostAlive)
                                refreshButton.IsEnabled = true;
                        });
                        return;
                    }

                    var discovered = task.Result;
                    _dispatcher?.TryEnqueue(() =>
                    {
                        if (_disposed || !hostAlive) return;
                        refreshButton.IsEnabled = true;
                        RebuildDisplayCards(discovered, loading: false);

                        if (!_refreshing && DateTimeOffset.UtcNow - _lastUserChangeUtc > TimeSpan.FromMilliseconds(500))
                        {
                            _hasReadOnce = true;
                            _monitors.Clear();
                            foreach (var state in discovered)
                                _monitors.Add(state);
                            SyncMonitorUi(forceRebuild: false);
                            UpdatePreview();
                            UpdateStatus();
                        }
                        else
                        {
                            UpdateSettingsPreview(discovered);
                        }
                    });
                }, TaskScheduler.Default);
        }

        refreshButton.Click += (_, _) =>
        {
            if (!_disposed && hostAlive)
                ProbeAndUpdateDisplayCards(forceProbe: true);
        };

        ProbeAndUpdateDisplayCards(forceProbe: false);

        return root;
    }

    private static TextBlock CreateSettingsSectionHeader(string text)
    {
        var header = CreateThemedTextBlock("BodyStrongTextBlockStyle");
        header.Text = text;
        header.TextWrapping = TextWrapping.NoWrap;
        header.Margin = new Thickness(0, 2, 0, 2);
        return header;
    }

    private static UIElement CreateSettingsRowCard(
        UIElement icon,
        string title,
        string? subtitle,
        FrameworkElement trailingControl)
    {
        var card = (Border)XamlReader.Load(
            "<Border xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
            "Background=\"{ThemeResource CardBackgroundFillColorDefaultBrush}\" " +
            "BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\" " +
            "BorderThickness=\"1\" CornerRadius=\"6\" Padding=\"16,12\" MinHeight=\"56\" />");

        var iconHost = new Grid
        {
            Width = 22,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { icon },
        };
        AutomationProperties.SetAccessibilityView(iconHost, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

        var titleText = CreateThemedTextBlock("BodyTextBlockStyle");
        titleText.Text = title;
        titleText.TextWrapping = TextWrapping.Wrap;

        var labelStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleText },
        };
        if (!string.IsNullOrEmpty(subtitle))
        {
            var subtitleText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
            subtitleText.Text = subtitle;
            subtitleText.TextWrapping = TextWrapping.Wrap;
            labelStack.Children.Add(subtitleText);
        }

        var row = new Grid { ColumnSpacing = 14 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(iconHost);
        Grid.SetColumn(labelStack, 1);
        row.Children.Add(labelStack);
        Grid.SetColumn(trailingControl, 2);
        row.Children.Add(trailingControl);

        card.Child = row;
        return card;
    }

    private static UIElement CreateSettingsLivePreviewCard(
        out StackPanel previewItemsPanel,
        out TextBlock previewWidthText)
    {
        var card = (Border)XamlReader.Load(
            "<Border xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
            "Background=\"{ThemeResource CardBackgroundFillColorDefaultBrush}\" " +
            "BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\" " +
            "BorderThickness=\"1\" CornerRadius=\"8\" Padding=\"16\" />");

        var title = CreateThemedTextBlock("BodyStrongTextBlockStyle");
        title.Text = "Live preview";
        title.TextWrapping = TextWrapping.NoWrap;

        var subtitle = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
        subtitle.Text = "Your connected displays, as the taskbar shows them.";
        subtitle.TextWrapping = TextWrapping.Wrap;

        var headingStack = new StackPanel { Spacing = 1, Children = { title, subtitle } };

        previewWidthText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
        previewWidthText.TextWrapping = TextWrapping.NoWrap;
        previewWidthText.VerticalAlignment = VerticalAlignment.Center;
        previewWidthText.Margin = new Thickness(12, 0, 0, 0);
        Typography.SetNumeralAlignment(previewWidthText, FontNumeralAlignment.Tabular);

        var headerRow = new Grid();
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(headingStack);
        Grid.SetColumn(previewWidthText, 1);
        headerRow.Children.Add(previewWidthText);

        var strip = (Border)XamlReader.Load(
            "<Border xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
            "Background=\"{ThemeResource ControlFillColorDefaultBrush}\" " +
            "BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\" " +
            "BorderThickness=\"1\" CornerRadius=\"4\" Height=\"72\" />");

        previewItemsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(10, 0, 10, 0),
        };
        strip.Child = previewItemsPanel;

        card.Child = new StackPanel
        {
            Spacing = 12,
            Children = { headerRow, strip },
        };
        return card;
    }

    private UIElement CreateSettingsDisplayCard(
        MonitorState display,
        Settings draft,
        IWidgetSettingsContext context,
        Func<bool> isUpdating,
        Action onDraftChanged)
    {
        var card = (Border)XamlReader.Load(
            "<Border xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
            "Background=\"{ThemeResource CardBackgroundFillColorDefaultBrush}\" " +
            "BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\" " +
            "BorderThickness=\"1\" CornerRadius=\"6\" Padding=\"14,10\" />");

        var content = new StackPanel { Spacing = 8 };

        var nameText = CreateThemedTextBlock("BodyStrongTextBlockStyle");
        nameText.Text = display.Name;
        nameText.TextWrapping = TextWrapping.NoWrap;
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        nameText.IsTextTrimmedChanged += (tb, _) =>
            ToolTipService.SetToolTip(tb, tb.IsTextTrimmed ? tb.Text : null);

        var headerStack = new StackPanel { Spacing = 1, Children = { nameText } };
        if (!string.IsNullOrEmpty(display.ControlSubtitle))
        {
            var subtitleText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
            subtitleText.Text = display.ControlSubtitle;
            subtitleText.TextWrapping = TextWrapping.Wrap;
            headerStack.Children.Add(subtitleText);
        }
        content.Children.Add(headerStack);

        if (display.Features.Count == 0)
        {
            var emptyText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
            emptyText.Text = "No controllable features detected.";
            emptyText.TextWrapping = TextWrapping.Wrap;
            content.Children.Add(emptyText);
        }
        else
        {
            var divider = (Border)XamlReader.Load(
                "<Border xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                "Height=\"1\" Background=\"{ThemeResource DividerStrokeColorDefaultBrush}\" />");
            content.Children.Add(divider);

            var featureList = new StackPanel { Spacing = 4 };
            foreach (var feature in display.Features)
            {
                var row = new Grid { ColumnSpacing = 10, MinHeight = 32 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var icon = CreateSymbolIcon(feature.Definition.Glyph, 14, "TextFillColorSecondaryBrush");
                icon.VerticalAlignment = VerticalAlignment.Center;
                AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

                var label = CreateThemedTextBlock("BodyTextBlockStyle");
                label.Text = feature.Definition.Label;
                label.TextWrapping = TextWrapping.NoWrap;
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.VerticalAlignment = VerticalAlignment.Center;

                var toggle = new ToggleSwitch
                {
                    OnContent = string.Empty,
                    OffContent = string.Empty,
                    MinWidth = 0,
                    Padding = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    AllowFocusOnInteraction = false,
                    IsOn = draft.IsControlEnabled(display.Id, feature.Definition.Key, feature.Definition.DefaultEnabled),
                };
                AutomationProperties.SetName(toggle, $"{display.Name} {feature.Definition.Label}");

                var capturedDisplayId = display.Id;
                var capturedFeature = feature.Definition;
                toggle.Toggled += (_, _) =>
                {
                    if (isUpdating()) return;
                    draft.SetControlEnabled(capturedDisplayId, capturedFeature.Key, toggle.IsOn, capturedFeature.DefaultEnabled);
                    onDraftChanged();
                    context.SaveSettings(draft.ToJson());
                    context.RequestPreviewRefresh();
                };

                Grid.SetColumn(label, 1);
                Grid.SetColumn(toggle, 2);
                row.Children.Add(icon);
                row.Children.Add(label);
                row.Children.Add(toggle);
                featureList.Children.Add(row);
            }
            content.Children.Add(featureList);
        }

        card.Child = content;
        return card;
    }

    public override void OnSettingsDraftChanged(string settingsJson)
    {
        var hasExplicit = !string.IsNullOrWhiteSpace(settingsJson) && settingsJson.Trim() != "{}";
        Settings next;
        if (hasExplicit)
        {
            _hasExplicitSettings = true;
            next = Settings.FromJson(settingsJson);
            if (_linkOverride is not null && _linkOverride.BaseSettingsLink == next.LinkMonitors)
            {
                next.LinkMonitors = _linkOverride.LinkMonitors;
            }
            else if (_linkOverride is not null && next.LinkMonitors != _linkOverride.LinkMonitors)
            {
                _baseSettingsLinkMonitors = next.LinkMonitors;
                ClearLinkOverride();
            }
            else if (_linkOverride is null)
            {
                _baseSettingsLinkMonitors = next.LinkMonitors;
            }
        }
        else
        {
            next = LoadLocalState();
        }
        ApplySettings(next, persistLocal: false);
    }

    public void OnFlyoutShown()
    {
        StopPreRevealResizeGuard();
        AttachFlyoutWindowHooks();
        AdjustFlyoutHeight();
        _isFlyoutOpen = true;
        _pendingOpenResize = false;
        UpdatePollTimerState();
        if (DateTimeOffset.UtcNow - _lastUserChangeUtc > TimeSpan.FromMilliseconds(800))
            _ = RefreshAsync();
    }

    public void OnFlyoutHidden()
    {
        StopPreRevealResizeGuard();
        StopFlyoutResizeAnimation();
        StopFlyoutContentFade();
        _isFlyoutOpen = false;
        _pendingOpenResize = true;
        _suppressInitialFocus = true;
        UpdatePollTimerState();
    }

    private bool ShouldPoll => !_disposed && (_isFlyoutOpen || (Context?.IsPreviewVisible ?? true));

    private void UpdatePollTimerState()
    {
        if (_pollTimer is null) return;
        if (ShouldPoll)
        {
            if (!_pollTimer.IsEnabled)
                _pollTimer.Start();
        }
        else if (_pollTimer.IsEnabled)
        {
            _pollTimer.Stop();
        }
    }

    private void OnPreviewVisibilityChanged(object? sender, bool isVisible)
    {
        if (_disposed) return;
        Trace.WriteLine($"[DisplayControl] PreviewVisibilityChanged: {isVisible}");
        UpdatePollTimerState();
        if (isVisible)
        {
            UpdatePreview();
            if (DateTimeOffset.UtcNow - _lastUserChangeUtc > TimeSpan.FromMilliseconds(800))
                _ = RefreshAsync();
        }
    }

    private void OnFlyoutGettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        if (_suppressInitialFocus && args.InputDevice == FocusInputDeviceKind.None)
        {
            args.Cancel = true;
            _suppressInitialFocus = false;
        }
    }

    public override ValueTask DisposeAsync()
    {
        _disposed = true;
        if (Context is not null)
            Context.PreviewVisibilityChanged -= OnPreviewVisibilityChanged;
        _pollTimer?.Stop();
        _pollTimer = null;
        _settleTimer?.Stop();
        _settleTimer = null;
        _systemRefreshTimer?.Stop();
        _systemRefreshTimer = null;
        if (_previewRoot is not null)
            _previewRoot.PointerWheelChanged -= OnPreviewPointerWheelChanged;
        if (_flyoutRoot is not null)
            _flyoutRoot.GettingFocus -= OnFlyoutGettingFocus;
        DetachFlyoutWindowHooks();
        _service.Dispose();
        return ValueTask.CompletedTask;
    }

    private void ScheduleSystemRefresh()
    {
        if (_disposed) return;
        _dispatcher?.TryEnqueue(() =>
        {
            if (_disposed || _systemRefreshTimer is null) return;
            _systemRefreshTimer.Stop();
            _systemRefreshTimer.Start();
        });
    }

    private async void OnSystemRefreshTick(object? sender, object e)
    {
        try
        {
            _systemRefreshTimer?.Stop();
            if (!ShouldPoll) return;
            if (DateTimeOffset.UtcNow - _lastUserChangeUtc < TimeSpan.FromSeconds(1.5))
                return;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] System event refresh failed: {ex.Message}");
        }
    }

    private void ApplyLinkMode(bool linkEnabled, bool persistLocal)
    {
        var next = _settings.Clone();
        next.LinkMonitors = linkEnabled;
        if (persistLocal)
        {
            if (_hasExplicitSettings)
            {
                _linkOverride = new LinkOverrideState(linkEnabled, _baseSettingsLinkMonitors);
                SaveLinkOverride(_linkOverride);
            }
            else
            {
                SaveLocalState(next);
                ClearLinkOverride();
            }
        }
        ApplySettings(next, persistLocal: false);
    }

    private void ApplySettings(Settings next, bool persistLocal)
    {
        var linkChanged = _settings.LinkMonitors != next.LinkMonitors;
        var controlsChanged = !_settings.ControlsEqual(next);
        _settings = next.Clone();

        if (persistLocal)
            SaveLocalState(_settings);

        if (linkChanged || controlsChanged)
            SyncMonitorUi(forceRebuild: true);
        UpdatePreview();

        if (controlsChanged && HasEnabledFeatureWithoutValue())
            _ = RefreshAsync();
    }

    private bool HasEnabledFeatureWithoutValue()
    {
        foreach (var monitor in _monitors)
        {
            foreach (var feature in monitor.Features)
            {
                if (_settings.IsControlEnabled(monitor.Id, feature.Definition.Key, feature.Definition.DefaultEnabled) &&
                    !feature.HasValue)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private MonitorState[] GetBrightnessEnabledMonitors() =>
        GetBrightnessEnabledMonitors(_monitors, _settings);

    private static MonitorState[] GetBrightnessEnabledMonitors(IReadOnlyList<MonitorState> displays, Settings settings) =>
        displays
            .Where(m => m.Supported && settings.IsControlEnabled(m.Id, DisplayFeatureCatalog.BrightnessKey, true))
            .ToArray();

    private static MonitorState[] GetPreviewMonitors(IReadOnlyList<MonitorState> displays, Settings settings)
    {
        var enabled = GetBrightnessEnabledMonitors(displays, settings);
        if (settings.MaxPreviewDisplays > 0 && enabled.Length > settings.MaxPreviewDisplays)
            return enabled.Take(settings.MaxPreviewDisplays).ToArray();
        return enabled;
    }

    private static void SetMonitorBrightnessLocal(MonitorState monitor, byte percent)
    {
        monitor.Percent = percent;
        var brightnessFeature = monitor.GetFeature(DisplayFeatureCatalog.BrightnessKey);
        if (brightnessFeature is not null)
        {
            brightnessFeature.CurrentValue = brightnessFeature.FromPercent(percent);
            brightnessFeature.HasValue = true;
        }
    }

    private async void OnPoll(object? sender, object e)
    {
        try
        {
            if (!ShouldPoll)
            {
                _pollTimer?.Stop();
                return;
            }
            if (DateTimeOffset.UtcNow - _lastUserChangeUtc < TimeSpan.FromSeconds(1.5))
                return;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] Poll failed: {ex.Message}");
        }
    }

    private async void OnSettleTick(object? sender, object e)
    {
        try
        {
            _settleTimer?.Stop();
            if (_disposed) return;
            lock (_writeLock)
            {
                if (_pendingWrites.Count > 0 || _writerRunning) return;
            }
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] Settle refresh failed: {ex.Message}");
        }
    }

    private async Task RefreshAsync()
    {
        if (_disposed || _refreshing) return;
        _refreshing = true;
        var startGeneration = _changeGeneration;
        var settingsSnapshot = _settings.Clone();
        var probeCaps = settingsSnapshot.HasAnyEnabledExtraControl();
        bool ShouldRead(string monitorId, string featureKey)
        {
            var defaultEnabled = DisplayFeatureCatalog.ByKey.TryGetValue(featureKey, out var def) && def.DefaultEnabled;
            return settingsSnapshot.IsControlEnabled(monitorId, featureKey, defaultEnabled);
        }

        try
        {
            var states = await Task.Run(() => _service.ReadAll(ShouldRead, forceProbeCapabilities: false, probeCapabilities: probeCaps));
            if (_disposed || startGeneration != _changeGeneration) return;
            if (DateTimeOffset.UtcNow - _lastUserChangeUtc < TimeSpan.FromMilliseconds(500)) return;

            _hasReadOnce = true;
            _monitors.Clear();
            foreach (var state in states)
                _monitors.Add(state);

            SyncMonitorUi(forceRebuild: false);
            UpdatePreview();
            UpdateStatus();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] Refresh failed: {ex.Message}");
            if (_statusText is not null)
            {
                _statusText.Text = $"Could not read display controls: {ex.Message}";
                _statusText.Visibility = Visibility.Visible;
                UpdateFlyoutBodyBottomMargin();
                ScheduleFlyoutResize();
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    private IEnumerable<DisplayFeatureState> GetEnabledExtraFeatures(MonitorState monitor) =>
        monitor.Features.Where(f =>
            !string.Equals(f.Definition.Key, DisplayFeatureCatalog.BrightnessKey, StringComparison.OrdinalIgnoreCase) &&
            _settings.IsControlEnabled(monitor.Id, f.Definition.Key, f.Definition.DefaultEnabled));

    private string BuildRowStructureKey()
    {
        var items = string.Join("|", _monitors.Select(m =>
        {
            var showBrightness = !_settings.LinkMonitors && m.Supported &&
                                 _settings.IsControlEnabled(m.Id, DisplayFeatureCatalog.BrightnessKey, true);
            var extras = string.Join(",", GetEnabledExtraFeatures(m).Select(f =>
            {
                var optionSig = f.Definition.Kind == DisplayControlKind.Choice
                    ? $"{f.Options.Count}:{(f.HasValue && f.Options.All(o => o.Value != f.CurrentValue) ? f.CurrentValue.ToString() : "")}"
                    : $"{f.MinValue}-{f.MaxValue}";
                return $"{f.Definition.Key}:{optionSig}:{f.HasValue}";
            }));
            return $"{m.Id}:{m.Name}:{m.Supported}:{showBrightness}:[{extras}]";
        }));
        return $"{_settings.LinkMonitors}::{items}";
    }

    private void SyncMonitorUi(bool forceRebuild)
    {
        if (_monitorList is null) return;
        var nextKey = BuildRowStructureKey();
        var structureChanged = forceRebuild || !string.Equals(_rowStructureKey, nextKey, StringComparison.Ordinal);
        if (structureChanged)
        {
            _rowStructureKey = nextKey;
            RebuildMonitorRows();
        }
        else
        {
            UpdateMonitorRowsInPlace();
        }
        UpdateLinkButtonState();
        UpdateSharedPanel();
        UpdateStatus();
        UpdateFlyoutBodyBottomMargin();
        if (_isFlyoutOpen && structureChanged && Context?.IsBoardTile != true)
            PlayFlyoutContentFade();
        _measureDirty = true;
        ScheduleFlyoutResize(recheckAfterLayout: true);
    }

    private ToggleButton CreateLinkButton()
    {
        var icon = CreateSymbolIcon("\uE71B", 13);
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

        // Match WidBar SDK's FlyoutHostWindow settings button geometry (25x25 square) and default Fluent styling.
        var button = new ToggleButton
        {
            Width = 25,
            Height = 25,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 10, 43, 0),
            AllowFocusOnInteraction = false,
            Content = icon,
        };
        // Keep a static label; ToggleButton already announces its checked state via UIA TogglePattern.
        const string label = "Link displays";
        ToolTipService.SetToolTip(button, label);
        AutomationProperties.SetName(button, label);

        button.Click += (_, _) =>
        {
            if (_updatingControls || _disposed) return;
            ApplyLinkMode(button.IsChecked == true, persistLocal: true);
        };

        return button;
    }

    private void UpdateLinkButtonState()
    {
        if (_linkButton is null) return;
        _updatingControls = true;
        try
        {
            _linkButton.IsChecked = _settings.LinkMonitors;
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private void RebuildMonitorRows()
    {
        if (_monitorList is null) return;
        _updatingControls = true;
        try
        {
            _rows.Clear();
            _monitorList.Children.Clear();

            if (_monitors.Count == 0)
            {
                _monitorList.Visibility = Visibility.Visible;
                var empty = CreateThemedTextBlock("BodyTextBlockStyle", "TextFillColorSecondaryBrush");
                empty.Text = _hasReadOnce ? "No displays detected." : "Looking for displays…";
                _monitorList.Children.Add(empty);
                return;
            }

            var renderedCount = 0;
            var hasSharedBrightness = _settings.LinkMonitors && GetBrightnessEnabledMonitors().Length > 0;

            foreach (var monitor in _monitors)
            {
                var brightnessEnabled = monitor.Supported &&
                                        _settings.IsControlEnabled(monitor.Id, DisplayFeatureCatalog.BrightnessKey, true);
                var showBrightness = !_settings.LinkMonitors && brightnessEnabled;
                var extraFeatures = GetEnabledExtraFeatures(monitor).ToArray();
                var showUnsupported = !_settings.LinkMonitors && !monitor.Supported && extraFeatures.Length == 0;

                if (!showBrightness && extraFeatures.Length == 0 && !showUnsupported)
                    continue;

                renderedCount++;
                // Slider already carries built-in top/bottom padding around its 4px track.
                var row = new StackPanel { Spacing = 0 };
                var heading = new Grid();
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var name = CreateThemedTextBlock("BodyStrongTextBlockStyle");
                name.Text = monitor.Name;
                name.TextWrapping = TextWrapping.NoWrap;
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.VerticalAlignment = VerticalAlignment.Center;
                name.IsTextTrimmedChanged += (tb, _) =>
                    ToolTipService.SetToolTip(tb, tb.IsTextTrimmed ? tb.Text : null);
                heading.Children.Add(name);

                TextBlock? value = null;
                if (showBrightness || showUnsupported)
                {
                    value = showBrightness
                        ? CreateThemedTextBlock("BodyTextBlockStyle", "TextFillColorPrimaryBrush")
                        : CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
                    value.Text = FormatMonitorValue(monitor);
                    value.TextWrapping = TextWrapping.NoWrap;
                    value.VerticalAlignment = VerticalAlignment.Center;
                    Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
                    if (!showBrightness)
                    {
                        value.Margin = new Thickness(8, 0, 0, 0);
                        Grid.SetColumn(value, 1);
                        heading.Children.Add(value);
                    }
                }

                row.Children.Add(heading);

                Slider? slider = null;
                var endsWithSlider = false;
                if (showBrightness)
                {
                    slider = new NoWheelSlider
                    {
                        Minimum = 0,
                        Maximum = 100,
                        Value = monitor.Percent,
                        StepFrequency = 1,
                        SmallChange = 1,
                        LargeChange = 5,
                    };
                    AutomationProperties.SetName(slider, $"{monitor.Name} brightness");
                    var capturedMonitor = monitor;
                    slider.ValueChanged += (_, args) => OnIndividualSliderChanged(capturedMonitor, args.NewValue);
                    row.Children.Add(CreateSliderRow(slider, value!));
                    endsWithSlider = true;
                }

                var elements = new MonitorRowElements
                {
                    NameText = name,
                    ValueText = value,
                    Slider = slider,
                };

                foreach (var feature in extraFeatures)
                {
                    var control = CreateExtraFeatureControl(monitor, feature, out var extraElements);
                    if (control is FrameworkElement fe &&
                        endsWithSlider &&
                        feature.Definition.Kind == DisplayControlKind.Slider &&
                        string.Equals(feature.Definition.Key, DisplayFeatureCatalog.VolumeKey, StringComparison.OrdinalIgnoreCase))
                    {
                        fe.Margin = new Thickness(0, -4, 0, 0);
                    }
                    row.Children.Add(control);
                    elements.ExtraControls[feature.Definition.Key] = extraElements;
                    endsWithSlider = feature.Definition.Kind == DisplayControlKind.Slider;
                }

                _rows[monitor.Id] = elements;
                _monitorList.Children.Add(CreateDisplayCard(row, endsWithSlider));
            }

            if (renderedCount == 0 && !hasSharedBrightness)
            {
                _monitorList.Visibility = Visibility.Visible;
                var empty = CreateThemedTextBlock("BodyTextBlockStyle", "TextFillColorSecondaryBrush");
                empty.Text = "All display controls are turned off in settings.";
                empty.TextWrapping = TextWrapping.Wrap;
                _monitorList.Children.Add(empty);
            }
            else
            {
                _monitorList.Visibility = renderedCount == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private UIElement CreateExtraFeatureControl(
        MonitorState monitor,
        DisplayFeatureState feature,
        out ExtraControlElements elements)
    {
        var def = feature.Definition;

        if (def.Kind == DisplayControlKind.Slider)
        {
            var hideLabel = string.Equals(def.Key, DisplayFeatureCatalog.VolumeKey, StringComparison.OrdinalIgnoreCase);

            var valueText = CreateThemedTextBlock("BodyTextBlockStyle", "TextFillColorPrimaryBrush");
            valueText.Text = feature.FormatDisplayValue();
            valueText.TextWrapping = TextWrapping.NoWrap;
            valueText.VerticalAlignment = VerticalAlignment.Center;
            Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);

            var min = feature.MinValue;
            var max = feature.MaxValue > feature.MinValue ? feature.MaxValue : feature.MinValue + 100;
            var slider = new NoWheelSlider
            {
                Minimum = min,
                Maximum = max,
                Value = feature.HasValue ? Math.Clamp(feature.CurrentValue, min, max) : min,
                StepFrequency = 1,
                SmallChange = 1,
                LargeChange = Math.Max(1, Math.Round((max - min) / 20.0)),
                IsEnabled = feature.HasValue,
            };
            AutomationProperties.SetName(slider, $"{monitor.Name} {def.Label}");
            var capturedMonitor = monitor;
            var capturedFeature = feature;
            slider.ValueChanged += (_, args) => OnFeatureSliderChanged(capturedMonitor, capturedFeature, args.NewValue);

            var glyph = GetFeatureGlyph(feature);
            var sliderRow = CreateSliderRow(slider, valueText, glyph, out var icon);
            ApplyFeatureIconAlignment(icon, glyph);
            elements = new ExtraControlElements { Icon = icon, ValueText = valueText, Slider = slider };
            if (hideLabel)
                return sliderRow;

            var label = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
            label.Text = def.Label;
            label.TextWrapping = TextWrapping.NoWrap;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(0, 4, 0, 0);

            return new StackPanel { Spacing = 0, Children = { label, sliderRow } };
        }

        if (def.Kind == DisplayControlKind.Toggle)
        {
            var icon = CreateSymbolIcon(def.Glyph, 14, "TextFillColorSecondaryBrush");
            icon.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

            var label = CreateThemedTextBlock("BodyTextBlockStyle");
            label.Text = def.Label;
            label.TextWrapping = TextWrapping.NoWrap;
            label.VerticalAlignment = VerticalAlignment.Center;

            var toggle = new ToggleSwitch
            {
                OnContent = string.Empty,
                OffContent = string.Empty,
                MinWidth = 0,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                AllowFocusOnInteraction = false,
                IsEnabled = feature.HasValue,
                IsOn = feature.HasValue && feature.CurrentValue == def.ToggleOnValue,
            };
            AutomationProperties.SetName(toggle, $"{monitor.Name} {def.Label}");
            var capturedMonitor = monitor;
            var capturedFeature = feature;
            toggle.Toggled += (_, _) => OnFeatureToggleChanged(capturedMonitor, capturedFeature, toggle.IsOn);

            var row = new Grid { ColumnSpacing = 8, MinHeight = 32, Margin = new Thickness(0, 2, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(icon);
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            Grid.SetColumn(toggle, 2);
            row.Children.Add(toggle);

            elements = new ExtraControlElements { Toggle = toggle };
            return row;
        }

        // Choice (ComboBox)
        {
            var icon = CreateSymbolIcon(def.Glyph, 14, "TextFillColorSecondaryBrush");
            icon.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

            var label = CreateThemedTextBlock("BodyTextBlockStyle");
            label.Text = def.Label;
            label.TextWrapping = TextWrapping.NoWrap;
            label.VerticalAlignment = VerticalAlignment.Center;

            var combo = new NoWheelComboBox
            {
                MinWidth = 136,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = feature.HasValue,
            };
            AutomationProperties.SetName(combo, $"{monitor.Name} {def.Label}");

            var options = feature.Options.ToList();
            if (feature.HasValue && options.All(o => o.Value != feature.CurrentValue))
                options.Add(new DisplayFeatureOption(feature.CurrentValue, def.FormatValueLabel(feature.CurrentValue)));

            ComboBoxItem? selectedItem = null;
            foreach (var opt in options)
            {
                var item = new ComboBoxItem { Content = opt.Label, Tag = opt.Value };
                combo.Items.Add(item);
                if (feature.HasValue && opt.Value == feature.CurrentValue)
                    selectedItem = item;
            }
            combo.SelectedItem = selectedItem;

            var capturedMonitor = monitor;
            var capturedFeature = feature;
            var extraRef = new ExtraControlElements
            {
                Combo = combo,
                LastConfirmedValue = feature.HasValue ? feature.CurrentValue : null,
            };
            combo.SelectionChanged += (_, _) =>
            {
                if (_updatingControls || _disposed) return;
                if (combo.SelectedItem is ComboBoxItem item && item.Tag is uint val)
                {
                    if (RequiresConfirmation(capturedFeature.Definition, val) &&
                        extraRef.LastConfirmedValue != val)
                    {
                        var previous = extraRef.LastConfirmedValue;
                        _ = ConfirmAndApplyFeatureChoiceAsync(capturedMonitor, capturedFeature, extraRef, previous, val, item.Content?.ToString() ?? capturedFeature.Definition.FormatValueLabel(val));
                        return;
                    }

                    extraRef.LastConfirmedValue = val;
                    OnFeatureChoiceChanged(capturedMonitor, capturedFeature, val);
                }
            };

            var row = new Grid { ColumnSpacing = 8, MinHeight = 36, Margin = new Thickness(0, 2, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(icon);
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            Grid.SetColumn(combo, 2);
            row.Children.Add(combo);

            elements = extraRef;
            return row;
        }
    }

    private void UpdateMonitorRowsInPlace()
    {
        _updatingControls = true;
        try
        {
            foreach (var monitor in _monitors)
            {
                if (!_rows.TryGetValue(monitor.Id, out var row)) continue;
                row.NameText.Text = monitor.Name;
                if (row.ValueText is not null)
                    row.ValueText.Text = FormatMonitorValue(monitor);
                if (row.Slider is not null && Math.Abs(row.Slider.Value - monitor.Percent) >= 0.5)
                    row.Slider.Value = monitor.Percent;

                foreach (var (key, extra) in row.ExtraControls)
                {
                    var feature = monitor.GetFeature(key);
                    if (feature is null) continue;

                    if (extra.Icon is not null)
                    {
                        var glyph = GetFeatureGlyph(feature);
                        extra.Icon.Glyph = glyph;
                        ApplyFeatureIconAlignment(extra.Icon, glyph);
                    }
                    if (extra.ValueText is not null)
                        extra.ValueText.Text = feature.FormatDisplayValue();
                    if (extra.Slider is not null)
                    {
                        extra.Slider.IsEnabled = feature.HasValue;
                        if (feature.HasValue && Math.Abs(extra.Slider.Value - feature.CurrentValue) >= 0.5)
                            extra.Slider.Value = Math.Clamp(feature.CurrentValue, extra.Slider.Minimum, extra.Slider.Maximum);
                    }
                    if (extra.Toggle is not null)
                    {
                        extra.Toggle.IsEnabled = feature.HasValue;
                        if (feature.HasValue)
                            extra.Toggle.IsOn = feature.CurrentValue == feature.Definition.ToggleOnValue;
                    }
                    if (extra.Combo is not null)
                    {
                        extra.Combo.IsEnabled = feature.HasValue;
                        if (feature.HasValue)
                        {
                            extra.LastConfirmedValue = feature.CurrentValue;
                            foreach (var obj in extra.Combo.Items)
                            {
                                if (obj is ComboBoxItem item && item.Tag is uint val && val == feature.CurrentValue)
                                {
                                    if (!ReferenceEquals(extra.Combo.SelectedItem, item))
                                        extra.Combo.SelectedItem = item;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private void UpdateSharedPanel()
    {
        if (_sharedPanel is null || _sharedSlider is null || _sharedValueText is null || _sharedHintText is null)
            return;

        var supported = GetBrightnessEnabledMonitors();
        if (!_settings.LinkMonitors || supported.Length == 0)
        {
            _sharedPanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (_sharedPanel.Children.Count > 0 && _sharedPanel.Children[0] is Border sharedCard)
            sharedCard.Visibility = Visibility.Visible;
        _sharedPanel.Visibility = Visibility.Visible;
        var allSame = supported.All(m => m.Percent == supported[0].Percent);
        var displayPercent = GetLinkedDisplayPercent(supported);

        _updatingControls = true;
        try
        {
            if (Math.Abs(_sharedSlider.Value - displayPercent) >= 0.5)
                _sharedSlider.Value = displayPercent;
            _sharedValueText.Text = allSame ? $"{displayPercent}%" : "Mixed";
            _sharedHintText.Text = "Current levels are unchanged. Move the slider to sync all displays.";
            _sharedHintText.Visibility = allSame ? Visibility.Collapsed : Visibility.Visible;
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private void OnIndividualSliderChanged(MonitorState monitor, double newValue)
    {
        if (_updatingControls || _disposed) return;
        var requested = (byte)Math.Clamp((int)Math.Round(newValue), 0, 100);
        SetMonitorBrightnessLocal(monitor, requested);
        if (_rows.TryGetValue(monitor.Id, out var row) && row.ValueText is not null)
            row.ValueText.Text = FormatMonitorValue(monitor);

        UpdatePreview();
        QueueBrightnessWrites([monitor.Id], requested);
    }

    private void OnFeatureSliderChanged(MonitorState monitor, DisplayFeatureState feature, double newValue)
    {
        if (_updatingControls || _disposed) return;
        var min = feature.MinValue;
        var max = feature.MaxValue > feature.MinValue ? feature.MaxValue : feature.MinValue + 100;
        var requested = (uint)Math.Clamp((int)Math.Round(newValue), (int)min, (int)max);
        feature.CurrentValue = requested;
        feature.HasValue = true;
        if (_rows.TryGetValue(monitor.Id, out var row) &&
            row.ExtraControls.TryGetValue(feature.Definition.Key, out var extra))
        {
            if (extra.ValueText is not null)
                extra.ValueText.Text = feature.FormatDisplayValue();
            if (extra.Icon is not null)
            {
                var glyph = GetFeatureGlyph(feature);
                extra.Icon.Glyph = glyph;
                ApplyFeatureIconAlignment(extra.Icon, glyph);
            }
        }

        QueueFeatureWrite(monitor.Id, feature.Definition.Key, requested);
    }

    private void OnFeatureToggleChanged(MonitorState monitor, DisplayFeatureState feature, bool isOn)
    {
        if (_updatingControls || _disposed) return;
        var requested = isOn ? feature.Definition.ToggleOnValue : feature.Definition.ToggleOffValue;
        feature.CurrentValue = requested;
        feature.HasValue = true;
        QueueFeatureWrite(monitor.Id, feature.Definition.Key, requested);
    }

    private static bool RequiresConfirmation(DisplayFeatureDefinition definition, uint value) =>
        string.Equals(definition.Key, DisplayFeatureCatalog.InputSource.Key, StringComparison.OrdinalIgnoreCase) ||
        (string.Equals(definition.Key, DisplayFeatureCatalog.PowerMode.Key, StringComparison.OrdinalIgnoreCase) && value != 0x01);

    private void SetComboSelectedValue(ComboBox combo, uint? value)
    {
        _updatingControls = true;
        try
        {
            ComboBoxItem? match = null;
            if (value is not null)
            {
                foreach (var obj in combo.Items)
                {
                    if (obj is ComboBoxItem item && item.Tag is uint itemVal && itemVal == value.Value)
                    {
                        match = item;
                        break;
                    }
                }
            }
            combo.SelectedItem = match;
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private async Task ConfirmAndApplyFeatureChoiceAsync(
        MonitorState monitor,
        DisplayFeatureState feature,
        ExtraControlElements extra,
        uint? previousValue,
        uint requestedValue,
        string valueLabel)
    {
        var combo = extra.Combo;
        if (combo is null) return;

        // Revert immediately until the user confirms.
        SetComboSelectedValue(combo, previousValue);

        if (_confirmDialogOpen || _disposed || combo.XamlRoot is null)
            return;

        _confirmDialogOpen = true;
        try
        {
            var isInput = string.Equals(feature.Definition.Key, DisplayFeatureCatalog.InputSource.Key, StringComparison.OrdinalIgnoreCase);
            var title = isInput
                ? $"Switch {monitor.Name} input?"
                : $"Change {monitor.Name} power mode?";
            var content = isInput
                ? $"Switch this display to {valueLabel}? You may temporarily lose your picture if nothing is connected to that input."
                : $"Set this display to {valueLabel}? Your screen may turn off until you wake it with the monitor controls.";

            var dialog = new ContentDialog
            {
                XamlRoot = combo.XamlRoot,
                Title = title,
                Content = content,
                PrimaryButtonText = isInput ? "Switch" : "Change",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };

            using var modal = Context?.IsBoardTile == true ? null : WidgetFlyout.EnterModalScope();
            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary || _disposed)
                return;

            extra.LastConfirmedValue = requestedValue;
            SetComboSelectedValue(combo, requestedValue);
            OnFeatureChoiceChanged(monitor, feature, requestedValue);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] Confirmation dialog failed: {ex.Message}");
            SetComboSelectedValue(combo, previousValue);
        }
        finally
        {
            _confirmDialogOpen = false;
        }
    }

    private void OnFeatureChoiceChanged(MonitorState monitor, DisplayFeatureState feature, uint value)
    {
        if (_updatingControls || _disposed) return;
        feature.CurrentValue = value;
        feature.HasValue = true;
        QueueFeatureWrite(monitor.Id, feature.Definition.Key, value);
    }

    private void OnSharedSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingControls || _disposed) return;
        var supported = GetBrightnessEnabledMonitors();
        if (supported.Length == 0) return;

        var requested = (byte)Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        foreach (var target in supported)
            SetMonitorBrightnessLocal(target, requested);

        if (_sharedValueText is not null) _sharedValueText.Text = $"{requested}%";
        if (_sharedHintText is not null && _sharedHintText.Visibility != Visibility.Collapsed)
        {
            _sharedHintText.Visibility = Visibility.Collapsed;
            UpdateFlyoutBodyBottomMargin();
            ScheduleFlyoutResize();
        }

        UpdatePreview();
        QueueBrightnessWrites(supported.Select(m => m.Id), requested);
    }

    private void QueueBrightnessWrites(IEnumerable<string> monitorIds, byte percent)
    {
        _lastUserChangeUtc = DateTimeOffset.UtcNow;
        _changeGeneration++;
        _settleTimer?.Stop();
        _settleTimer?.Start();

        bool startWorker = false;
        lock (_writeLock)
        {
            foreach (var id in monitorIds)
                _pendingWrites[new WriteTarget(id, DisplayFeatureCatalog.BrightnessKey)] = percent;

            if (!_writerRunning)
            {
                _writerRunning = true;
                startWorker = true;
            }
        }

        if (startWorker)
            _ = ProcessWriteQueueAsync();
    }

    private void QueueFeatureWrite(string monitorId, string featureKey, uint value)
    {
        _lastUserChangeUtc = DateTimeOffset.UtcNow;
        _changeGeneration++;
        _settleTimer?.Stop();
        _settleTimer?.Start();

        bool startWorker = false;
        lock (_writeLock)
        {
            _pendingWrites[new WriteTarget(monitorId, featureKey)] = value;
            if (!_writerRunning)
            {
                _writerRunning = true;
                startWorker = true;
            }
        }

        if (startWorker)
            _ = ProcessWriteQueueAsync();
    }

    private async Task ProcessWriteQueueAsync()
    {
        while (!_disposed)
        {
            Dictionary<WriteTarget, uint> batch;
            lock (_writeLock)
            {
                if (_pendingWrites.Count == 0)
                {
                    _writerRunning = false;
                    return;
                }
                batch = new Dictionary<WriteTarget, uint>(_pendingWrites);
                _pendingWrites.Clear();
            }

            IReadOnlyList<(string Label, bool Success)> results;
            try
            {
                var targets = batch.Select(kvp => (kvp.Key.MonitorId, kvp.Key.FeatureKey, kvp.Value)).ToArray();
                results = await Task.Run(() => _service.SetFeatures(targets));
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[DisplayControl] Write failed: {ex.Message}");
                results = batch.Keys.Select(k => (k.FeatureKey, false)).ToArray();
            }

            if (_disposed) return;

            var failed = results.Where(r => !r.Success).Select(r => r.Label).ToArray();
            if (failed.Length > 0)
            {
                _dispatcher?.TryEnqueue(() =>
                {
                    if (_statusText is not null)
                    {
                        _writeErrorText = $"Could not update: {string.Join(", ", failed)}.";
                        _writeErrorUntilUtc = DateTimeOffset.UtcNow.AddSeconds(5);
                        _statusText.Text = _writeErrorText;
                        _statusText.Visibility = Visibility.Visible;
                        UpdateFlyoutBodyBottomMargin();
                        ScheduleFlyoutResize();
                    }
                });
            }
            else if (_writeErrorText is not null)
            {
                _writeErrorText = null;
                _writeErrorUntilUtc = DateTimeOffset.MinValue;
            }

            bool hasMore;
            lock (_writeLock)
            {
                hasMore = _pendingWrites.Count > 0;
            }
            if (hasMore)
                await Task.Delay(35);
        }
    }

    private static string FormatMonitorValue(MonitorState monitor) =>
        monitor.Supported ? $"{monitor.Percent}%" : "Unsupported";

    private void UpdateStatus()
    {
        if (_statusText is null) return;
        if (_writeErrorText is not null && DateTimeOffset.UtcNow < _writeErrorUntilUtc)
        {
            _statusText.Text = _writeErrorText;
            _statusText.Visibility = Visibility.Visible;
            UpdateFlyoutBodyBottomMargin();
            ScheduleFlyoutResize();
            return;
        }
        _writeErrorText = null;
        var unsupported = _monitors.Where(m => !m.Supported && m.Features.Count == 0).Select(m => m.Name).ToArray();
        if (unsupported.Length == 0)
        {
            _statusText.Text = string.Empty;
            _statusText.Visibility = Visibility.Collapsed;
        }
        else
        {
            _statusText.Text = $"Brightness control is unavailable for: {string.Join(", ", unsupported)}.";
            _statusText.Visibility = Visibility.Visible;
        }
        UpdateFlyoutBodyBottomMargin();
        ScheduleFlyoutResize();
    }

    private int ComputePreviewWidth() => ComputePreviewWidth(_monitors, _settings);

    private static int ComputePreviewWidth(IReadOnlyList<MonitorState> displays, Settings settings)
    {
        var supported = GetBrightnessEnabledMonitors(displays, settings);
        if (supported.Length <= 0) return displays.Count == 0 ? 124 : 156;

        var iconExtra = settings.ShowTaskbarIcons ? 0 : 21;
        var percentExtra = settings.ShowPercentSign ? 0 : 12;

        if (settings.LinkMonitors)
        {
            var allSame = supported.All(m => m.Percent == supported[0].Percent);
            var baseWidth = allSame ? 82 - percentExtra : 96;
            return Math.Clamp(baseWidth - iconExtra, 48, 260);
        }

        var visible = GetPreviewMonitors(displays, settings);
        var leadingIconWidth = settings.ShowTaskbarIcons ? 21 : 0;
        var valueWidth = settings.ShowPercentSign ? 41 : 29;
        const int separatorWidth = 16;
        // Initial catalog width is 260px (fits up to 4 displays with icons and %); allow expansion up to 420px for 5+ displays.
        return Math.Clamp(
            20 + leadingIconWidth + visible.Length * valueWidth + (visible.Length - 1) * separatorWidth,
            48,
            420);
    }

    private static byte GetLinkedDisplayPercent(MonitorState[] supported) =>
        supported.All(m => m.Percent == supported[0].Percent)
            ? supported[0].Percent
            : (byte)Math.Clamp((int)Math.Round(supported.Average(m => m.Percent)), 0, 100);

    private static string FormatPreviewPercent(byte percent, Settings settings) =>
        settings.ShowPercentSign ? $"{percent}%" : $"{percent}";

    private static string FormatLinkedStatus(MonitorState[] supported, Settings settings) =>
        supported.All(m => m.Percent == supported[0].Percent)
            ? FormatPreviewPercent(supported[0].Percent, settings)
            : "Mixed";

    private static int GetWheelBrightnessChange(int delta)
    {
        if (delta == 0) return 0;
        var steps = Math.Max(1, Math.Abs(delta) / 120);
        return Math.Sign(delta) * steps * 2;
    }

    private static string GetFeatureGlyph(DisplayFeatureState feature)
    {
        if (!string.Equals(feature.Definition.Key, DisplayFeatureCatalog.VolumeKey, StringComparison.OrdinalIgnoreCase))
            return feature.Definition.Glyph;
        if (!feature.HasValue || feature.MaxValue <= feature.MinValue)
            return feature.Definition.Glyph;

        return feature.ToPercent() switch
        {
            0 => "\uE74F",
            <= 33 => "\uE993",
            <= 66 => "\uE994",
            _ => "\uE995",
        };
    }

    private static void ApplyFeatureIconAlignment(FontIcon icon, string glyph)
    {
        // Segoe Fluent Icons volume glyphs (\uE992-\uE995, \uE74F) are left-anchored inside a 16px em-box.
        // Translate them optically so each icon centers directly under the 16px sun glyph without moving the slider track.
        var offsetX = glyph switch
        {
            "\uE992" => 4.5,
            "\uE993" => 3.0,
            "\uE994" => 1.5,
            "\uE74F" => 0.5,
            _ => 0.0,
        };
        if (offsetX == 0.0)
        {
            icon.RenderTransform = null;
        }
        else if (icon.RenderTransform is TranslateTransform transform)
        {
            transform.X = offsetX;
        }
        else
        {
            icon.RenderTransform = new TranslateTransform { X = offsetX };
        }
    }

    private static Border CreateDisplayCard(UIElement content, bool endsWithSlider)
    {
        var bottomPadding = endsWithSlider ? 6 : 12;
        var card = (Border)XamlReader.Load(
            "<Border xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
            "Background=\"{ThemeResource CardBackgroundFillColorDefaultBrush}\" " +
            "BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\" " +
            $"BorderThickness=\"1\" CornerRadius=\"6\" Padding=\"14,10,14,{bottomPadding}\" />");
        card.Child = content;
        return card;
    }

    private static UIElement CreateSliderRow(Slider slider, TextBlock valueText, string glyph = "\uE706") =>
        CreateSliderRow(slider, valueText, glyph, out _);

    private static UIElement CreateSliderRow(Slider slider, TextBlock valueText, string glyph, out FontIcon icon)
    {
        icon = CreateSymbolIcon(glyph, 16, "TextFillColorSecondaryBrush");
        icon.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

        slider.VerticalAlignment = VerticalAlignment.Center;
        valueText.VerticalAlignment = VerticalAlignment.Center;
        valueText.MinWidth = 40;
        valueText.TextAlignment = TextAlignment.Right;

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(icon);
        Grid.SetColumn(slider, 1);
        grid.Children.Add(slider);
        Grid.SetColumn(valueText, 2);
        grid.Children.Add(valueText);
        return grid;
    }

    private static FontIcon CreatePreviewIcon(string glyph)
    {
        var icon = CreateSymbolIcon(glyph, 15, "TextFillColorPrimaryBrush");
        icon.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return icon;
    }

    private static TextBlock CreatePreviewValueText(string text)
    {
        var valueText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorPrimaryBrush");
        valueText.Text = text;
        valueText.FontSize = 13;
        valueText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        valueText.TextWrapping = TextWrapping.NoWrap;
        valueText.TextTrimming = TextTrimming.CharacterEllipsis;
        valueText.VerticalAlignment = VerticalAlignment.Center;
        valueText.LineHeight = 16;
        return valueText;
    }

    private static TextBlock CreatePreviewDotSeparator()
    {
        var dot = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
        dot.Text = "·";
        dot.FontSize = 13;
        dot.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        dot.TextWrapping = TextWrapping.NoWrap;
        dot.VerticalAlignment = VerticalAlignment.Center;
        dot.LineHeight = 16;
        AutomationProperties.SetAccessibilityView(dot, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return dot;
    }

    private void SyncPreviewItems()
    {
        if (_previewItemsPanel is null) return;
        SyncPreviewItemsCore(
            _previewItemsPanel,
            _monitors,
            _settings,
            ref _previewStructureKey,
            _previewValueTexts,
            ref _linkedPreviewValueText);
    }

    private static void SyncPreviewItemsCore(
        StackPanel panel,
        IReadOnlyList<MonitorState> displays,
        Settings settings,
        ref string structureKey,
        Dictionary<string, TextBlock> valueTexts,
        ref TextBlock? linkedValueText)
    {
        var supported = GetBrightnessEnabledMonitors(displays, settings);
        var visible = GetPreviewMonitors(displays, settings);
        var nextKey = supported.Length == 0
            ? $"empty:{displays.Count == 0}:{displays.Any(m => m.Supported)}:{settings.ShowTaskbarIcons}"
            : settings.LinkMonitors
                ? $"linked:{settings.ShowTaskbarIcons}"
                : $"{settings.ShowTaskbarIcons}:{string.Join("|", visible.Select(m => m.Id))}";

        if (!string.Equals(structureKey, nextKey, StringComparison.Ordinal))
        {
            structureKey = nextKey;
            valueTexts.Clear();
            linkedValueText = null;
            panel.Children.Clear();

            if (settings.ShowTaskbarIcons)
                panel.Children.Add(CreatePreviewIcon("\uE706"));

            if (supported.Length == 0)
            {
                var label = displays.Count == 0 ? "Brightness" : "Hidden";
                if (displays.Any(m => m.Supported))
                    label = "Off";
                else if (displays.Count > 0)
                    label = "Unavailable";
                panel.Children.Add(CreatePreviewValueText(label));
                return;
            }

            if (settings.LinkMonitors)
            {
                var valueText = CreatePreviewValueText(FormatLinkedStatus(supported, settings));
                linkedValueText = valueText;
                panel.Children.Add(valueText);
                return;
            }

            for (var i = 0; i < visible.Length; i++)
            {
                if (i > 0)
                    panel.Children.Add(CreatePreviewDotSeparator());

                var monitor = visible[i];
                var valueText = CreatePreviewValueText(FormatPreviewPercent(monitor.Percent, settings));
                valueTexts[monitor.Id] = valueText;
                panel.Children.Add(valueText);
            }
            return;
        }

        if (settings.LinkMonitors)
        {
            if (linkedValueText is not null)
                linkedValueText.Text = FormatLinkedStatus(supported, settings);
            return;
        }

        foreach (var monitor in visible)
        {
            if (valueTexts.TryGetValue(monitor.Id, out var valueText))
                valueText.Text = FormatPreviewPercent(monitor.Percent, settings);
        }
    }

    private void UpdatePreview()
    {
        _settingsPreviewUpdater?.Invoke();
        if (Context is { IsPreviewVisible: false })
            return;

        SyncPreviewItems();
        UpdatePreviewToolTip();

        var desiredWidth = ComputePreviewWidth();
        if (desiredWidth != _lastPreviewWidth)
        {
            _lastPreviewWidth = desiredWidth;
            Context?.RequestPreviewRefresh();
        }
    }

    private void UpdatePreviewToolTip()
    {
        if (_previewRoot is null) return;
        if (_monitors.Count == 0)
        {
            ToolTipService.SetToolTip(_previewRoot, "Display Control");
            return;
        }
        var lines = _monitors.Select(m =>
        {
            if (!m.Supported) return $"{m.Name}: Unsupported";
            return _settings.IsControlEnabled(m.Id, DisplayFeatureCatalog.BrightnessKey, true)
                ? $"{m.Name}: {m.Percent}%"
                : $"{m.Name}: Hidden";
        }).ToList();
        if (GetBrightnessEnabledMonitors().Length > 0)
            lines.Add("Scroll to adjust brightness");
        ToolTipService.SetToolTip(_previewRoot, string.Join("\n", lines));
    }

    private string? SharedStateDirectory =>
        Context is null
            ? null
            : string.IsNullOrWhiteSpace(Context.SharedDataDirectory)
                ? Context.DataDirectory
                : Context.SharedDataDirectory;

    private string? LocalStatePath =>
        SharedStateDirectory is null ? null : Path.Combine(SharedStateDirectory, "state.json");

    private string? LegacyLocalStatePath =>
        Context is null ? null : Path.Combine(Context.DataDirectory, "state.json");

    private string? LinkStatePath =>
        SharedStateDirectory is null ? null : Path.Combine(SharedStateDirectory, "link-state.json");

    private Settings LoadLocalState()
    {
        try
        {
            var path = LocalStatePath;
            if (path is not null && File.Exists(path))
                return Settings.FromJson(File.ReadAllText(path));

            var legacyPath = LegacyLocalStatePath;
            if (legacyPath is not null && !string.Equals(legacyPath, path, StringComparison.OrdinalIgnoreCase) && File.Exists(legacyPath))
                return Settings.FromJson(File.ReadAllText(legacyPath));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] Failed to load local state: {ex.Message}");
        }
        return new Settings();
    }

    private void SaveLocalState(Settings settings)
    {
        try
        {
            var path = LocalStatePath;
            if (path is not null)
                File.WriteAllText(path, settings.ToJson());
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] Failed to save local state: {ex.Message}");
        }
    }

    private LinkOverrideState? LoadLinkOverride()
    {
        try
        {
            var path = LinkStatePath;
            if (path is not null && File.Exists(path))
                return JsonSerializer.Deserialize<LinkOverrideState>(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] Failed to load link override: {ex.Message}");
        }
        return null;
    }

    private void SaveLinkOverride(LinkOverrideState state)
    {
        try
        {
            var path = LinkStatePath;
            if (path is not null)
                File.WriteAllText(path, JsonSerializer.Serialize(state));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] Failed to save link override: {ex.Message}");
        }
    }

    private void ClearLinkOverride()
    {
        _linkOverride = null;
        try
        {
            var path = LinkStatePath;
            if (path is not null && File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] Failed to clear link override: {ex.Message}");
        }
    }

    private int ComputeInitialFlyoutHeight()
    {
        // WidBar SDK's FlyoutHostWindow.SetTargetBounds clamps height to at least 240 px
        // without adjusting Y upward, which pushes shorter flyouts down over the taskbar.
        // Request at least 240 DIPs (>= 240 px at any >= 100% scale) so WidBar preserves the
        // anchored bottom edge; dynamic sizing shrinks the window upward to fit content.
        const int minHeight = 240;
        const int maxHeight = 720;

        if (!_hasReadOnce)
            return 240;

        if (_monitors.Count == 0)
            return minHeight;

        var hasSharedBrightness = _settings.LinkMonitors && GetBrightnessEnabledMonitors().Length > 0;
        var total = 45.0;

        if (hasSharedBrightness)
        {
            var supported = GetBrightnessEnabledMonitors();
            var allSame = supported.All(m => m.Percent == supported[0].Percent);
            total += 68 + (allSame ? 0 : 34);
        }

        var rowHeights = new List<double>();
        foreach (var monitor in _monitors)
        {
            var brightnessEnabled = monitor.Supported &&
                                    _settings.IsControlEnabled(monitor.Id, DisplayFeatureCatalog.BrightnessKey, true);
            var showBrightness = !_settings.LinkMonitors && brightnessEnabled;
            var extraFeatures = GetEnabledExtraFeatures(monitor).ToArray();
            var showUnsupported = !_settings.LinkMonitors && !monitor.Supported && extraFeatures.Length == 0;

            if (!showBrightness && extraFeatures.Length == 0 && !showUnsupported)
                continue;

            var rowHeight = 38.0; // card top/bottom padding + display heading
            var endsWithSlider = false;
            if (showBrightness)
            {
                rowHeight += 32.0;
                endsWithSlider = true;
            }
            else if (showUnsupported)
            {
                endsWithSlider = false;
            }

            foreach (var feature in extraFeatures)
            {
                rowHeight += feature.Definition.Kind switch
                {
                    DisplayControlKind.Slider when string.Equals(feature.Definition.Key, DisplayFeatureCatalog.VolumeKey, StringComparison.OrdinalIgnoreCase) => endsWithSlider ? 28.0 : 32.0,
                    DisplayControlKind.Slider => 52.0,
                    DisplayControlKind.Toggle => 34.0,
                    DisplayControlKind.Choice => 38.0,
                    _ => 36.0,
                };
                endsWithSlider = feature.Definition.Kind == DisplayControlKind.Slider;
            }

            if (!endsWithSlider)
                rowHeight += 6.0;

            rowHeights.Add(rowHeight);
        }

        if (rowHeights.Count > 0)
        {
            if (hasSharedBrightness)
                total += 10;
            total += rowHeights.Sum() + (rowHeights.Count - 1) * 10;
        }
        else if (!hasSharedBrightness)
        {
            total += 40;
        }

        if (_monitors.Any(m => !m.Supported && m.Features.Count == 0))
            total += 32;

        total += 12;
        return Math.Clamp((int)Math.Ceiling(total), minHeight, maxHeight);
    }

    private void UpdateFlyoutBodyBottomMargin()
    {
        if (_flyoutBody is null) return;

        const double targetBottom = 12.0;
        if (Math.Abs(_flyoutBody.Margin.Bottom - targetBottom) > 0.1)
            _flyoutBody.Margin = new Thickness(16, 0, 16, targetBottom);
    }

    private void AttachFlyoutWindowHooks()
    {
        if (_disposed || Context?.IsBoardTile == true || _flyoutRoot is null)
            return;

        var xamlRoot = _flyoutRoot.XamlRoot;
        if (xamlRoot is null)
            return;

        if (!ReferenceEquals(_flyoutXamlRoot, xamlRoot))
        {
            if (_flyoutXamlRoot is not null)
                _flyoutXamlRoot.Changed -= OnFlyoutXamlRootChanged;
            _flyoutXamlRoot = xamlRoot;
            _flyoutXamlRoot.Changed += OnFlyoutXamlRootChanged;
        }

        var appWindowId = xamlRoot.ContentIslandEnvironment.AppWindowId;
        if (appWindowId.Value == 0)
            return;

        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(appWindowId);
        if (appWindow is not null && !ReferenceEquals(_flyoutAppWindow, appWindow))
        {
            if (_flyoutAppWindow is not null)
                _flyoutAppWindow.Changed -= OnFlyoutAppWindowChanged;
            _flyoutAppWindow = appWindow;
            _flyoutAppWindow.Changed += OnFlyoutAppWindowChanged;
        }

        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(appWindowId);
        if (hwnd != IntPtr.Zero && hwnd != _flyoutHwnd)
        {
            DetachFlyoutSubclass();
            _flyoutSubclassProc ??= OnFlyoutWindowSubclass;
            if (FlyoutWindowInterop.SetWindowSubclass(hwnd, _flyoutSubclassProc, FlyoutWindowInterop.SubclassId, UIntPtr.Zero))
                _flyoutHwnd = hwnd;
        }
    }

    private void DetachFlyoutSubclass()
    {
        if (_flyoutHwnd != IntPtr.Zero && _flyoutSubclassProc is not null)
            FlyoutWindowInterop.RemoveWindowSubclass(_flyoutHwnd, _flyoutSubclassProc, FlyoutWindowInterop.SubclassId);
        _flyoutHwnd = IntPtr.Zero;
    }

    private void DetachFlyoutWindowHooks()
    {
        StopPreRevealResizeGuard();
        StopFlyoutResizeAnimation();
        StopFlyoutContentFade();
        DetachFlyoutSubclass();
        if (_flyoutLayoutRecheckHooked && _flyoutRoot is not null)
        {
            _flyoutRoot.LayoutUpdated -= OnFlyoutLayoutRecheck;
            _flyoutLayoutRecheckHooked = false;
        }
        if (_flyoutAppWindow is not null)
        {
            _flyoutAppWindow.Changed -= OnFlyoutAppWindowChanged;
            _flyoutAppWindow = null;
        }
        if (_flyoutXamlRoot is not null)
        {
            _flyoutXamlRoot.Changed -= OnFlyoutXamlRootChanged;
            _flyoutXamlRoot = null;
        }
    }

    private IntPtr OnFlyoutWindowSubclass(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        if (msg == FlyoutWindowInterop.WmDisplayChange ||
            (msg == FlyoutWindowInterop.WmPowerBroadcast &&
             (wParam == FlyoutWindowInterop.PbtApmResumeAutomatic || wParam == FlyoutWindowInterop.PbtApmResumeSuspend)))
        {
            ScheduleSystemRefresh();
            return FlyoutWindowInterop.DefSubclassProc(hwnd, msg, wParam, lParam);
        }

        if (msg == FlyoutWindowInterop.WmEnterSizeMove || msg == FlyoutWindowInterop.WmSizing)
        {
            _isFlyoutUserSizing = true;
            StopFlyoutResizeAnimation();
            return FlyoutWindowInterop.DefSubclassProc(hwnd, msg, wParam, lParam);
        }
        if (msg == FlyoutWindowInterop.WmExitSizeMove)
        {
            _isFlyoutUserSizing = false;
            return FlyoutWindowInterop.DefSubclassProc(hwnd, msg, wParam, lParam);
        }

        if (msg == FlyoutWindowInterop.WmWindowPosChanging &&
            !_disposed &&
            !_isFlyoutUserSizing &&
            !_adjustingFlyoutHeight &&
            !_resizeAnimActive &&
            _desiredContentHeightDip > 0 &&
            Context?.IsBoardTile != true &&
            lParam != IntPtr.Zero)
        {
            try
            {
                var wp = Marshal.PtrToStructure<FlyoutWindowInterop.WindowPos>(lParam);
                if ((wp.Flags & FlyoutWindowInterop.SwpNoSize) == 0 && wp.Cx > 0 && wp.Cy > 0)
                {
                    var targetLeft = wp.X;
                    var targetTop = wp.Y;
                    if ((wp.Flags & FlyoutWindowInterop.SwpNoMove) != 0 &&
                        FlyoutWindowInterop.GetWindowRect(hwnd, out var curRect))
                    {
                        targetLeft = curRect.Left;
                        targetTop = curRect.Top;
                    }

                    var targetRect = new FlyoutWindowInterop.Rect
                    {
                        Left = targetLeft,
                        Top = targetTop,
                        Right = targetLeft + wp.Cx,
                        Bottom = targetTop + wp.Cy,
                    };

                    var hMonitor = FlyoutWindowInterop.MonitorFromRect(ref targetRect, FlyoutWindowInterop.MonitorDefaultToNull);
                    if (hMonitor != IntPtr.Zero)
                    {
                        var monitorInfo = FlyoutWindowInterop.NewMonitorInfo();
                        if (FlyoutWindowInterop.GetMonitorInfo(hMonitor, ref monitorInfo) &&
                            FlyoutWindowInterop.IntersectRect(out _, ref targetRect, ref monitorInfo.Monitor))
                        {
                            var scale = FlyoutWindowInterop.GetDpiForWindow(hwnd) / 96.0;
                            if (scale <= 0)
                                scale = _lastChromeScale > 0 ? _lastChromeScale : 1.0;

                            var chromePx = _lastChromePx >= 0 && Math.Abs(_lastChromeScale - scale) < 0.01
                                ? _lastChromePx
                                : (int)Math.Round(5.33 * scale);

                            var isTopAnchored =
                                monitorInfo.Work.Top > monitorInfo.Monitor.Top ||
                                (monitorInfo.Work.Bottom == monitorInfo.Monitor.Bottom &&
                                 (targetRect.Top + targetRect.Bottom) / 2 < (monitorInfo.Monitor.Top + monitorInfo.Monitor.Bottom) / 2);

                            var anchorEdge = isTopAnchored
                                ? Math.Max(targetRect.Top, monitorInfo.Work.Top)
                                : Math.Min(targetRect.Bottom, monitorInfo.Work.Bottom);
                            var edgeGapPx = (int)Math.Round(16 * scale);
                            var maxWindowHeightPx = isTopAnchored
                                ? Math.Max(1, monitorInfo.Work.Bottom - edgeGapPx - anchorEdge)
                                : Math.Max(1, anchorEdge - (monitorInfo.Work.Top + edgeGapPx));
                            var minWindowHeightPx = Math.Min(maxWindowHeightPx, (int)Math.Round(96 * scale) + chromePx);

                            var desiredContentHeightPx = (int)Math.Ceiling(_desiredContentHeightDip * scale - 0.01);
                            var desiredWindowHeightPx = Math.Clamp(desiredContentHeightPx + chromePx, minWindowHeightPx, maxWindowHeightPx);
                            var desiredTop = isTopAnchored ? anchorEdge : anchorEdge - desiredWindowHeightPx;

                            if (Math.Abs(desiredWindowHeightPx - wp.Cy) > 1 || desiredTop != targetRect.Top)
                            {
                                wp.X = targetLeft;
                                wp.Y = desiredTop;
                                wp.Cy = desiredWindowHeightPx;
                                wp.Flags &= ~FlyoutWindowInterop.SwpNoMove;
                                Marshal.StructureToPtr(wp, lParam, fDeleteOld: false);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Never let managed exceptions unwind across Win32 subclass boundaries.
            }
        }

        return FlyoutWindowInterop.DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private void StartPreRevealResizeGuard()
    {
        if (_disposed || _isFlyoutOpen || _preRevealGuardHooked || Context?.IsBoardTile == true)
            return;

        _preRevealGuardFrames = 0;
        _preRevealGuardHooked = true;
        CompositionTarget.Rendering += OnPreRevealRendering;
    }

    private void StopPreRevealResizeGuard()
    {
        if (!_preRevealGuardHooked)
            return;

        _preRevealGuardHooked = false;
        _preRevealGuardFrames = 0;
        CompositionTarget.Rendering -= OnPreRevealRendering;
    }

    private void OnPreRevealRendering(object? sender, object e)
    {
        if (_disposed || _isFlyoutOpen || ++_preRevealGuardFrames > 10)
        {
            StopPreRevealResizeGuard();
            return;
        }

        _measureDirty = true;
        AdjustFlyoutHeight();
    }

    private void OnFlyoutXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_disposed || Context?.IsBoardTile == true)
            return;

        CaptureFlyoutChromePx();
        if (!_isFlyoutOpen || _pendingOpenResize)
        {
            StartPreRevealResizeGuard();
            AdjustFlyoutHeight();
        }
    }

    private void OnFlyoutAppWindowChanged(
        Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (_disposed || _adjustingFlyoutHeight || Context?.IsBoardTile == true)
            return;

        if (!args.DidPositionChange && !args.DidSizeChange && !args.DidVisibilityChange)
            return;

        if (!_isFlyoutOpen || _pendingOpenResize)
        {
            StartPreRevealResizeGuard();
            AdjustFlyoutHeight();
        }
    }

    private void CaptureFlyoutChromePx()
    {
        if (_disposed || Context?.IsBoardTile == true || _flyoutRoot is null)
            return;

        var xamlRoot = _flyoutRoot.XamlRoot;
        var rootHeight = _flyoutRoot.ActualHeight;
        if (xamlRoot is null || rootHeight <= 0)
            return;

        var appWindowId = xamlRoot.ContentIslandEnvironment.AppWindowId;
        if (appWindowId.Value == 0)
            return;

        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(appWindowId);
        if (hwnd == IntPtr.Zero || !FlyoutWindowInterop.GetWindowRect(hwnd, out var winRect))
            return;

        var hMonitor = FlyoutWindowInterop.MonitorFromWindow(hwnd, FlyoutWindowInterop.MonitorDefaultToNull);
        if (hMonitor == IntPtr.Zero)
            return;

        var monitorInfo = FlyoutWindowInterop.NewMonitorInfo();
        if (!FlyoutWindowInterop.GetMonitorInfo(hMonitor, ref monitorInfo) ||
            !FlyoutWindowInterop.IntersectRect(out _, ref winRect, ref monitorInfo.Monitor))
            return;

        var scale = xamlRoot.RasterizationScale;
        if (scale <= 0)
            scale = FlyoutWindowInterop.GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0)
            scale = 1.0;

        var windowHeightPx = winRect.Bottom - winRect.Top;
        var contentHeightPx = (int)Math.Round(rootHeight * scale);
        var diff = windowHeightPx - contentHeightPx;
        if (diff >= 0 && diff <= (int)Math.Round(48 * scale))
        {
            _lastChromePx = diff;
            _lastChromeScale = scale;
        }
    }

    private void OnFlyoutLayoutRecheck(object? sender, object e)
    {
        if (_flyoutRoot is not null && _flyoutLayoutRecheckHooked)
        {
            _flyoutRoot.LayoutUpdated -= OnFlyoutLayoutRecheck;
            _flyoutLayoutRecheckHooked = false;
        }

        if (_disposed || Context?.IsBoardTile == true)
            return;

        _measureDirty = true;
        AdjustFlyoutHeight();
    }

    private void ScheduleFlyoutResize(bool recheckAfterLayout = false)
    {
        if (_disposed || _adjustingFlyoutHeight || Context?.IsBoardTile == true)
            return;
        if (_flyoutRoot is null || _flyoutHeader is null || _flyoutBody is null)
            return;

        _measureDirty = true;
        if (recheckAfterLayout && !_flyoutLayoutRecheckHooked)
        {
            _flyoutLayoutRecheckHooked = true;
            _flyoutRoot.LayoutUpdated += OnFlyoutLayoutRecheck;
        }

        if (_flyoutResizeQueued || _dispatcher is null)
            return;

        _flyoutResizeQueued = true;
        _dispatcher.TryEnqueue(DispatcherQueuePriority.High, () =>
        {
            _flyoutResizeQueued = false;
            AdjustFlyoutHeight();
        });
    }

    private void AdjustFlyoutHeight()
    {
        if (_disposed || _adjustingFlyoutHeight || Context?.IsBoardTile == true)
            return;
        if (_flyoutRoot is null || _flyoutHeader is null || _flyoutBody is null)
            return;

        AttachFlyoutWindowHooks();

        var xamlRoot = _flyoutRoot.XamlRoot;
        if (xamlRoot is null)
            return;

        var appWindowId = xamlRoot.ContentIslandEnvironment.AppWindowId;
        if (appWindowId.Value == 0)
            return;

        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(appWindowId);
        if (hwnd == IntPtr.Zero)
            return;

        // Always keep the cached content height current (even while parked off-screen)
        // so WM_WINDOWPOSCHANGING can open the flyout directly at the exact height.
        var measureWidth = _flyoutScroll is { ActualWidth: > 0 }
            ? _flyoutScroll.ActualWidth
            : _flyoutRoot.ActualWidth > 0
                ? _flyoutRoot.ActualWidth
                : FlyoutWidth;
        var headerWidth = _flyoutRoot.ActualWidth > 0 ? _flyoutRoot.ActualWidth : measureWidth;
        if (_measureDirty)
        {
            _flyoutHeader.InvalidateMeasure();
            _flyoutBody.InvalidateMeasure();
            _measureDirty = false;
        }
        _flyoutHeader.Measure(new Windows.Foundation.Size(Math.Max(1, headerWidth), double.PositiveInfinity));
        _flyoutBody.Measure(new Windows.Foundation.Size(Math.Max(1, measureWidth), double.PositiveInfinity));

        var measuredContentHeightDip = _flyoutHeader.DesiredSize.Height + _flyoutBody.DesiredSize.Height;
        if (measuredContentHeightDip > 0)
            _desiredContentHeightDip = measuredContentHeightDip;
        else
            return;

        if (!FlyoutWindowInterop.GetWindowRect(hwnd, out var winRect))
            return;

        // Skip while the SDK has the window parked off-screen during prewarm.
        var hMonitor = FlyoutWindowInterop.MonitorFromWindow(hwnd, FlyoutWindowInterop.MonitorDefaultToNull);
        if (hMonitor == IntPtr.Zero)
            return;

        var monitorInfo = FlyoutWindowInterop.NewMonitorInfo();
        if (!FlyoutWindowInterop.GetMonitorInfo(hMonitor, ref monitorInfo))
            return;

        if (!FlyoutWindowInterop.IntersectRect(out _, ref winRect, ref monitorInfo.Monitor))
            return;

        var scale = xamlRoot.RasterizationScale;
        if (scale <= 0)
            scale = FlyoutWindowInterop.GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0)
            scale = 1.0;

        var currentWindowHeightPx = winRect.Bottom - winRect.Top;
        var currentWindowWidthPx = winRect.Right - winRect.Left;
        var rootHeight = _flyoutRoot.ActualHeight;

        _adjustingFlyoutHeight = true;
        try
        {
            var desiredContentHeightDip = _desiredContentHeightDip;

            int chromePx;
            if (_lastChromePx >= 0 && Math.Abs(_lastChromeScale - scale) < 0.01)
            {
                chromePx = _lastChromePx;
            }
            else if (rootHeight > 0)
            {
                var diff = currentWindowHeightPx - (int)Math.Round(rootHeight * scale);
                chromePx = diff >= 0 && diff <= (int)Math.Round(48 * scale)
                    ? diff
                    : (int)Math.Round(5 * scale) + 2;
            }
            else
            {
                chromePx = (int)Math.Round(5 * scale) + 2;
            }

            var isTopAnchored =
                monitorInfo.Work.Top > monitorInfo.Monitor.Top ||
                (monitorInfo.Work.Bottom == monitorInfo.Monitor.Bottom &&
                 (winRect.Top + winRect.Bottom) / 2 < (monitorInfo.Monitor.Top + monitorInfo.Monitor.Bottom) / 2);

            var anchorEdge = isTopAnchored
                ? Math.Max(winRect.Top, monitorInfo.Work.Top)
                : Math.Min(winRect.Bottom, monitorInfo.Work.Bottom);
            var edgeGapPx = (int)Math.Round(16 * scale);
            var maxWindowHeightPx = isTopAnchored
                ? Math.Max(1, monitorInfo.Work.Bottom - edgeGapPx - anchorEdge)
                : Math.Max(1, anchorEdge - (monitorInfo.Work.Top + edgeGapPx));
            var minWindowHeightPx = Math.Min(maxWindowHeightPx, (int)Math.Round(96 * scale) + chromePx);

            var desiredContentHeightPx = (int)Math.Ceiling(desiredContentHeightDip * scale - 0.01);
            var needsScroll = desiredContentHeightPx + chromePx > maxWindowHeightPx;
            var desiredWindowHeightPx = Math.Clamp(desiredContentHeightPx + chromePx, minWindowHeightPx, maxWindowHeightPx);
            var newTop = isTopAnchored ? anchorEdge : anchorEdge - desiredWindowHeightPx;

            if (Math.Abs(desiredWindowHeightPx - currentWindowHeightPx) <= 1 && newTop == winRect.Top)
            {
                if (_resizeAnimActive && Math.Abs(_resizeAnimTargetHeight - desiredWindowHeightPx) > 1)
                    StopFlyoutResizeAnimation();
                return;
            }

            if (_isFlyoutOpen && !_isFlyoutUserSizing && AreAnimationsEnabled())
            {
                StartFlyoutResizeAnimation(
                    hwnd,
                    winRect,
                    currentWindowHeightPx,
                    desiredWindowHeightPx,
                    isTopAnchored,
                    anchorEdge,
                    needsScroll);
                return;
            }

            StopFlyoutResizeAnimation();
            if (!FlyoutWindowInterop.SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    winRect.Left,
                    newTop,
                    currentWindowWidthPx,
                    desiredWindowHeightPx,
                    FlyoutWindowInterop.SwpNoZOrder | FlyoutWindowInterop.SwpNoActivate | FlyoutWindowInterop.SwpNoOwnerZOrder))
            {
                Trace.WriteLine($"[DisplayControl] SetWindowPos failed: error={Marshal.GetLastWin32Error()}");
                return;
            }

            Trace.WriteLine(
                $"[DisplayControl] Flyout resized: content={desiredContentHeightDip:0.#}dip " +
                $"window={currentWindowHeightPx}px->{desiredWindowHeightPx}px chrome={chromePx}px scale={scale:0.##}");
        }
        finally
        {
            _adjustingFlyoutHeight = false;
        }
    }

    private bool AreAnimationsEnabled()
    {
        try
        {
            return _uiSettings.AnimationsEnabled;
        }
        catch
        {
            return false;
        }
    }

    private void StartFlyoutResizeAnimation(
        IntPtr hwnd,
        FlyoutWindowInterop.Rect winRect,
        int currentHeightPx,
        int targetHeightPx,
        bool isTopAnchored,
        int anchorEdge,
        bool needsScroll)
    {
        if (_resizeAnimActive &&
            _resizeAnimHwnd == hwnd &&
            Math.Abs(_resizeAnimTargetHeight - targetHeightPx) <= 1)
        {
            return;
        }

        _resizeAnimHwnd = hwnd;
        _resizeAnimLeft = winRect.Left;
        _resizeAnimWidth = winRect.Right - winRect.Left;
        _resizeAnimStartHeight = currentHeightPx;
        _resizeAnimTargetHeight = targetHeightPx;
        _resizeAnimTopAnchored = isTopAnchored;
        _resizeAnimAnchorEdge = anchorEdge;
        _resizeAnimDurationMs = Math.Clamp(120.0 + Math.Abs(targetHeightPx - currentHeightPx) * 0.25, 140.0, 220.0);
        _resizeAnimWatch = Stopwatch.StartNew();

        // Hide the vertical scrollbar while smoothly resizing to a height that fits cleanly.
        if (_flyoutScroll is not null)
            _flyoutScroll.VerticalScrollBarVisibility = needsScroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;

        if (!_resizeAnimActive)
        {
            _resizeAnimActive = true;
            CompositionTarget.Rendering += OnFlyoutResizeAnimationTick;
        }
    }

    private void StopFlyoutResizeAnimation()
    {
        if (_resizeAnimActive)
        {
            _resizeAnimActive = false;
            CompositionTarget.Rendering -= OnFlyoutResizeAnimationTick;
        }
        _resizeAnimWatch = null;
        _resizeAnimHwnd = IntPtr.Zero;
        if (_flyoutScroll is not null && _flyoutScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Auto)
            _flyoutScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
    }

    private void OnFlyoutResizeAnimationTick(object? sender, object e)
    {
        if (_disposed || !_resizeAnimActive || _resizeAnimWatch is null || _resizeAnimHwnd == IntPtr.Zero)
        {
            StopFlyoutResizeAnimation();
            return;
        }

        var progress = Math.Clamp(_resizeAnimWatch.Elapsed.TotalMilliseconds / _resizeAnimDurationMs, 0.0, 1.0);
        var inv = 1.0 - progress;
        var eased = 1.0 - inv * inv * inv; // Fluent cubic ease-out.
        var nextHeightPx = progress >= 1.0
            ? _resizeAnimTargetHeight
            : (int)Math.Round(_resizeAnimStartHeight + (_resizeAnimTargetHeight - _resizeAnimStartHeight) * eased);
        var nextTop = _resizeAnimTopAnchored
            ? _resizeAnimAnchorEdge
            : _resizeAnimAnchorEdge - nextHeightPx;

        var hwnd = _resizeAnimHwnd;
        var left = _resizeAnimLeft;
        var width = _resizeAnimWidth;

        _adjustingFlyoutHeight = true;
        try
        {
            FlyoutWindowInterop.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                left,
                nextTop,
                width,
                nextHeightPx,
                FlyoutWindowInterop.SwpNoZOrder | FlyoutWindowInterop.SwpNoActivate | FlyoutWindowInterop.SwpNoOwnerZOrder);
        }
        finally
        {
            _adjustingFlyoutHeight = false;
        }

        if (progress >= 1.0)
            StopFlyoutResizeAnimation();
    }

    private void PlayFlyoutContentFade()
    {
        if (_flyoutBody is null || _disposed || Context?.IsBoardTile == true)
            return;

        StopFlyoutContentFade();
        if (!AreAnimationsEnabled())
        {
            _flyoutBody.Opacity = 1.0;
            return;
        }

        _flyoutBody.Opacity = 0.0;
        var anim = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(160)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(anim, _flyoutBody);
        Storyboard.SetTargetProperty(anim, nameof(UIElement.Opacity));

        var sb = new Storyboard();
        sb.Children.Add(anim);
        _contentFadeStoryboard = sb;
        sb.Completed += (_, _) =>
        {
            if (ReferenceEquals(_contentFadeStoryboard, sb))
                _contentFadeStoryboard = null;
            if (_flyoutBody is not null)
                _flyoutBody.Opacity = 1.0;
        };
        sb.Begin();
    }

    private void StopFlyoutContentFade()
    {
        if (_contentFadeStoryboard is not null)
        {
            _contentFadeStoryboard.Stop();
            _contentFadeStoryboard = null;
        }
        if (_flyoutBody is not null)
            _flyoutBody.Opacity = 1.0;
    }

    private static class FlyoutWindowInterop
    {
        public const uint MonitorDefaultToNull = 0;
        public const uint WmWindowPosChanging = 0x0046;
        public const uint WmDisplayChange = 0x007E;
        public const uint WmPowerBroadcast = 0x0218;
        public const uint WmSizing = 0x0214;
        public const uint WmEnterSizeMove = 0x0231;
        public const uint WmExitSizeMove = 0x0232;
        public static readonly UIntPtr PbtApmResumeSuspend = new(0x0007);
        public static readonly UIntPtr PbtApmResumeAutomatic = new(0x0012);
        public const uint SwpNoSize = 0x0001;
        public const uint SwpNoMove = 0x0002;
        public const uint SwpNoZOrder = 0x0004;
        public const uint SwpNoActivate = 0x0010;
        public const uint SwpNoOwnerZOrder = 0x0200;
        public static readonly UIntPtr SubclassId = new(0x4D425254);

        public delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, UIntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

        [StructLayout(LayoutKind.Sequential)]
        public struct WindowPos
        {
            public IntPtr Hwnd;
            public IntPtr HwndInsertAfter;
            public int X;
            public int Y;
            public int Cx;
            public int Cy;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MonitorInfo
        {
            public int Size;
            public Rect Monitor;
            public Rect Work;
            public uint Flags;
        }

        public static MonitorInfo NewMonitorInfo() => new() { Size = Marshal.SizeOf<MonitorInfo>() };

        [DllImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

        [DllImport("comctl32.dll")]
        public static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, UIntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromRect(ref Rect lprc, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IntersectRect(out Rect lprcDst, ref Rect lprcSrc1, ref Rect lprcSrc2);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hWnd);
    }

    // Load ThemeResource / SymbolThemeFontFamily through XAML so brushes follow the flyout/taskbar theme dynamically.
    private static TextBlock CreateThemedTextBlock(string styleKey, string? brushKey = null)
    {
        var foregroundAttr = brushKey is null
            ? string.Empty
            : $" Foreground=\"{{ThemeResource {brushKey}}}\"";
        return (TextBlock)XamlReader.Load(
            $"<TextBlock xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Style=\"{{StaticResource {styleKey}}}\"{foregroundAttr} />");
    }

    private static FontIcon CreateSymbolIcon(string glyph, double fontSize, string? brushKey = null)
    {
        var foregroundAttr = brushKey is null
            ? string.Empty
            : $" Foreground=\"{{ThemeResource {brushKey}}}\"";
        var icon = (FontIcon)XamlReader.Load(
            $"<FontIcon xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" FontFamily=\"{{ThemeResource SymbolThemeFontFamily}}\" FontSize=\"{fontSize}\"{foregroundAttr} />");
        icon.Glyph = glyph;
        return icon;
    }

    private sealed class NoWheelComboBox : ComboBox
    {
        protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
        {
            if (!IsDropDownOpen)
                return;

            base.OnPointerWheelChanged(e);
        }
    }

    private sealed class NoWheelSlider : Slider
    {
        protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
        {
            // Leave e.Handled false so wheel scrolling bubbles to the parent ScrollViewer.
        }
    }
}

internal enum BrightnessBackend
{
    None,
    Wmi,
    DdcHighLevel,
    DdcVcp,
}

internal sealed class MonitorState(
    string id,
    string name,
    byte percent,
    bool supported,
    BrightnessBackend backend,
    bool isInternal,
    bool isPrimary,
    bool hasDdc,
    IReadOnlyList<DisplayFeatureState> features)
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public byte Percent { get; set; } = percent;
    public bool Supported { get; } = supported;
    public BrightnessBackend Backend { get; } = backend;
    public bool IsInternal { get; } = isInternal;
    public bool IsPrimary { get; } = isPrimary;
    public bool HasDdc { get; } = hasDdc;
    public IReadOnlyList<DisplayFeatureState> Features { get; } = features;

    public DisplayFeatureState? GetFeature(string key) =>
        Features.FirstOrDefault(f => string.Equals(f.Definition.Key, key, StringComparison.OrdinalIgnoreCase));

    public string ControlSubtitle =>
        Backend == BrightnessBackend.Wmi
            ? "WMI"
            : HasDdc
                ? "DDC/CI"
                : Features.Count == 0
                    ? "Unavailable"
                    : string.Empty;
}

internal sealed class DisplayControlService : IDisposable
{
    private const uint EddGetDeviceInterfaceName = 0x00000001;
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const int DisplayConfigDeviceInfoGetSourceName = 1;
    private const int DisplayConfigDeviceInfoGetTargetName = 2;
    private const uint DisplayConfigOutputTechnologyInternal = 0x80000000;
    private const uint McCapsBrightness = 0x00000002;
    private const byte VcpLuminance = 0x10;
    private const byte VcpContrast = 0x12;
    private const uint MonitorInfoPrimary = 0x00000001;

    // Shared across all widget instances in the same process so taskbar copies and board tiles
    // serialize DDC/CI and WMI access and reuse cached capabilities and ranges.
    private static readonly object s_gate = new();
    private static readonly Dictionary<string, CachedDdcCapabilities> s_ddcCapsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, CachedBrightnessRange> s_ddcBrightnessCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> s_displayNamesCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, bool> s_isWmiDisplayCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan EmptyCapsRetryInterval = TimeSpan.FromSeconds(5);

    private sealed record CachedDdcCapabilities(
        bool HasDdc,
        Dictionary<byte, IReadOnlyList<uint>> VcpFeatures,
        DateTimeOffset LastProbeUtc);
    private sealed record CachedBrightnessRange(uint Min, uint Max, BrightnessBackend Backend);

    public IReadOnlyList<MonitorState> ReadAll(
        Func<string, string, bool>? shouldReadFeature = null,
        bool forceProbeCapabilities = false,
        bool probeCapabilities = true)
    {
        lock (s_gate)
        {
            var wmiReadings = ReadWmiBrightness();
            var wmiMethodInstances = ReadWmiBrightnessMethodInstances();
            var wmiNames = ReadWmiFriendlyNames();
            var namedDisplays = ResolveAndSortDisplays(EnumerateDisplays(), wmiNames);
            var activeIds = new HashSet<string>(namedDisplays.Select(d => d.Display.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var staleId in s_ddcCapsCache.Keys.Where(id => !activeIds.Contains(id)).ToArray())
                s_ddcCapsCache.Remove(staleId);
            foreach (var staleId in s_ddcBrightnessCache.Keys.Where(id => !activeIds.Contains(id)).ToArray())
                s_ddcBrightnessCache.Remove(staleId);
            foreach (var staleId in s_displayNamesCache.Keys.Where(id => !activeIds.Contains(id)).ToArray())
                s_displayNamesCache.Remove(staleId);
            foreach (var staleId in s_isWmiDisplayCache.Keys.Where(id => !activeIds.Contains(id)).ToArray())
                s_isWmiDisplayCache.Remove(staleId);

            var result = new List<MonitorState>(namedDisplays.Length);

            for (int i = 0; i < namedDisplays.Length; i++)
            {
                var (display, name) = namedDisplays[i];
                s_displayNamesCache[display.Id] = name;
                var isInternal = display.OutputTechnology == DisplayConfigOutputTechnologyInternal;

                var wmiPercent = FindWmiBrightness(display.NormalizedKey, wmiReadings);
                var hasWmiMethod = wmiMethodInstances.Any(inst => InstanceKeysMatch(display.NormalizedKey, NormalizeInstanceKey(inst)));
                if (wmiPercent is not null && hasWmiMethod)
                {
                    s_isWmiDisplayCache[display.Id] = true;
                    s_ddcBrightnessCache.Remove(display.Id);
                    var features = new List<DisplayFeatureState>
                    {
                        new()
                        {
                            Definition = DisplayFeatureCatalog.Brightness,
                            CurrentValue = wmiPercent.Value,
                            MinValue = 0,
                            MaxValue = 100,
                            HasValue = true,
                        },
                    };
                    result.Add(new MonitorState(
                        display.Id,
                        name,
                        wmiPercent.Value,
                        true,
                        BrightnessBackend.Wmi,
                        isInternal,
                        display.IsPrimary,
                        hasDdc: false,
                        features));
                    continue;
                }

                s_isWmiDisplayCache[display.Id] = false;
                var state = ReadDdcDisplay(display, name, isInternal, shouldReadFeature, forceProbeCapabilities, probeCapabilities);
                result.Add(state);
            }

            return result;
        }
    }

    public IReadOnlyList<(string Label, bool Success)> SetFeatures(
        IReadOnlyList<(string MonitorId, string FeatureKey, uint Value)> targets)
    {
        lock (s_gate)
        {
            var displays = EnumerateDisplays();
            var byMonitor = targets
                .GroupBy(t => t.MonitorId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);

            var needsWmi = byMonitor.Keys.Any(id => !s_isWmiDisplayCache.TryGetValue(id, out var isWmi) || isWmi);
            var wmiObjects = needsWmi ? GetWmiBrightnessObjects() : [];
            var results = new List<(string, bool)>();

            try
            {
                for (int i = 0; i < displays.Count; i++)
                {
                    var display = displays[i];
                    if (!byMonitor.TryGetValue(display.Id, out var monitorTargets))
                        continue;

                    var name = s_displayNamesCache.TryGetValue(display.Id, out var cachedName)
                        ? cachedName
                        : !string.IsNullOrWhiteSpace(display.FriendlyName)
                            ? display.FriendlyName.Trim()
                            : display.GdiDeviceName.Replace(@"\\.\", string.Empty, StringComparison.OrdinalIgnoreCase);

                    var wmiMonitor = wmiObjects.Count > 0
                        ? wmiObjects.FirstOrDefault(item => InstanceKeysMatch(display.NormalizedKey, NormalizeInstanceKey(item.InstanceName)))
                        : null;
                    var ddcTargets = new List<(string FeatureKey, uint Value)>();

                    foreach (var target in monitorTargets)
                    {
                        if (string.Equals(target.FeatureKey, DisplayFeatureCatalog.BrightnessKey, StringComparison.OrdinalIgnoreCase) &&
                            wmiMonitor is not null)
                        {
                            var percent = (byte)Math.Clamp(target.Value, 0u, 100u);
                            var ok = TrySetWmi(wmiMonitor, percent);
                            if (ok)
                            {
                                results.Add((name, true));
                                continue;
                            }
                        }

                        ddcTargets.Add((target.FeatureKey, target.Value));
                    }

                    if (ddcTargets.Count > 0)
                    {
                        var ddcResults = TrySetDdcFeatures(display.Id, display.MonitorHandle, name, ddcTargets);
                        results.AddRange(ddcResults);
                    }
                }
            }
            finally
            {
                foreach (var item in wmiObjects)
                    item.Dispose();
            }

            return results;
        }
    }

    private static (DisplayInfo Display, string Name)[] ResolveAndSortDisplays(
        List<DisplayInfo> displays,
        Dictionary<string, string> wmiNames)
    {
        var sorted = displays
            .Select(d => (Display: d, RawName: ResolveDisplayName(d, wmiNames)))
            .OrderByDescending(x => x.Display.IsPrimary)
            .ThenBy(x => x.Display.BoundsLeft)
            .ThenBy(x => x.Display.BoundsTop)
            .ThenBy(x => x.RawName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Display.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var finalNames = DisambiguateNames(sorted.Select(x => x.RawName).ToArray());
        var result = new (DisplayInfo Display, string Name)[sorted.Length];
        for (int i = 0; i < sorted.Length; i++)
            result[i] = (sorted[i].Display, finalNames[i]);
        return result;
    }

    private static string ResolveDisplayName(DisplayInfo display, Dictionary<string, string> wmiNames)
    {
        if (!string.IsNullOrWhiteSpace(display.FriendlyName))
            return display.FriendlyName.Trim();

        if (!string.IsNullOrEmpty(display.NormalizedKey))
        {
            foreach (var (key, friendly) in wmiNames)
            {
                if (InstanceKeysMatch(display.NormalizedKey, key) && !string.IsNullOrWhiteSpace(friendly))
                    return friendly.Trim();
            }
        }

        if (display.OutputTechnology == DisplayConfigOutputTechnologyInternal)
            return "Internal Display";

        if (!string.IsNullOrWhiteSpace(display.FallbackDeviceString) &&
            !display.FallbackDeviceString.Equals("Generic PnP Monitor", StringComparison.OrdinalIgnoreCase) &&
            !display.FallbackDeviceString.Equals("Generic Non-PnP Monitor", StringComparison.OrdinalIgnoreCase))
        {
            return display.FallbackDeviceString.Trim();
        }

        return display.GdiDeviceName.Replace(@"\\.\", string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static string[] DisambiguateNames(string[] names)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in names)
            counts[n] = counts.GetValueOrDefault(n) + 1;

        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new string[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            var n = names[i];
            if (counts[n] <= 1)
            {
                result[i] = n;
            }
            else
            {
                var idx = seen.GetValueOrDefault(n) + 1;
                seen[n] = idx;
                result[i] = $"{n} ({idx})";
            }
        }
        return result;
    }

    private static List<DisplayInfo> EnumerateDisplays()
    {
        var configByGdi = QueryDisplayConfigByGdiName();
        var list = new List<DisplayInfo>();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = NewMonitorInfo();
            if (!GetMonitorInfo(monitor, ref info)) return true;

            var gdiName = info.DeviceName;
            string deviceInterfacePath = string.Empty;
            string fallbackString = string.Empty;

            var displayDevice = NewDisplayDevice();
            for (uint index = 0; EnumDisplayDevices(gdiName, index, ref displayDevice, EddGetDeviceInterfaceName); index++)
            {
                if ((displayDevice.StateFlags & 1) != 0)
                {
                    deviceInterfacePath = displayDevice.DeviceId;
                    fallbackString = displayDevice.DeviceString;
                    break;
                }
                displayDevice = NewDisplayDevice();
            }

            configByGdi.TryGetValue(gdiName, out var config);
            var rawPath = !string.IsNullOrWhiteSpace(config?.DevicePath) ? config.DevicePath : deviceInterfacePath;
            var normalizedKey = NormalizeInstanceKey(rawPath);
            var id = !string.IsNullOrEmpty(normalizedKey) ? normalizedKey : gdiName;

            list.Add(new DisplayInfo(
                id,
                gdiName,
                normalizedKey,
                config?.FriendlyName ?? string.Empty,
                fallbackString,
                config?.OutputTechnology ?? 0,
                (info.Flags & MonitorInfoPrimary) != 0,
                info.Monitor.Left,
                info.Monitor.Top,
                monitor));
            return true;
        }, IntPtr.Zero);

        return list;
    }

    private static Dictionary<string, ConfigTargetInfo> QueryDisplayConfigByGdiName()
    {
        var map = new Dictionary<string, ConfigTargetInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != 0 || pathCount == 0)
                return map;

            var paths = new DisplayConfigPathInfo[pathCount];
            var modes = new DisplayConfigModeInfo[modeCount];
            if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                return map;

            for (int i = 0; i < pathCount; i++)
            {
                var src = new DisplayConfigSourceDeviceName
                {
                    Header = new DisplayConfigDeviceInfoHeader
                    {
                        Type = DisplayConfigDeviceInfoGetSourceName,
                        Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                        AdapterId = paths[i].SourceInfo.AdapterId,
                        Id = paths[i].SourceInfo.Id,
                    },
                    ViewGdiDeviceName = string.Empty,
                };
                if (DisplayConfigGetDeviceInfo(ref src) != 0 || string.IsNullOrWhiteSpace(src.ViewGdiDeviceName))
                    continue;

                var tgt = new DisplayConfigTargetDeviceName
                {
                    Header = new DisplayConfigDeviceInfoHeader
                    {
                        Type = DisplayConfigDeviceInfoGetTargetName,
                        Size = (uint)Marshal.SizeOf<DisplayConfigTargetDeviceName>(),
                        AdapterId = paths[i].TargetInfo.AdapterId,
                        Id = paths[i].TargetInfo.Id,
                    },
                    MonitorFriendlyDeviceName = string.Empty,
                    MonitorDevicePath = string.Empty,
                };
                if (DisplayConfigGetDeviceInfo(ref tgt) != 0)
                    continue;

                map[src.ViewGdiDeviceName] = new ConfigTargetInfo(
                    tgt.MonitorFriendlyDeviceName ?? string.Empty,
                    tgt.MonitorDevicePath ?? string.Empty,
                    tgt.OutputTechnology);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] QueryDisplayConfig failed: {ex.Message}");
        }
        return map;
    }

    internal static string NormalizeInstanceKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal))
            s = s[4..];
        var ifaceIdx = s.IndexOf("#{", StringComparison.Ordinal);
        if (ifaceIdx >= 0)
            s = s[..ifaceIdx];
        s = s.Replace('#', '\\');
        var lastUnderscore = s.LastIndexOf('_');
        if (lastUnderscore > 0 && lastUnderscore == s.Length - 2 && char.IsDigit(s[^1]))
            s = s[..lastUnderscore];
        return s.Trim('\\').ToUpperInvariant();
    }

    private static bool InstanceKeysMatch(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static List<(string InstanceName, byte Percent)> ReadWmiBrightness()
    {
        var list = new List<(string, byte)>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (item["InstanceName"] is string name && item["CurrentBrightness"] is not null)
                        list.Add((name, Convert.ToByte(item["CurrentBrightness"])));
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] ReadWmiBrightness failed: {ex.Message}");
        }
        return list;
    }

    private static List<string> ReadWmiBrightnessMethodInstances()
    {
        var list = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName FROM WmiMonitorBrightnessMethods");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (item["InstanceName"] is string name)
                        list.Add(name);
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] ReadWmiBrightnessMethodInstances failed: {ex.Message}");
        }
        return list;
    }

    private static Dictionary<string, string> ReadWmiFriendlyNames()
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, UserFriendlyName FROM WmiMonitorID");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (item["InstanceName"] is not string instanceName) continue;
                    if (item["UserFriendlyName"] is ushort[] chars)
                    {
                        var text = new string(chars.TakeWhile(c => c != 0).Select(c => (char)c).ToArray()).Trim();
                        if (!string.IsNullOrWhiteSpace(text))
                            dict[NormalizeInstanceKey(instanceName)] = text;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] ReadWmiFriendlyNames failed: {ex.Message}");
        }
        return dict;
    }

    private static List<WmiMonitor> GetWmiBrightnessObjects()
    {
        var list = new List<WmiMonitor>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (ManagementObject item in searcher.Get())
                list.Add(new WmiMonitor(item));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] GetWmiBrightnessObjects failed: {ex.Message}");
        }
        return list;
    }

    private static byte? FindWmiBrightness(string normalizedKey, List<(string InstanceName, byte Percent)> readings)
    {
        foreach (var (instanceName, percent) in readings)
        {
            if (InstanceKeysMatch(normalizedKey, NormalizeInstanceKey(instanceName)))
                return percent;
        }
        return null;
    }

    private static bool TrySetWmi(WmiMonitor monitor, byte percent)
    {
        try
        {
            using var input = monitor.Object.GetMethodParameters("WmiSetBrightness");
            input["Timeout"] = 0u;
            input["Brightness"] = percent;
            using var output = monitor.Object.InvokeMethod("WmiSetBrightness", input, null);
            return output is null || output["ReturnValue"] is null || Convert.ToUInt32(output["ReturnValue"]) == 0;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] WmiSetBrightness failed for {monitor.InstanceName}: {ex.Message}");
            return false;
        }
    }

    private MonitorState ReadDdcDisplay(
        DisplayInfo display,
        string name,
        bool isInternal,
        Func<string, string, bool>? shouldReadFeature,
        bool forceProbeCapabilities,
        bool probeCapabilities)
    {
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(display.MonitorHandle, out var count) || count == 0)
        {
            return new MonitorState(display.Id, name, 0, false, BrightnessBackend.None, isInternal, display.IsPrimary, hasDdc: false, []);
        }

        var physicalMonitors = new PhysicalMonitor[count];
        if (!GetPhysicalMonitorsFromHMONITOR(display.MonitorHandle, count, physicalMonitors))
        {
            return new MonitorState(display.Id, name, 0, false, BrightnessBackend.None, isInternal, display.IsPrimary, hasDdc: false, []);
        }

        try
        {
            foreach (var physical in physicalMonitors)
            {
                var features = new List<DisplayFeatureState>();
                byte brightnessPercent = 0;
                var brightnessSupported = false;
                var backend = BrightnessBackend.None;

                var preferredBackend = s_ddcBrightnessCache.TryGetValue(display.Id, out var cachedRange)
                    ? cachedRange.Backend
                    : BrightnessBackend.None;
                if (TryReadBrightnessFromPhysical(physical.Handle, preferredBackend, out var percent, out var readBackend, out var bMin, out var bMax))
                {
                    brightnessPercent = percent;
                    brightnessSupported = true;
                    backend = readBackend;
                    s_ddcBrightnessCache[display.Id] = new CachedBrightnessRange(bMin, bMax, readBackend);
                    features.Add(new DisplayFeatureState
                    {
                        Definition = DisplayFeatureCatalog.Brightness,
                        CurrentValue = percent,
                        MinValue = 0,
                        MaxValue = 100,
                        HasValue = true,
                    });
                }
                else
                {
                    s_ddcBrightnessCache.Remove(display.Id);
                }

                var hasExisting = s_ddcCapsCache.TryGetValue(display.Id, out var cachedCaps);
                var needsEmptyRetry = cachedCaps is not null &&
                    cachedCaps.VcpFeatures.Count == 0 &&
                    (cachedCaps.HasDdc || brightnessSupported) &&
                    DateTimeOffset.UtcNow - cachedCaps.LastProbeUtc >= EmptyCapsRetryInterval;
                if (forceProbeCapabilities || (probeCapabilities && (!hasExisting || cachedCaps is null || needsEmptyRetry)))
                {
                    var vcpMap = ReadDdcCapabilitiesMap(physical.Handle, out var hasCaps);
                    var effectiveHasDdc = hasCaps || brightnessSupported;
                    if (vcpMap.Count > 0 || cachedCaps is null || cachedCaps.VcpFeatures.Count == 0)
                    {
                        cachedCaps = new CachedDdcCapabilities(effectiveHasDdc, vcpMap, DateTimeOffset.UtcNow);
                        s_ddcCapsCache[display.Id] = cachedCaps;
                    }
                }

                if (cachedCaps is not null)
                {
                    var hasCapsTable = cachedCaps.VcpFeatures.Count > 0;
                    foreach (var def in DisplayFeatureCatalog.AllDdcFeatures)
                    {
                        if (def.Key == DisplayFeatureCatalog.BrightnessKey || def.VcpCode is null)
                            continue;

                        var vcpCode = def.VcpCode.Value;
                        IReadOnlyList<uint>? advertisedValues = null;
                        var advertised = cachedCaps.VcpFeatures.TryGetValue(vcpCode, out advertisedValues);

                        if (!advertised)
                        {
                            // If a display didn't return a VCP capability list, still check high-level contrast.
                            if (!hasCapsTable && def.Key == DisplayFeatureCatalog.ContrastKey &&
                                GetMonitorContrast(physical.Handle, out var cMin, out var cCur, out var cMax) && cMax > cMin)
                            {
                                features.Add(new DisplayFeatureState
                                {
                                    Definition = def,
                                    CurrentValue = cCur,
                                    MinValue = cMin,
                                    MaxValue = cMax,
                                    HasValue = true,
                                });
                            }
                            continue;
                        }

                        var options = DisplayFeatureCatalog.BuildOptions(def, advertisedValues);
                        if (def.Kind == DisplayControlKind.Choice && options.Count == 0)
                            continue;

                        var state = new DisplayFeatureState
                        {
                            Definition = def,
                            MinValue = 0,
                            MaxValue = 100,
                            HasValue = false,
                            Options = options,
                        };

                        var shouldRead = shouldReadFeature?.Invoke(display.Id, def.Key) ?? false;
                        if (shouldRead)
                            PopulateDdcFeatureValue(physical.Handle, state);

                        features.Add(state);
                    }
                }

                features.Sort((a, b) => a.Definition.Order.CompareTo(b.Definition.Order));
                var hasDdc = (cachedCaps?.HasDdc ?? false) || brightnessSupported || features.Count > 0;

                if (hasDdc || features.Count > 0)
                {
                    return new MonitorState(
                        display.Id,
                        name,
                        brightnessPercent,
                        brightnessSupported,
                        backend,
                        isInternal,
                        display.IsPrimary,
                        hasDdc,
                        features);
                }
            }

            return new MonitorState(display.Id, name, 0, false, BrightnessBackend.None, isInternal, display.IsPrimary, hasDdc: false, []);
        }
        finally
        {
            foreach (var physical in physicalMonitors)
                DestroyPhysicalMonitor(physical.Handle);
        }
    }

    private static Dictionary<byte, IReadOnlyList<uint>> ReadDdcCapabilitiesMap(IntPtr handle, out bool hasDdc)
    {
        hasDdc = false;
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (!GetCapabilitiesStringLength(handle, out var length) || length == 0 || length >= 16384)
                    break;

                var buffer = new StringBuilder((int)length + 32);
                if (CapabilitiesRequestAndCapabilitiesReply(handle, buffer, (uint)buffer.Capacity))
                {
                    var capsText = buffer.ToString();
                    var parsed = DdcCapabilitiesParser.ParseVcpFeatures(capsText);
                    if (parsed.Count > 0)
                    {
                        hasDdc = true;
                        return parsed;
                    }
                    if (!string.IsNullOrWhiteSpace(capsText))
                        hasDdc = true;
                }

                if (attempt == 0)
                    Thread.Sleep(150);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DisplayControl] Capabilities read failed: {ex.Message}");
        }

        if (GetMonitorCapabilities(handle, out var caps, out _) && caps != 0)
            hasDdc = true;

        return [];
    }

    private static bool TryReadBrightnessFromPhysical(
        IntPtr handle,
        BrightnessBackend preferredBackend,
        out byte percent,
        out BrightnessBackend backend,
        out uint minValue,
        out uint maxValue)
    {
        percent = 0;
        backend = BrightnessBackend.None;
        minValue = 0;
        maxValue = 100;

        // Avoid calling GetMonitorCapabilities here: on many monitors it reads the full DDC capabilities
        // string over I2C (~1.8s), even though GetMonitorBrightness / VCP 0x10 work directly (~60ms).
        if (preferredBackend == BrightnessBackend.DdcVcp)
        {
            if (GetVCPFeatureAndVCPFeatureReply(handle, VcpLuminance, out _, out var vcpCur, out var vcpMax) &&
                vcpMax > 0)
            {
                percent = ToPercent(vcpCur, 0, vcpMax);
                backend = BrightnessBackend.DdcVcp;
                minValue = 0;
                maxValue = vcpMax;
                return true;
            }
        }

        if (GetMonitorBrightness(handle, out var min, out var current, out var max) && max > min)
        {
            percent = ToPercent(current, min, max);
            backend = BrightnessBackend.DdcHighLevel;
            minValue = min;
            maxValue = max;
            return true;
        }

        if (preferredBackend != BrightnessBackend.DdcVcp &&
            GetVCPFeatureAndVCPFeatureReply(handle, VcpLuminance, out _, out var fallbackCur, out var fallbackMax) &&
            fallbackMax > 0)
        {
            percent = ToPercent(fallbackCur, 0, fallbackMax);
            backend = BrightnessBackend.DdcVcp;
            minValue = 0;
            maxValue = fallbackMax;
            return true;
        }

        return false;
    }

    private static void PopulateDdcFeatureValue(IntPtr handle, DisplayFeatureState state)
    {
        var def = state.Definition;
        if (def.VcpCode is null) return;

        if (def.Key == DisplayFeatureCatalog.ContrastKey &&
            GetMonitorContrast(handle, out var cMin, out var cCur, out var cMax) && cMax > cMin)
        {
            state.MinValue = cMin;
            state.MaxValue = cMax;
            state.CurrentValue = cCur;
            state.HasValue = true;
            return;
        }

        if (GetVCPFeatureAndVCPFeatureReply(handle, def.VcpCode.Value, out _, out var cur, out var max))
        {
            state.MinValue = 0;
            state.MaxValue = max > 0 ? max : 100;
            state.CurrentValue = cur;
            state.HasValue = true;
        }
    }

    private static List<(string Label, bool Success)> TrySetDdcFeatures(
        string monitorId,
        IntPtr hMonitor,
        string monitorName,
        List<(string FeatureKey, uint Value)> targets)
    {
        var results = new List<(string, bool)>(targets.Count);
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out var count) || count == 0)
        {
            foreach (var t in targets)
                results.Add((FormatTargetLabel(monitorName, t.FeatureKey), false));
            return results;
        }

        var physicalMonitors = new PhysicalMonitor[count];
        if (!GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicalMonitors))
        {
            foreach (var t in targets)
                results.Add((FormatTargetLabel(monitorName, t.FeatureKey), false));
            return results;
        }

        try
        {
            foreach (var (featureKey, value) in targets)
            {
                var ok = false;
                foreach (var physical in physicalMonitors)
                {
                    if (TrySetSingleDdcFeature(monitorId, physical.Handle, featureKey, value))
                    {
                        ok = true;
                        break;
                    }
                }
                results.Add((FormatTargetLabel(monitorName, featureKey), ok));
            }
            return results;
        }
        finally
        {
            foreach (var physical in physicalMonitors)
                DestroyPhysicalMonitor(physical.Handle);
        }
    }

    private static bool TrySetSingleDdcFeature(string monitorId, IntPtr handle, string featureKey, uint value)
    {
        if (string.Equals(featureKey, DisplayFeatureCatalog.BrightnessKey, StringComparison.OrdinalIgnoreCase))
        {
            var percent = (byte)Math.Clamp(value, 0u, 100u);

            // Fast path: skip an extra DDC read when the monitor's range and backend are already cached.
            if (s_ddcBrightnessCache.TryGetValue(monitorId, out var cached) && cached.Max > cached.Min)
            {
                var raw = (uint)Math.Clamp(Math.Round(cached.Min + (cached.Max - cached.Min) * percent / 100.0), cached.Min, cached.Max);
                if (cached.Backend == BrightnessBackend.DdcHighLevel && SetMonitorBrightness(handle, raw))
                    return true;
                if (cached.Backend == BrightnessBackend.DdcVcp && SetVCPFeature(handle, VcpLuminance, raw))
                    return true;
                s_ddcBrightnessCache.Remove(monitorId);
            }

            if (GetMonitorBrightness(handle, out var min, out _, out var max) && max > min)
            {
                var ddcValue = (uint)Math.Clamp(Math.Round(min + (max - min) * percent / 100.0), min, max);
                if (SetMonitorBrightness(handle, ddcValue))
                {
                    s_ddcBrightnessCache[monitorId] = new CachedBrightnessRange(min, max, BrightnessBackend.DdcHighLevel);
                    return true;
                }
            }

            if (GetVCPFeatureAndVCPFeatureReply(handle, VcpLuminance, out _, out _, out var vcpMax) && vcpMax > 0)
            {
                var vcpValue = (uint)Math.Clamp(Math.Round(vcpMax * percent / 100.0), 0, vcpMax);
                if (SetVCPFeature(handle, VcpLuminance, vcpValue))
                {
                    s_ddcBrightnessCache[monitorId] = new CachedBrightnessRange(0, vcpMax, BrightnessBackend.DdcVcp);
                    return true;
                }
            }
            return false;
        }

        if (string.Equals(featureKey, DisplayFeatureCatalog.ContrastKey, StringComparison.OrdinalIgnoreCase))
        {
            if (GetMonitorContrast(handle, out var cMin, out _, out var cMax) && cMax > cMin)
            {
                var contrastValue = Math.Clamp(value, cMin, cMax);
                if (SetMonitorContrast(handle, contrastValue))
                    return true;
            }
            return SetVCPFeature(handle, VcpContrast, value);
        }

        if (DisplayFeatureCatalog.ByKey.TryGetValue(featureKey, out var def) && def.VcpCode is not null)
            return SetVCPFeature(handle, def.VcpCode.Value, value);

        return false;
    }

    private static string FormatTargetLabel(string monitorName, string featureKey)
    {
        if (string.Equals(featureKey, DisplayFeatureCatalog.BrightnessKey, StringComparison.OrdinalIgnoreCase))
            return monitorName;
        var label = DisplayFeatureCatalog.ByKey.TryGetValue(featureKey, out var def) ? def.Label : featureKey;
        return $"{monitorName} ({label})";
    }

    private static byte ToPercent(uint current, uint min, uint max) =>
        max <= min
            ? (byte)0
            : (byte)Math.Clamp((int)Math.Round((current - min) * 100.0 / (max - min)), 0, 100);

    public void Dispose() { }

    private static DisplayDevice NewDisplayDevice() => new()
    {
        Size = Marshal.SizeOf<DisplayDevice>(),
        DeviceName = string.Empty,
        DeviceString = string.Empty,
        DeviceId = string.Empty,
        DeviceKey = string.Empty,
    };

    private static MonitorInfoEx NewMonitorInfo() => new()
    {
        Size = Marshal.SizeOf<MonitorInfoEx>(),
        DeviceName = string.Empty,
    };

    private sealed record ConfigTargetInfo(string FriendlyName, string DevicePath, uint OutputTechnology);
    private sealed record DisplayInfo(
        string Id,
        string GdiDeviceName,
        string NormalizedKey,
        string FriendlyName,
        string FallbackDeviceString,
        uint OutputTechnology,
        bool IsPrimary,
        int BoundsLeft,
        int BoundsTop,
        IntPtr MonitorHandle);

    private sealed record WmiMonitor(ManagementObject Object)
    {
        public string InstanceName => Convert.ToString(Object["InstanceName"]) ?? string.Empty;
        public void Dispose() => Object.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Luid { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayConfigRational { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)] public bool TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo SourceInfo;
        public DisplayConfigPathTargetInfo TargetInfo;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)] public byte[] Padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public int Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigTargetDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string MonitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string MonitorDevicePath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice displayDevice, uint flags);
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DisplayConfigPathInfo[] pathArray, ref uint numModeInfoArrayElements, [Out] DisplayConfigModeInfo[] modeInfoArray, IntPtr currentTopologyId);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigSourceDeviceName requestPacket);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigTargetDeviceName requestPacket);

    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] PhysicalMonitor[] physicalMonitors);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool DestroyPhysicalMonitor(IntPtr physical);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetMonitorCapabilities(IntPtr physical, out uint capabilities, out uint colorTemperatures);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetCapabilitiesStringLength(IntPtr physical, out uint capabilitiesStringLengthInCharacters);
    [DllImport("dxva2.dll", CharSet = CharSet.Ansi, SetLastError = true)] private static extern bool CapabilitiesRequestAndCapabilitiesReply(IntPtr physical, StringBuilder asciiCapabilitiesString, uint capabilitiesStringLengthInCharacters);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetMonitorBrightness(IntPtr physical, out uint minimum, out uint current, out uint maximum);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool SetMonitorBrightness(IntPtr physical, uint brightness);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetMonitorContrast(IntPtr physical, out uint minimum, out uint current, out uint maximum);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool SetMonitorContrast(IntPtr physical, uint contrast);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr physical, byte vcpCode, out uint vcpType, out uint currentValue, out uint maxValue);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool SetVCPFeature(IntPtr physical, byte vcpCode, uint newValue);
}
