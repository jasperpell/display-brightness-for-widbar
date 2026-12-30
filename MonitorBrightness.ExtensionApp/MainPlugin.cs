using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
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
using WidBar.SDK;

namespace MonitorBrightness.ExtensionApp;

public sealed class MainPlugin : WidgetPluginBase, IConfigurableWidgetPlugin, IWidgetFlyoutLifecycle
{
    private readonly MonitorBrightnessService _service = new();
    private readonly ObservableCollection<MonitorState> _monitors = [];
    private readonly Dictionary<string, MonitorRowElements> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _writeLock = new();
    private readonly Dictionary<string, byte> _pendingWrites = new(StringComparer.OrdinalIgnoreCase);

    private Settings _settings = new();
    private DispatcherQueue? _dispatcher;
    private Grid? _previewRoot;
    private StackPanel? _previewItemsPanel;
    private readonly Dictionary<string, TextBlock> _previewValueTexts = new(StringComparer.OrdinalIgnoreCase);
    private TextBlock? _linkedPreviewValueText;
    private string _previewStructureKey = string.Empty;
    private StackPanel? _monitorList;
    private TextBlock? _connectedCountText;
    private ToggleButton? _linkButton;
    private TextBlock? _statusText;
    private StackPanel? _sharedPanel;
    private Slider? _sharedSlider;
    private TextBlock? _sharedValueText;
    private TextBlock? _sharedHintText;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _settleTimer;
    private bool _refreshing;
    private bool _updatingControls;
    private bool _disposed;
    private bool _writerRunning;
    private bool _hasReadOnce;
    private bool _suppressInitialFocus;
    private int _lastPreviewWidth;
    private string _rowStructureKey = string.Empty;
    private DateTimeOffset _lastUserChangeUtc = DateTimeOffset.MinValue;
    private int _changeGeneration;

    public override string Id => "com.codex.monitorbrightness";
    public override string Name => "Display Brightness";
    public override int PreviewLogicalWidth => ComputePreviewWidth();
    public override int FlyoutWidth => 390;
    public override int FlyoutHeight => 190;

    private sealed class Settings
    {
        public bool LinkMonitors { get; set; }

        public static Settings FromJson(string? json)
        {
            try
            {
                return string.IsNullOrWhiteSpace(json)
                    ? new Settings()
                    : JsonSerializer.Deserialize<Settings>(json) ?? new Settings();
            }
            catch
            {
                return new Settings();
            }
        }

        public string ToJson() => JsonSerializer.Serialize(this);
    }

    private sealed class MonitorRowElements
    {
        public required TextBlock NameText { get; init; }
        public required TextBlock ValueText { get; init; }
        public Slider? Slider { get; init; }
    }

    public override async Task InitializeAsync(IWidgetContext context)
    {
        await base.InitializeAsync(context);
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        var hasExplicit = !string.IsNullOrWhiteSpace(context.SettingsJson) && context.SettingsJson.Trim() != "{}";
        _settings = hasExplicit
            ? Settings.FromJson(context.SettingsJson)
            : LoadLocalState();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        _pollTimer.Tick += OnPoll;
        _pollTimer.Start();

        _settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _settleTimer.Tick += OnSettleTick;

        await RefreshAsync();
    }

    public override UIElement? CreatePreviewContent()
    {
        _previewItemsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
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

        var supported = _monitors.Where(m => m.Supported).ToArray();
        if (supported.Length == 0 || _previewItemsPanel is null) return;

        if (_settings.LinkMonitors)
        {
            var current = GetLinkedDisplayPercent(supported);
            var requested = (byte)Math.Clamp(current + change, 0, 100);
            foreach (var monitor in supported)
                monitor.Percent = requested;
            UpdateMonitorRowsInPlace();
            UpdateSharedPanel();

            UpdatePreview();
            QueueBrightnessWrites(supported.Select(m => m.Id), requested);
            e.Handled = true;
            return;
        }

        var point = e.GetCurrentPoint(_previewRoot).Position;
        MonitorState? target = null;
        foreach (var monitor in supported)
        {
            if (_previewValueTexts.TryGetValue(monitor.Id, out var valueText) &&
                valueText.TransformToVisual(_previewRoot).TransformBounds(new Windows.Foundation.Rect(0, 0, valueText.ActualWidth, valueText.ActualHeight)).Contains(point))
            {
                target = monitor;
                break;
            }
        }
        if (target is null) return;

        var requestedSingle = (byte)Math.Clamp(target.Percent + change, 0, 100);
        target.Percent = requestedSingle;
        UpdateMonitorRowsInPlace();
        UpdateSharedPanel();

        UpdatePreview();
        QueueBrightnessWrites([target.Id], requestedSingle);
        e.Handled = true;
    }

    public override UIElement? CreateFlyoutContent()
    {
        _monitorList = new StackPanel { Spacing = 8 };
        _statusText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
        _statusText.TextWrapping = TextWrapping.Wrap;
        _statusText.Visibility = Visibility.Collapsed;

        _sharedValueText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
        _sharedValueText.TextWrapping = TextWrapping.NoWrap;
        _sharedValueText.VerticalAlignment = VerticalAlignment.Center;
        _sharedValueText.Margin = new Thickness(8, 0, 0, 0);
        Typography.SetNumeralAlignment(_sharedValueText, FontNumeralAlignment.Tabular);

        _sharedHintText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
        _sharedHintText.TextWrapping = TextWrapping.Wrap;
        _sharedHintText.Visibility = Visibility.Collapsed;

        _sharedSlider = new Slider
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

        var sharedHeading = new Grid();
        sharedHeading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sharedHeading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        sharedHeading.Children.Add(sharedLabel);
        Grid.SetColumn(_sharedValueText, 1);
        sharedHeading.Children.Add(_sharedValueText);

        _sharedPanel = new StackPanel
        {
            Spacing = 0,
            Visibility = Visibility.Collapsed,
            Children = { sharedHeading, CreateSliderRow(_sharedSlider), _sharedHintText },
        };

        var body = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(20, 0, 20, 4),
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

        _connectedCountText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
        _connectedCountText.Text = FormatConnectedCount();
        _connectedCountText.TextWrapping = TextWrapping.NoWrap;

        var title = CreateThemedTextBlock("SubtitleTextBlockStyle");
        title.Text = Name;
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;

        _linkButton = CreateLinkButton();

        var header = new StackPanel
        {
            Spacing = 0,
            Margin = new Thickness(20, 12, 76, 12),
            Children = { title, _connectedCountText },
        };

        // Keep the link button in the header container ahead of scroll so Tab and reading order match visual layout.
        var headerRow = new Grid();
        headerRow.Children.Add(header);
        headerRow.Children.Add(_linkButton);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(headerRow);
        root.Children.Add(scroll);

        _suppressInitialFocus = true;
        root.GettingFocus += OnFlyoutGettingFocus;
        root.KeyDown += (_, _) => _suppressInitialFocus = false;
        root.PointerPressed += (_, _) => _suppressInitialFocus = false;

        SyncMonitorUi(forceRebuild: true);
        return root;
    }

    public UIElement? CreateSettingsContent(IWidgetSettingsContext context)
    {
        var initial = !string.IsNullOrWhiteSpace(context.SettingsJson) && context.SettingsJson.Trim() != "{}"
            ? Settings.FromJson(context.SettingsJson)
            : new Settings { LinkMonitors = _settings.LinkMonitors };
        var toggle = new ToggleSwitch
        {
            Header = "Link displays",
            OnContent = "On",
            OffContent = "Off",
            IsOn = initial.LinkMonitors,
        };
        var hint = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
        hint.Text = "When turned on, current brightness levels stay unchanged until you move the shared slider.";
        hint.TextWrapping = TextWrapping.Wrap;
        toggle.Toggled += (_, _) =>
        {
            initial.LinkMonitors = toggle.IsOn;
            context.SaveSettings(initial.ToJson());
            context.RequestPreviewRefresh();
        };
        return new StackPanel { Spacing = 8, Children = { toggle, hint } };
    }

    public override void OnSettingsDraftChanged(string settingsJson)
    {
        var next = string.IsNullOrWhiteSpace(settingsJson) || settingsJson.Trim() == "{}"
            ? LoadLocalState()
            : Settings.FromJson(settingsJson);
        ApplyLinkMode(next.LinkMonitors, persistLocal: false);
    }

    public void OnFlyoutShown()
    {
        if (DateTimeOffset.UtcNow - _lastUserChangeUtc > TimeSpan.FromMilliseconds(800))
            _ = RefreshAsync();
    }

    public void OnFlyoutHidden()
    {
        _suppressInitialFocus = true;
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
        _pollTimer?.Stop();
        _pollTimer = null;
        _settleTimer?.Stop();
        _settleTimer = null;
        _service.Dispose();
        return ValueTask.CompletedTask;
    }

    private void ApplyLinkMode(bool linkEnabled, bool persistLocal)
    {
        var changed = _settings.LinkMonitors != linkEnabled;
        _settings.LinkMonitors = linkEnabled;

        if (persistLocal)
            SaveLocalState(_settings);

        if (changed)
            SyncMonitorUi(forceRebuild: true);
        UpdatePreview();
    }

    private async void OnPoll(object? sender, object e)
    {
        try
        {
            if (DateTimeOffset.UtcNow - _lastUserChangeUtc < TimeSpan.FromSeconds(1.5))
                return;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[MonitorBrightness] Poll failed: {ex.Message}");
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
            Trace.WriteLine($"[MonitorBrightness] Settle refresh failed: {ex.Message}");
        }
    }

    private async Task RefreshAsync()
    {
        if (_disposed || _refreshing) return;
        _refreshing = true;
        var startGeneration = _changeGeneration;
        try
        {
            var states = await Task.Run(_service.ReadAll);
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
            Trace.WriteLine($"[MonitorBrightness] Refresh failed: {ex.Message}");
            if (_statusText is not null)
            {
                _statusText.Text = $"Could not read display brightness: {ex.Message}";
                _statusText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    private string BuildRowStructureKey()
    {
        var items = string.Join("|", _monitors.Select(m => $"{m.Id}:{m.Name}:{m.Supported}"));
        return $"{_settings.LinkMonitors}::{items}";
    }

    private void SyncMonitorUi(bool forceRebuild)
    {
        if (_monitorList is null) return;
        var nextKey = BuildRowStructureKey();
        if (forceRebuild || !string.Equals(_rowStructureKey, nextKey, StringComparison.Ordinal))
        {
            _rowStructureKey = nextKey;
            RebuildMonitorRows();
        }
        else
        {
            UpdateMonitorRowsInPlace();
        }
        if (_connectedCountText is not null)
            _connectedCountText.Text = FormatConnectedCount();
        UpdateLinkButtonState();
        UpdateSharedPanel();
        UpdateStatus();
    }

    private ToggleButton CreateLinkButton()
    {
        var icon = CreateSymbolIcon("\uE71B", 13);
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

        // Match WidBar SDK's FlyoutHostWindow settings button geometry and default Fluent styling.
        var button = new ToggleButton
        {
            Padding = new Thickness(6),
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

            if (_settings.LinkMonitors)
            {
                _monitorList.Visibility = Visibility.Collapsed;
                return;
            }

            _monitorList.Visibility = Visibility.Visible;

            foreach (var monitor in _monitors)
            {
                // Slider already carries 14px built-in top/bottom margin around its 4px track.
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

                var value = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorSecondaryBrush");
                value.Text = FormatMonitorValue(monitor);
                value.TextWrapping = TextWrapping.NoWrap;
                value.VerticalAlignment = VerticalAlignment.Center;
                value.Margin = new Thickness(8, 0, 0, 0);
                Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);

                Grid.SetColumn(value, 1);
                heading.Children.Add(name);
                heading.Children.Add(value);
                row.Children.Add(heading);

                Slider? slider = null;
                if (monitor.Supported)
                {
                    slider = new Slider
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
                    row.Children.Add(CreateSliderRow(slider));
                }

                _rows[monitor.Id] = new MonitorRowElements
                {
                    NameText = name,
                    ValueText = value,
                    Slider = slider,
                };
                _monitorList.Children.Add(row);
            }
        }
        finally
        {
            _updatingControls = false;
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
                row.ValueText.Text = FormatMonitorValue(monitor);
                if (row.Slider is not null && Math.Abs(row.Slider.Value - monitor.Percent) >= 0.5)
                    row.Slider.Value = monitor.Percent;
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

        var supported = _monitors.Where(m => m.Supported).ToArray();
        if (!_settings.LinkMonitors || supported.Length == 0)
        {
            _sharedPanel.Visibility = Visibility.Collapsed;
            return;
        }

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
        monitor.Percent = requested;
        if (_rows.TryGetValue(monitor.Id, out var row))
            row.ValueText.Text = FormatMonitorValue(monitor);

        UpdatePreview();
        QueueBrightnessWrites([monitor.Id], requested);
    }

    private void OnSharedSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingControls || _disposed) return;
        var supported = _monitors.Where(m => m.Supported).ToArray();
        if (supported.Length == 0) return;

        var requested = (byte)Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        foreach (var target in supported)
            target.Percent = requested;

        if (_sharedValueText is not null) _sharedValueText.Text = $"{requested}%";
        if (_sharedHintText is not null) _sharedHintText.Visibility = Visibility.Collapsed;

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
                _pendingWrites[id] = percent;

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
            Dictionary<string, byte> batch;
            lock (_writeLock)
            {
                if (_pendingWrites.Count == 0)
                {
                    _writerRunning = false;
                    return;
                }
                batch = new Dictionary<string, byte>(_pendingWrites, StringComparer.OrdinalIgnoreCase);
                _pendingWrites.Clear();
            }

            IReadOnlyList<(string Name, bool Success)> results;
            try
            {
                results = await Task.Run(() => _service.SetBrightness(batch));
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[MonitorBrightness] Write failed: {ex.Message}");
                results = batch.Keys.Select(id => (id, false)).ToArray();
            }

            if (_disposed) return;

            var failed = results.Where(r => !r.Success).Select(r => r.Name).ToArray();
            if (failed.Length > 0)
            {
                _dispatcher?.TryEnqueue(() =>
                {
                    if (_statusText is not null)
                    {
                        _statusText.Text = $"Could not update: {string.Join(", ", failed)}.";
                        _statusText.Visibility = Visibility.Visible;
                    }
                });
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

    private string FormatConnectedCount() => $"Connected: {_monitors.Count}";

    private static string FormatMonitorValue(MonitorState monitor) =>
        monitor.Supported ? $"{monitor.Percent}%" : "Unsupported";

    private void UpdateStatus()
    {
        if (_statusText is null) return;
        var unsupported = _monitors.Where(m => !m.Supported).Select(m => m.Name).ToArray();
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
    }

    private int ComputePreviewWidth()
    {
        var supported = _monitors.Where(m => m.Supported).ToArray();
        if (supported.Length <= 0) return _monitors.Count == 0 ? 124 : 156;
        if (_settings.LinkMonitors)
        {
            var allSame = supported.All(m => m.Percent == supported[0].Percent);
            return allSame ? 82 : 96;
        }
        // Keep the runtime width within the 260px width declared in the project metadata.
        return Math.Clamp(20 + supported.Length * 62 + (supported.Length - 1) * 14, 82, 260);
    }

    private static byte GetLinkedDisplayPercent(MonitorState[] supported) =>
        supported.All(m => m.Percent == supported[0].Percent)
            ? supported[0].Percent
            : (byte)Math.Clamp((int)Math.Round(supported.Average(m => m.Percent)), 0, 100);

    private static string FormatLinkedStatus(MonitorState[] supported) =>
        supported.All(m => m.Percent == supported[0].Percent)
            ? $"{supported[0].Percent}%"
            : "Mixed";

    private static int GetWheelBrightnessChange(int delta)
    {
        if (delta == 0) return 0;
        var steps = Math.Max(1, Math.Abs(delta) / 120);
        return Math.Sign(delta) * steps * 2;
    }

    private void OnSliderPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _updatingControls || sender is not Slider slider || !slider.IsEnabled) return;

        var delta = e.GetCurrentPoint(slider).Properties.MouseWheelDelta;
        var change = GetWheelBrightnessChange(delta);
        if (change == 0) return;

        var next = Math.Clamp(slider.Value + change, slider.Minimum, slider.Maximum);
        if (Math.Abs(next - slider.Value) >= 0.001)
            slider.Value = next;

        e.Handled = true;
    }

    private UIElement CreateSliderRow(Slider slider)
    {
        var icon = CreateSymbolIcon("\uE706", 16, "TextFillColorSecondaryBrush");
        icon.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

        slider.VerticalAlignment = VerticalAlignment.Center;
        slider.PointerWheelChanged += OnSliderPointerWheelChanged;

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(icon);
        Grid.SetColumn(slider, 1);
        grid.Children.Add(slider);
        return grid;
    }

    private UIElement CreatePreviewItem(string glyph, string text, out TextBlock valueText)
    {
        var icon = CreateSymbolIcon(glyph, 15, "TextFillColorPrimaryBrush");
        icon.VerticalAlignment = VerticalAlignment.Center;

        valueText = CreateThemedTextBlock("CaptionTextBlockStyle", "TextFillColorPrimaryBrush");
        valueText.Text = text;
        valueText.FontSize = 13;
        valueText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        valueText.TextWrapping = TextWrapping.NoWrap;
        valueText.TextTrimming = TextTrimming.CharacterEllipsis;
        valueText.VerticalAlignment = VerticalAlignment.Center;
        valueText.LineHeight = 16;

        var item = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        item.Children.Add(icon);
        item.Children.Add(valueText);
        return item;
    }

    private void SyncPreviewItems()
    {
        if (_previewItemsPanel is null) return;

        var supported = _monitors.Where(m => m.Supported).ToArray();
        var nextKey = supported.Length == 0
            ? $"empty:{_monitors.Count == 0}"
            : _settings.LinkMonitors
                ? "linked"
                : string.Join("|", supported.Select(m => m.Id));

        if (!string.Equals(_previewStructureKey, nextKey, StringComparison.Ordinal))
        {
            _previewStructureKey = nextKey;
            _previewValueTexts.Clear();
            _linkedPreviewValueText = null;
            _previewItemsPanel.Children.Clear();

            if (supported.Length == 0)
            {
                var label = _monitors.Count == 0 ? "Brightness" : "Unavailable";
                _previewItemsPanel.Children.Add(CreatePreviewItem("\uE706", label, out _));
                return;
            }

            if (_settings.LinkMonitors)
            {
                var item = CreatePreviewItem("\uE706", FormatLinkedStatus(supported), out var valueText);
                _linkedPreviewValueText = valueText;
                _previewItemsPanel.Children.Add(item);
                return;
            }

            foreach (var monitor in supported)
            {
                var item = CreatePreviewItem("\uE706", $"{monitor.Percent}%", out var valueText);
                _previewValueTexts[monitor.Id] = valueText;
                _previewItemsPanel.Children.Add(item);
            }
            return;
        }

        if (_settings.LinkMonitors)
        {
            if (_linkedPreviewValueText is not null)
                _linkedPreviewValueText.Text = FormatLinkedStatus(supported);
            return;
        }

        foreach (var monitor in supported)
        {
            if (_previewValueTexts.TryGetValue(monitor.Id, out var valueText))
                valueText.Text = $"{monitor.Percent}%";
        }
    }

    private void UpdatePreview()
    {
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
            ToolTipService.SetToolTip(_previewRoot, "Display Brightness");
            return;
        }
        var lines = _monitors.Select(m => $"{m.Name}: {FormatMonitorValue(m)}");
        ToolTipService.SetToolTip(_previewRoot, string.Join("\n", lines));
    }

    private string? LocalStatePath =>
        Context is null ? null : Path.Combine(Context.DataDirectory, "state.json");

    private Settings LoadLocalState()
    {
        try
        {
            var path = LocalStatePath;
            if (path is not null && File.Exists(path))
                return Settings.FromJson(File.ReadAllText(path));
        }
        catch { }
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
        catch { }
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
}

internal enum BrightnessBackend
{
    None,
    Wmi,
    DdcHighLevel,
    DdcVcp,
}

internal sealed class MonitorState(string id, string name, byte percent, bool supported, BrightnessBackend backend, bool isInternal)
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public byte Percent { get; set; } = percent;
    public bool Supported { get; } = supported;
    public BrightnessBackend Backend { get; } = backend;
    public bool IsInternal { get; } = isInternal;
}

internal sealed class MonitorBrightnessService : IDisposable
{
    private const uint EddGetDeviceInterfaceName = 0x00000001;
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const int DisplayConfigDeviceInfoGetSourceName = 1;
    private const int DisplayConfigDeviceInfoGetTargetName = 2;
    private const uint DisplayConfigOutputTechnologyInternal = 0x80000000;
    private const uint McCapsBrightness = 0x00000002;
    private const byte VcpLuminance = 0x10;
    private const uint MonitorInfoPrimary = 0x00000001;

    private readonly object _gate = new();

    public IReadOnlyList<MonitorState> ReadAll()
    {
        lock (_gate)
        {
            var wmiReadings = ReadWmiBrightness();
            var wmiMethodInstances = ReadWmiBrightnessMethodInstances();
            var wmiNames = ReadWmiFriendlyNames();
            var namedDisplays = ResolveAndSortDisplays(EnumerateDisplays(), wmiNames);
            var result = new List<MonitorState>(namedDisplays.Length);

            for (int i = 0; i < namedDisplays.Length; i++)
            {
                var (display, name) = namedDisplays[i];

                var wmiPercent = FindWmiBrightness(display.NormalizedKey, wmiReadings);
                var hasWmiMethod = wmiMethodInstances.Any(inst => InstanceKeysMatch(display.NormalizedKey, NormalizeInstanceKey(inst)));
                if (wmiPercent is not null && hasWmiMethod)
                {
                    result.Add(new MonitorState(display.Id, name, wmiPercent.Value, true, BrightnessBackend.Wmi,
                        display.OutputTechnology == DisplayConfigOutputTechnologyInternal));
                    continue;
                }

                if (TryReadDdc(display.MonitorHandle, out var percent, out var backend))
                {
                    result.Add(new MonitorState(display.Id, name, percent, true, backend,
                        display.OutputTechnology == DisplayConfigOutputTechnologyInternal));
                    continue;
                }

                result.Add(new MonitorState(display.Id, name, 0, false, BrightnessBackend.None,
                    display.OutputTechnology == DisplayConfigOutputTechnologyInternal));
            }

            return result;
        }
    }

    public IReadOnlyList<(string Name, bool Success)> SetBrightness(IReadOnlyDictionary<string, byte> targets)
    {
        lock (_gate)
        {
            var wmiNames = ReadWmiFriendlyNames();
            var namedDisplays = ResolveAndSortDisplays(EnumerateDisplays(), wmiNames);
            var wmiObjects = GetWmiBrightnessObjects();
            var results = new List<(string, bool)>();

            try
            {
                for (int i = 0; i < namedDisplays.Length; i++)
                {
                    var (display, name) = namedDisplays[i];
                    if (!targets.TryGetValue(display.Id, out var percent))
                        continue;
                    var wmiMonitor = wmiObjects.FirstOrDefault(item => InstanceKeysMatch(display.NormalizedKey, NormalizeInstanceKey(item.InstanceName)));
                    var ok = wmiMonitor is not null && TrySetWmi(wmiMonitor, percent);
                    if (!ok)
                        ok = TrySetDdc(display.MonitorHandle, percent);
                    results.Add((name, ok));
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
            Trace.WriteLine($"[MonitorBrightness] QueryDisplayConfig failed: {ex.Message}");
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
        catch { }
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
        catch { }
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
        catch { }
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
        catch { }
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
            Trace.WriteLine($"[MonitorBrightness] WmiSetBrightness failed for {monitor.InstanceName}: {ex.Message}");
            return false;
        }
    }

    private static bool TryReadDdc(IntPtr hMonitor, out byte percent, out BrightnessBackend backend)
    {
        percent = 0;
        backend = BrightnessBackend.None;
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out var count) || count == 0)
            return false;

        var physicalMonitors = new PhysicalMonitor[count];
        if (!GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicalMonitors))
            return false;

        try
        {
            foreach (var physical in physicalMonitors)
            {
                bool capsSupportBrightness = GetMonitorCapabilities(physical.Handle, out var caps, out _) && (caps & McCapsBrightness) != 0;
                if (GetMonitorBrightness(physical.Handle, out var min, out var current, out var max) && max > min)
                {
                    percent = ToPercent(current, min, max);
                    backend = BrightnessBackend.DdcHighLevel;
                    return true;
                }

                if (capsSupportBrightness &&
                    GetVCPFeatureAndVCPFeatureReply(physical.Handle, VcpLuminance, out _, out var vcpCur, out var vcpMax) &&
                    vcpMax > 0)
                {
                    percent = ToPercent(vcpCur, 0, vcpMax);
                    backend = BrightnessBackend.DdcVcp;
                    return true;
                }

                if (GetVCPFeatureAndVCPFeatureReply(physical.Handle, VcpLuminance, out _, out var fallbackCur, out var fallbackMax) &&
                    fallbackMax > 0)
                {
                    percent = ToPercent(fallbackCur, 0, fallbackMax);
                    backend = BrightnessBackend.DdcVcp;
                    return true;
                }
            }
            return false;
        }
        finally
        {
            foreach (var physical in physicalMonitors)
                DestroyPhysicalMonitor(physical.Handle);
        }
    }

    private static bool TrySetDdc(IntPtr hMonitor, byte percent)
    {
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out var count) || count == 0)
            return false;

        var physicalMonitors = new PhysicalMonitor[count];
        if (!GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicalMonitors))
            return false;

        try
        {
            foreach (var physical in physicalMonitors)
            {
                if (GetMonitorBrightness(physical.Handle, out var min, out _, out var max) && max > min)
                {
                    var ddcValue = (uint)Math.Clamp(Math.Round(min + (max - min) * percent / 100.0), min, max);
                    if (SetMonitorBrightness(physical.Handle, ddcValue))
                        return true;
                }

                if (GetVCPFeatureAndVCPFeatureReply(physical.Handle, VcpLuminance, out _, out _, out var vcpMax) && vcpMax > 0)
                {
                    var vcpValue = (uint)Math.Clamp(Math.Round(vcpMax * percent / 100.0), 0, vcpMax);
                    if (SetVCPFeature(physical.Handle, VcpLuminance, vcpValue))
                        return true;
                }
            }
            return false;
        }
        finally
        {
            foreach (var physical in physicalMonitors)
                DestroyPhysicalMonitor(physical.Handle);
        }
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
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetMonitorBrightness(IntPtr physical, out uint minimum, out uint current, out uint maximum);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool SetMonitorBrightness(IntPtr physical, uint brightness);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr physical, byte vcpCode, out uint vcpType, out uint currentValue, out uint maxValue);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool SetVCPFeature(IntPtr physical, byte vcpCode, uint newValue);
}
