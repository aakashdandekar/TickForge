using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TickForge.App.Rendering;
using TickForge.Core.Domain;
using TickForge.Core.Engine;
using TickForge.Core.Extensibility;
using TickForge.Core.Trading;
using TickForge.Vendors.Binance;

namespace TickForge.App.Shell;

public sealed class MainWindow : Window
{
    private readonly WorkspaceConfig _config;
    private readonly List<SymbolInfo> _symbols = new();
    private readonly TradingEmulator _emulator = new();
    private readonly MarketEngine _engine;
    private readonly LinkingManager _linking = new();
    private readonly HotkeysManager _hotkeys = new();
    private readonly SemaphoreSlim _feedLock = new(1, 1);

    private readonly SkiaChartControl _chart;
    private readonly SkiaTapeControl _tape;
    private readonly SkiaDomLadderControl _dom;

    private readonly TextBlock _statusText;
    private readonly TextBlock _pnlSummaryText;
    private readonly StackPanel _watchlistPanel;
    private readonly Dictionary<int, (Button Row, TextBlock Title, TextBlock Sub)> _watchlistRows = new();
    private readonly StackPanel _workingOrdersPanel;
    private readonly TextBlock _historyText;
    private readonly TextBlock _logText;

    private readonly ComboBox _modeBox;
    private readonly ComboBox _symbolBox;
    private readonly ComboBox _tfBox;
    private readonly ComboBox _styleBox;
    private readonly ComboBox _linkBox;
    private readonly ComboBox _orderTypeBox;
    private readonly ComboBox _domScaleBox;
    private readonly ComboBox _tapeFilterBox;
    private readonly CheckBox _domAutoCheck;
    private readonly CheckBox _emaCheck;
    private readonly CheckBox _vwapCheck;
    private readonly CheckBox _cvdCheck;

    private readonly NumericUpDown _qtyInput;
    private readonly NumericUpDown _priceInput;
    private readonly NumericUpDown _slInput;
    private readonly NumericUpDown _tpInput;
    private readonly Button _buyBtn;
    private readonly Button _sellBtn;
    private readonly DispatcherTimer _vsyncTimer;

    private readonly Dictionary<int, EmaIndicator> _emaBySym = new();
    private readonly Dictionary<int, VwapIndicator> _vwapBySym = new();
    private readonly Dictionary<int, CvdIndicator> _cvdBySym = new();
    private readonly List<string> _logScratch = new(64);
    private readonly List<SymbolInfo> _searchResults = new();

    private IVendor? _activeVendor;
    private CancellationTokenSource _feedCts = new();
    private int _currentSymbolId = 1;
    private TimeSpan _currentTf = TimeSpan.FromMinutes(1);
    private bool _suppressUiEvents;
    private string _lastWorkingSig = "";
    private string _lastHistoryText = "";
    private long _lastSecTimestampMs;
    private long _lastSecTicks;
    private long _ticksPerSec;

    public MainWindow(string initialMode, string initialSymbol)
    {
        string? configWarn = null;
        _config = WorkspaceConfig.Load(msg => configWarn = msg);
        if (!string.IsNullOrEmpty(initialMode))
            _config.Mode = initialMode.Equals("bybit", StringComparison.OrdinalIgnoreCase) ? "bybit" : "binance";

        if (!string.IsNullOrEmpty(initialSymbol) && BinanceVendor.IsValidTicker(initialSymbol))
        {
            _config.Ticker = initialSymbol;
            if (!_config.Symbols.Any(s => s.Equals(initialSymbol, StringComparison.OrdinalIgnoreCase)))
                _config.Symbols = [.. _config.Symbols, initialSymbol];
        }

        Title = "TickForge — Native Wayland .NET 10 Trading Workstation";
        Width = Math.Clamp(_config.WindowWidth, 960, 3840);
        Height = Math.Clamp(_config.WindowHeight, 640, 2160);
        Background = new SolidColorBrush(Color.Parse("#0B0F17"));

        _emulator.SetRiskSettings(_config.MaxPositionLots, _config.MaxDailyLoss);
        _currentTf = _config.TimeframeMinutes switch
        {
            5 => TimeSpan.FromMinutes(5),
            15 => TimeSpan.FromMinutes(15),
            60 => TimeSpan.FromMinutes(60),
            _ => TimeSpan.FromMinutes(1)
        };

        _engine = new MarketEngine(_emulator);
        if (configWarn is not null) _engine.Log(configWarn);
        int nextId = 1;
        foreach (string rawTicker in _config.Symbols.Where(BinanceVendor.IsValidTicker).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var sym = BuildDefaultSymbolInfo(nextId++, rawTicker.ToUpperInvariant());
            _symbols.Add(sym);
            AttachSymbolToEngine(sym);
        }

        var selectedSym = _symbols.FirstOrDefault(s => s.Ticker.Equals(_config.Ticker, StringComparison.OrdinalIgnoreCase)) ?? _symbols[0];
        _currentSymbolId = selectedSym.SymbolId;

        _chart = new SkiaChartControl(_engine, _currentSymbolId) { Style = _config.ChartStyle };
        _tape = new SkiaTapeControl(_engine, _currentSymbolId) { MinFilterQty = _config.MinTapeFilterSize };
        _dom = new SkiaDomLadderControl(_engine, _currentSymbolId)
        {
            TickGrouping = _config.DomTickGrouping,
            AutoCenter = _config.DomAutoCenter
        };
        _dom.SetOrderQtyProvider(ComputeOrderLots);
        _dom.SetBracketProvider(GetBracketConfig);

        // Row 1 controls: Vendor, Symbol, Add Symbol, TF, Chart Style, Link, Indicators, Status, Risk
        _modeBox = new ComboBox
        {
            Width = 132,
            ItemsSource = new[] { "Binance WS", "Bybit V5 WS" },
            SelectedIndex = _config.Mode.Equals("bybit", StringComparison.OrdinalIgnoreCase) ? 1 : 0
        };
        _symbolBox = new ComboBox
        {
            Width = 114,
            ItemsSource = _symbols.Select(s => s.Ticker).ToArray(),
            SelectedIndex = Math.Max(0, _symbols.FindIndex(s => s.SymbolId == _currentSymbolId))
        };
        var addSymBtn = BuildSymbolLookupButton();

        _tfBox = new ComboBox
        {
            Width = 68,
            ItemsSource = new[] { "1m", "5m", "15m", "1h" },
            SelectedIndex = _config.TimeframeMinutes switch { 5 => 1, 15 => 2, 60 => 3, _ => 0 }
        };
        _styleBox = new ComboBox
        {
            Width = 98,
            ItemsSource = new[] { "Candles", "Bars", "Footprint" },
            SelectedIndex = (int)_config.ChartStyle
        };
        _linkBox = new ComboBox
        {
            Width = 78,
            ItemsSource = Enum.GetNames<LinkGroup>(),
            SelectedIndex = (int)_config.LinkGroup
        };
        _linking.ActiveGroup = _config.LinkGroup;

        _emaCheck = new CheckBox { Content = "EMA", IsChecked = _config.ShowEma, VerticalAlignment = VerticalAlignment.Center };
        _vwapCheck = new CheckBox { Content = "VWAP", IsChecked = _config.ShowVwap, VerticalAlignment = VerticalAlignment.Center };
        _cvdCheck = new CheckBox { Content = "CVD", IsChecked = _config.ShowCvd, VerticalAlignment = VerticalAlignment.Center };

        _statusText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.LightGray,
            FontSize = 11.5,
            Margin = new Thickness(6, 0, 4, 0)
        };
        var riskBtn = BuildRiskSettingsButton();
        var reconnectBtn = MakeButton("Reconnect", "#334155", () => _ = RestartFeedAsync(vendorChanged: true));

        // Row 2 controls: Order Entry Ticket (Fixes clipped spinners via ShowButtonSpinner = false)
        _orderTypeBox = new ComboBox
        {
            Width = 72,
            ItemsSource = new[] { "Mkt", "Lmt", "Stp" },
            SelectedIndex = 0
        };
        _qtyInput = MakeCompactNumeric((decimal)_config.OrderQuantity, 0.0001m, 100_000m, 0.01m, "0.####", 80);
        _priceInput = MakeCompactNumeric(0m, 0m, 10_000_000m, 0.1m, "0.####", 90);
        _priceInput.IsEnabled = false;
        var midBtn = MakeButton("@Mid", "#1E293B", FillPriceFromMid);
        midBtn.Padding = new Thickness(6, 3);
        _slInput = MakeCompactNumeric(_config.SlTicks, 0m, 50_000m, 1m, "0", 62);
        _tpInput = MakeCompactNumeric(_config.TpTicks, 0m, 50_000m, 1m, "0", 62);

        _buyBtn = MakeButton("Buy Mkt", "#15803D", () => PlaceTicketOrder(Side.Buy));
        _sellBtn = MakeButton("Sell Mkt", "#B91C1C", () => PlaceTicketOrder(Side.Sell));
        var reverseBtn = MakeButton("Reverse", "#0369A1", ReverseCurrent);
        var beBtn = MakeButton("SL->BE", "#475569", MoveStopBreakeven);
        var cancelBtn = MakeButton("Cancel All", "#334155", () => { _emulator.CancelAllOrders(); _engine.MarkDirty(DirtyFlags.Orders); });
        var flattenBtn = MakeButton("Flatten", "#991B1B", FlattenCurrent);

        var marketBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(8, 5, 8, 2),
            Children =
            {
                _modeBox, _symbolBox, addSymBtn, _tfBox, _styleBox, _linkBox,
                _emaCheck, _vwapCheck, _cvdCheck,
                riskBtn, reconnectBtn, _statusText
            }
        };
        foreach (Control c in marketBar.Children)
            c.Margin = new Thickness(0, 2, 6, 2);

        var orderBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(8, 2, 8, 5),
            Children =
            {
                MakeLabel("Type:"), _orderTypeBox,
                MakeLabel("Qty:"), _qtyInput,
                MakeLabel("Px:"), _priceInput, midBtn,
                MakeLabel("SL(t):"), _slInput,
                MakeLabel("TP(t):"), _tpInput,
                _buyBtn, _sellBtn, reverseBtn, beBtn, cancelBtn, flattenBtn,
                MakeLabel("Tip: Chart R-Click=Alert | Shift+Drag=Ruler | DOM Shift+Click=Stop")
            }
        };
        foreach (Control c in orderBar.Children)
            c.Margin = new Thickness(0, 2, 6, 2);

        var headerStack = new StackPanel
        {
            Background = new SolidColorBrush(Color.Parse("#0F1522")),
            Children = { marketBar, orderBar }
        };

        _pnlSummaryText = new TextBlock { FontFamily = new FontFamily("monospace"), FontSize = 12, Foreground = Brushes.LightSlateGray, Margin = new Thickness(8, 4) };
        _watchlistPanel = new StackPanel { Spacing = 4, Margin = new Thickness(6) };
        _workingOrdersPanel = new StackPanel { Spacing = 4, Margin = new Thickness(8, 4) };
        _historyText = new TextBlock { FontFamily = new FontFamily("monospace"), FontSize = 11.5, Foreground = Brushes.LightGray, Margin = new Thickness(8, 4) };
        _logText = new TextBlock { FontFamily = new FontFamily("monospace"), FontSize = 11.5, Foreground = Brushes.LightGray, Margin = new Thickness(8, 4) };

        var watchlistBorder = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#0E1420")),
            BorderBrush = new SolidColorBrush(Color.Parse("#1F2937")),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new ScrollViewer { Content = _watchlistPanel }
        };

        // Tape panel with Min-Size Filter header
        _tapeFilterBox = new ComboBox
        {
            Width = 76,
            Height = 24,
            FontSize = 11,
            ItemsSource = new[] { "All", ">= 0.1", ">= 1.0", ">= 5.0" },
            SelectedIndex = _config.MinTapeFilterSize switch { >= 5.0 => 3, >= 1.0 => 2, >= 0.1 => 1, _ => 0 }
        };
        DockPanel.SetDock(_tapeFilterBox, Dock.Right);
        var tapeHeader = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#131B2B")),
            Padding = new Thickness(6, 3),
            Child = new DockPanel
            {
                Children =
                {
                    _tapeFilterBox,
                    new TextBlock { Text = "TAPE FILTER", FontSize = 10.5, FontWeight = FontWeight.Bold, Foreground = Brushes.LightSlateGray, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        var tapeContainer = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { tapeHeader, _tape } };
        Grid.SetRow(tapeHeader, 0);
        Grid.SetRow(_tape, 1);

        // DOM panel with Auto-Center toggle, Center button & Scale grouping selector
        _domAutoCheck = new CheckBox
        {
            Content = "Auto",
            IsChecked = _config.DomAutoCenter,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        var domCenterBtn = MakeButton("Center", "#1E293B", () => _dom.Recenter());
        domCenterBtn.Padding = new Thickness(7, 2);
        domCenterBtn.FontSize = 11;
        _domScaleBox = new ComboBox
        {
            Width = 72,
            Height = 24,
            FontSize = 11,
            ItemsSource = new[] { "1x", "5x", "10x", "50x", "100x" },
            SelectedIndex = _config.DomTickGrouping switch { 5 => 1, 10 => 2, 50 => 3, 100 => 4, _ => 0 }
        };
        var domHeader = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Background = new SolidColorBrush(Color.Parse("#131B2B")),
            Margin = new Thickness(0),
            Children =
            {
                new TextBlock { Text = "DOM", FontSize = 10.5, FontWeight = FontWeight.Bold, Foreground = Brushes.LightSlateGray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) },
                _domAutoCheck,
                domCenterBtn,
                new TextBlock { Text = "Scale:", FontSize = 11, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center },
                _domScaleBox
            }
        };
        var domContainer = new Grid { RowDefinitions = new RowDefinitions("28,*"), Children = { domHeader, _dom } };
        Grid.SetRow(domHeader, 0);
        Grid.SetRow(_dom, 1);

        var centerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("200,*,195,340"),
            Children = { watchlistBorder, _chart, tapeContainer, domContainer }
        };
        Grid.SetColumn(watchlistBorder, 0);
        Grid.SetColumn(_chart, 1);
        Grid.SetColumn(tapeContainer, 2);
        Grid.SetColumn(domContainer, 3);

        var ordersTabContent = new StackPanel
        {
            Children = { _pnlSummaryText, new ScrollViewer { MaxHeight = 90, Content = _workingOrdersPanel } }
        };

        var blotterTabs = new TabControl
        {
            Background = new SolidColorBrush(Color.Parse("#111827")),
            ItemsSource = new[]
            {
                new TabItem { Header = "Positions & Working Orders", Content = ordersTabContent },
                new TabItem { Header = "Order History / Fills", Content = new ScrollViewer { Content = _historyText } },
                new TabItem { Header = "Event & Connection Log", Content = new ScrollViewer { Content = _logText } }
            }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,155"),
            Children = { headerStack, centerGrid, blotterTabs }
        };
        Grid.SetRow(headerStack, 0);
        Grid.SetRow(centerGrid, 1);
        Grid.SetRow(blotterTabs, 2);
        Content = root;

        WireEvents();

        _vsyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _vsyncTimer.Tick += (_, _) => OnVsyncTick();

        Opened += async (_, _) =>
        {
            LoadOptInPluginsIfEnabled();
            _engine.Start();
            _vsyncTimer.Start();
            RebuildWatchlistUi();
            UpdateWatchlistValues();
            UpdateBlotter();
            await RestartFeedAsync(vendorChanged: true);
        };

        Closing += (_, _) =>
        {
            SaveWorkspaceConfig();
            _vsyncTimer.Stop();
            _feedCts.Cancel();
            if (_activeVendor is { } vendor)
                _ = Task.Run(async () => { try { await vendor.DisposeAsync().ConfigureAwait(false); } catch { } });
            _ = Task.Run(async () => { try { await _engine.DisposeAsync().ConfigureAwait(false); } catch { } });
        };
    }

    private void WireEvents()
    {
        _linking.SymbolChanged += id =>
        {
            _currentSymbolId = id;
            _chart.SetSymbol(id);
            _tape.SetSymbol(id);
            _dom.SetSymbol(id);
            if (_priceInput.Value == 0 && _engine.TryGetSymbol(id, out var ctx) && ctx is not null && ctx.LastPriceTicks > 0)
                _priceInput.Value = (decimal)ctx.Info.TicksToPrice(ctx.LastPriceTicks);
            UpdateBlotter();
            UpdateWatchlistSelectionHighlight();
        };

        _symbolBox.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            if (_symbolBox.SelectedIndex >= 0 && _symbolBox.SelectedIndex < _symbols.Count)
                _linking.BroadcastSymbol(_symbols[_symbolBox.SelectedIndex].SymbolId);
        };

        _linkBox.SelectionChanged += (_, _) =>
        {
            if (_linkBox.SelectedIndex >= 0)
                _linking.ActiveGroup = (LinkGroup)_linkBox.SelectedIndex;
        };

        _modeBox.SelectionChanged += (_, _) =>
        {
            if (!_suppressUiEvents)
                _ = RestartFeedAsync(vendorChanged: true);
        };

        _tfBox.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            TimeSpan prevTf = _currentTf;
            _currentTf = _tfBox.SelectedIndex switch
            {
                1 => TimeSpan.FromMinutes(5),
                2 => TimeSpan.FromMinutes(15),
                3 => TimeSpan.FromMinutes(60),
                _ => TimeSpan.FromMinutes(1)
            };
            _ = RestartFeedAsync(vendorChanged: false, prevTf: prevTf);
        };

        _styleBox.SelectionChanged += (_, _) =>
        {
            if (_styleBox.SelectedIndex >= 0)
            {
                _chart.Style = (ChartStyle)_styleBox.SelectedIndex;
                _chart.InvalidateVisual();
            }
        };

        _orderTypeBox.SelectionChanged += (_, _) =>
        {
            int idx = _orderTypeBox.SelectedIndex;
            _priceInput.IsEnabled = idx != 0;
            _buyBtn.Content = idx switch { 1 => "Buy Lmt", 2 => "Buy Stp", _ => "Buy Mkt" };
            _sellBtn.Content = idx switch { 1 => "Sell Lmt", 2 => "Sell Stp", _ => "Sell Mkt" };
            if (idx != 0 && (_priceInput.Value ?? 0m) <= 0m)
                FillPriceFromMid();
        };

        _domAutoCheck.IsCheckedChanged += (_, _) =>
        {
            if (!_suppressUiEvents)
                _dom.AutoCenter = _domAutoCheck.IsChecked == true;
        };
        _dom.AutoCenterChanged += isAuto =>
        {
            _suppressUiEvents = true;
            _domAutoCheck.IsChecked = isAuto;
            _suppressUiEvents = false;
        };
        _domScaleBox.SelectionChanged += (_, _) =>
        {
            _dom.TickGrouping = _domScaleBox.SelectedIndex switch { 1 => 5, 2 => 10, 3 => 50, 4 => 100, _ => 1 };
        };

        _tapeFilterBox.SelectionChanged += (_, _) =>
        {
            _tape.MinFilterQty = _tapeFilterBox.SelectedIndex switch { 1 => 0.1, 2 => 1.0, 3 => 5.0, _ => 0.0 };
            _tape.InvalidateVisual();
        };

        _emaCheck.IsCheckedChanged += (_, _) => ToggleIndicator(_emaBySym, _emaCheck.IsChecked == true);
        _vwapCheck.IsCheckedChanged += (_, _) => ToggleIndicator(_vwapBySym, _vwapCheck.IsChecked == true);
        _cvdCheck.IsCheckedChanged += (_, _) => ToggleIndicator(_cvdBySym, _cvdCheck.IsChecked == true);

        _hotkeys.Register(Key.C, KeyModifiers.Shift, () => { _emulator.CancelAllOrders(); _engine.MarkDirty(DirtyFlags.Orders); });
        _hotkeys.Register(Key.F, KeyModifiers.Shift, FlattenCurrent);
        _hotkeys.Register(Key.R, KeyModifiers.Shift, ReverseCurrent);
        _hotkeys.Register(Key.B, KeyModifiers.Shift, MoveStopBreakeven);
        _hotkeys.Register(Key.Space, KeyModifiers.None, () => _dom.Recenter());
        _hotkeys.Register(Key.D1, KeyModifiers.None, () => _tfBox.SelectedIndex = 0);
        _hotkeys.Register(Key.D2, KeyModifiers.None, () => _tfBox.SelectedIndex = 1);
        _hotkeys.Register(Key.D3, KeyModifiers.None, () => _tfBox.SelectedIndex = 2);
        _hotkeys.Register(Key.D4, KeyModifiers.None, () => _tfBox.SelectedIndex = 3);
        _hotkeys.Register(Key.T, KeyModifiers.None, () => _styleBox.SelectedIndex = (_styleBox.SelectedIndex + 1) % 3);
        KeyDown += (_, e) => _hotkeys.TryDispatch(e, TopLevel.GetTopLevel(this));
    }

    private Button BuildSymbolLookupButton()
    {
        var btn = new Button
        {
            Content = "+ Sym",
            Background = new SolidColorBrush(Color.Parse("#1E293B")),
            Foreground = Brushes.White,
            Padding = new Thickness(8, 4)
        };

        var queryBox = new TextBox { Watermark = "Search ticker (e.g. BNBUSDT)...", Width = 230 };
        var resultsList = new ListBox { Width = 230, Height = 190 };
        var hintText = new TextBlock { Text = "Click a pair to add & stream live", FontSize = 11, Foreground = Brushes.Gray };
        var flyout = new Flyout { Content = new StackPanel { Spacing = 6, Margin = new Thickness(6), Children = { queryBox, resultsList, hintText } } };

        async Task RefreshResults(string q)
        {
            if (_activeVendor is null) return;
            var hits = await _activeVendor.SearchSymbolsAsync(q, _feedCts.Token);
            _searchResults.Clear();
            _searchResults.AddRange(hits);
            resultsList.ItemsSource = hits.Select(h => $"{h.Ticker}  (tick {h.TickSize})").ToArray();
        }

        queryBox.TextChanged += async (_, _) => await RefreshResults(queryBox.Text ?? "");
        resultsList.SelectionChanged += async (_, _) =>
        {
            int idx = resultsList.SelectedIndex;
            if (idx < 0 || idx >= _searchResults.Count) return;
            var picked = _searchResults[idx];
            flyout.Hide();
            await AddAndActivateSymbolAsync(picked);
        };

        btn.Click += async (_, _) =>
        {
            flyout.ShowAt(btn);
            await RefreshResults(queryBox.Text ?? "");
            queryBox.Focus();
        };
        return btn;
    }

    private Button BuildRiskSettingsButton()
    {
        var btn = new Button
        {
            Content = "Risk",
            Background = new SolidColorBrush(Color.Parse("#1E293B")),
            Foreground = Brushes.White,
            Padding = new Thickness(8, 4)
        };
        var maxPosBox = MakeCompactNumeric(_emulator.Risk.MaxPositionLots, 1, 10_000_000, 100, "0", 120);
        var maxLossBox = MakeCompactNumeric((decimal)_emulator.Risk.MaxDailyLoss, 1, 10_000_000, 100, "0", 120);
        var applyBtn = MakeButton("Apply Risk Guard", "#0369A1", () =>
        {
            _emulator.SetRiskSettings((long)(maxPosBox.Value ?? 100_000), (double)(maxLossBox.Value ?? 5000));
            _engine.Log($"Risk Guard updated: MaxPosLots={_emulator.Risk.MaxPositionLots}, MaxLoss={_emulator.Risk.MaxDailyLoss:F0}");
            _engine.MarkDirty(DirtyFlags.Orders);
        });
        var flyout = new Flyout
        {
            Content = new StackPanel
            {
                Spacing = 6,
                Margin = new Thickness(6),
                Children = { MakeLabel("Max Position (lots):"), maxPosBox, MakeLabel("Max Daily Loss ($):"), maxLossBox, applyBtn }
            }
        };
        btn.Click += (_, _) =>
        {
            maxPosBox.Value = _emulator.Risk.MaxPositionLots;
            maxLossBox.Value = (decimal)_emulator.Risk.MaxDailyLoss;
            flyout.ShowAt(btn);
        };
        return btn;
    }

    private static SymbolInfo BuildDefaultSymbolInfo(int symbolId, string ticker) => ticker switch
    {
        "BTCUSDT" => new(symbolId, ticker, 0.01, 0.00001, 2, 5),
        "ETHUSDT" => new(symbolId, ticker, 0.01, 0.0001, 2, 4),
        "SOLUSDT" => new(symbolId, ticker, 0.01, 0.001, 2, 3),
        _ => new(symbolId, ticker, 0.01, 0.01, 2, 2)
    };

    private void AttachSymbolToEngine(SymbolInfo sym)
    {
        _engine.RegisterSymbol(sym, _currentTf);
        if (!_emaBySym.ContainsKey(sym.SymbolId))
        {
            var ema = new EmaIndicator(20) { Enabled = _config.ShowEma };
            var vwap = new VwapIndicator { Enabled = _config.ShowVwap };
            var cvd = new CvdIndicator { Enabled = _config.ShowCvd };
            _emaBySym[sym.SymbolId] = ema;
            _vwapBySym[sym.SymbolId] = vwap;
            _cvdBySym[sym.SymbolId] = cvd;
            _engine.AddIndicator(sym.SymbolId, ema);
            _engine.AddIndicator(sym.SymbolId, vwap);
            _engine.AddIndicator(sym.SymbolId, cvd);
        }
    }

    private async Task AddAndActivateSymbolAsync(SymbolInfo picked)
    {
        int existingIdx = _symbols.FindIndex(s => s.Ticker.Equals(picked.Ticker, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            _symbolBox.SelectedIndex = existingIdx;
            _linking.BroadcastSymbol(_symbols[existingIdx].SymbolId);
            return;
        }

        int newId = _symbols.Max(s => s.SymbolId) + 1;
        var sym = picked.WithId(newId);
        _symbols.Add(sym);
        AttachSymbolToEngine(sym);

        _suppressUiEvents = true;
        _symbolBox.ItemsSource = _symbols.Select(s => s.Ticker).ToArray();
        _symbolBox.SelectedIndex = _symbols.Count - 1;
        _suppressUiEvents = false;
        RebuildWatchlistUi();
        _linking.BroadcastSymbol(sym.SymbolId);

        if (_activeVendor is not null)
        {
            try
            {
                BarRecord[] bars = await _activeVendor.LoadHistoryAsync(sym, _currentTf, 1000, _feedCts.Token);
                await _engine.ResetAndLoadHistoryAsync(sym.SymbolId, _currentTf, bars, clearBookAndTape: true, _feedCts.Token);
                await _activeVendor.SubscribeSymbolAsync(sym, _engine.Writer, _feedCts.Token);
                _engine.Log($"Added & subscribed live symbol {sym.Ticker}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _engine.Log($"Failed adding {sym.Ticker}: {ex.Message}");
            }
        }
    }

    private static NumericUpDown MakeCompactNumeric(decimal val, decimal min, decimal max, decimal inc, string fmt, double width) =>
        new()
        {
            Width = width,
            Minimum = min,
            Maximum = max,
            Increment = inc,
            Value = val,
            FormatString = fmt,
            ShowButtonSpinner = false,
            Padding = new Thickness(6, 4)
        };

    private static TextBlock MakeLabel(string text) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.Gray, FontSize = 11.5 };

    private static Button MakeButton(string text, string hexBg, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Background = new SolidColorBrush(Color.Parse(hexBg)),
            Foreground = Brushes.White,
            Padding = new Thickness(9, 4)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void ToggleIndicator<T>(Dictionary<int, T> map, bool enabled) where T : Indicator
    {
        foreach (var ind in map.Values)
            ind.Enabled = enabled;
        _chart.InvalidateVisual();
    }

    private long ComputeOrderLots(SymbolInfo sym)
    {
        double qty = (double)(_qtyInput.Value ?? 0.10m);
        return Math.Max(1L, sym.SizeToLots(qty));
    }

    private BracketConfig? GetBracketConfig()
    {
        long sl = (long)(_slInput.Value ?? 0);
        long tp = (long)(_tpInput.Value ?? 0);
        return (sl > 0 || tp > 0) ? new BracketConfig(sl, tp) : null;
    }

    private void FillPriceFromMid()
    {
        if (!_engine.TryGetSymbol(_currentSymbolId, out var ctx) || ctx is null) return;
        long px = ctx.OrderBook.BestBidTicks > 0 && ctx.OrderBook.BestAskTicks != long.MaxValue
            ? (ctx.OrderBook.BestBidTicks + ctx.OrderBook.BestAskTicks) / 2
            : ctx.LastPriceTicks;
        if (px > 0)
            _priceInput.Value = (decimal)ctx.Info.TicksToPrice(px);
    }

    private void PlaceTicketOrder(Side side)
    {
        if (!_engine.TryGetSymbol(_currentSymbolId, out var ctx) || ctx is null) return;
        long lots = ComputeOrderLots(ctx.Info);
        OrderType type = _orderTypeBox.SelectedIndex switch { 1 => OrderType.Limit, 2 => OrderType.Stop, _ => OrderType.Market };
        long priceTicks = type == OrderType.Market
            ? ctx.LastPriceTicks
            : ctx.Info.PriceToTicks((double)(_priceInput.Value ?? 0m));

        var order = _emulator.PlaceOrder(
            _currentSymbolId,
            side,
            type,
            lots,
            priceTicks,
            ctx.OrderBook.BestBidTicks,
            ctx.OrderBook.BestAskTicks,
            GetBracketConfig());
        if (order.Status == OrderStatus.Rejected)
            _engine.Log($"Order rejected: {order.RejectReason}");
        _engine.MarkDirty(DirtyFlags.Orders);
    }

    private void MoveStopBreakeven()
    {
        if (!_engine.TryGetSymbol(_currentSymbolId, out var ctx) || ctx is null) return;
        if (_emulator.MoveStopToBreakeven(_currentSymbolId, ctx.LastPriceTicks))
            _engine.Log($"Moved SL to Breakeven on {ctx.Info.Ticker}");
        else
            _engine.Log($"Cannot move SL->BE on {ctx.Info.Ticker} (requires open profitable position).");
        _engine.MarkDirty(DirtyFlags.Orders);
    }

    private void ReverseCurrent()
    {
        if (!_engine.TryGetSymbol(_currentSymbolId, out var ctx) || ctx is null) return;
        var reversed = _emulator.ReversePosition(_currentSymbolId, ctx.OrderBook.BestBidTicks, ctx.OrderBook.BestAskTicks, ctx.LastPriceTicks, GetBracketConfig());
        if (reversed is null)
            _engine.Log($"Cannot Reverse on {ctx.Info.Ticker} (no open position).");
        _engine.MarkDirty(DirtyFlags.Orders);
    }

    private void FlattenCurrent()
    {
        _emulator.FlattenAll(_currentSymbolId, bookLookup: id =>
            _engine.TryGetSymbol(id, out var ctx) && ctx is not null
                ? (ctx.OrderBook.BestBidTicks, ctx.OrderBook.BestAskTicks)
                : (0L, long.MaxValue));
        _engine.MarkDirty(DirtyFlags.Orders);
    }

    private void OnVsyncTick()
    {
        int dirty = _engine.ConsumeDirtyMask();
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool secondTicked = nowMs - _lastSecTimestampMs >= 1000;
        if (secondTicked)
        {
            long processed = _engine.ProcessedTicks;
            _ticksPerSec = Math.Max(0, processed - _lastSecTicks);
            _lastSecTicks = processed;
            _lastSecTimestampMs = nowMs;
            _chart.InvalidateVisual();
        }

        if (dirty == 0 && !secondTicked) return;

        if ((dirty & ((int)DirtyFlags.Bars | (int)DirtyFlags.Orders)) != 0)
            _chart.InvalidateVisual();
        if ((dirty & ((int)DirtyFlags.OrderBook | (int)DirtyFlags.Orders)) != 0)
            _dom.InvalidateVisual();
        if ((dirty & (int)DirtyFlags.Tape) != 0)
            _tape.InvalidateVisual();
        if ((dirty & ((int)DirtyFlags.Tape | (int)DirtyFlags.Watchlist | (int)DirtyFlags.Bars)) != 0)
            UpdateWatchlistValues();
        if ((dirty & (int)DirtyFlags.Orders) != 0)
            UpdateBlotter();
        if ((dirty & (int)DirtyFlags.Logs) != 0)
            UpdateEventLog();

        int lat = _engine.TryGetSymbol(_currentSymbolId, out var c) && c is not null ? c.FeedLatencyMs : 0;
        _statusText.Text = $"{_activeVendor?.Name ?? "Connecting"} | {lat} ms | {_ticksPerSec:N0} t/s | Ticks: {_engine.ProcessedTicks:N0}";
    }

    private void RebuildWatchlistUi()
    {
        _watchlistPanel.Children.Clear();
        _watchlistRows.Clear();
        _watchlistPanel.Children.Add(new TextBlock
        {
            Text = "WATCHLIST (24H)",
            FontWeight = FontWeight.Bold,
            FontSize = 11,
            Foreground = Brushes.Gray,
            Margin = new Thickness(4, 2, 0, 4)
        });

        foreach (var sym in _symbols)
        {
            var title = new TextBlock { FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, FontSize = 12 };
            var sub = new TextBlock { Foreground = Brushes.Gray, FontSize = 11 };
            var rowBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(8, 6),
                Content = new StackPanel { Children = { title, sub } }
            };

            int capturedId = sym.SymbolId;
            rowBtn.Click += (_, _) =>
            {
                int idx = _symbols.FindIndex(s => s.SymbolId == capturedId);
                if (idx >= 0)
                {
                    _suppressUiEvents = true;
                    _symbolBox.SelectedIndex = idx;
                    _suppressUiEvents = false;
                }
                _linking.BroadcastSymbol(capturedId);
            };

            _watchlistRows[sym.SymbolId] = (rowBtn, title, sub);
            _watchlistPanel.Children.Add(rowBtn);
        }
        UpdateWatchlistSelectionHighlight();
    }

    private void UpdateWatchlistSelectionHighlight()
    {
        var activeBrush = new SolidColorBrush(Color.Parse("#1E293B"));
        var idleBrush = new SolidColorBrush(Color.Parse("#111827"));
        foreach (var kv in _watchlistRows)
            kv.Value.Row.Background = kv.Key == _currentSymbolId ? activeBrush : idleBrush;
    }

    private void UpdateWatchlistValues()
    {
        foreach (var sym in _symbols)
        {
            if (!_watchlistRows.TryGetValue(sym.SymbolId, out var ui)) continue;
            _engine.TryGetSymbol(sym.SymbolId, out var ctx);
            SymbolInfo liveSym = ctx?.Info ?? sym;
            long last = ctx?.LastPriceTicks ?? 0;

            double chg = 0.0;
            bool hasChg = false;
            long volLots = 0;

            if (ctx is not null && ctx.Has24hStats)
            {
                chg = ctx.Change24hPercent;
                hasChg = true;
                volLots = ctx.Volume24hLots;
            }
            else if (ctx is not null && ctx.SessionOpenTicks > 0 && last > 0)
            {
                chg = (double)(last - ctx.SessionOpenTicks) / ctx.SessionOpenTicks * 100.0;
                hasChg = true;
                volLots = ctx.SessionVolumeLots;
            }

            string priceStr = last > 0 ? FixedPointParser.FormatPrice(last, liveSym) : "--";
            string chgStr = hasChg ? $"{chg:+0.00;-0.00;0.00}%" : "--";
            string volStr = FormatCompactVolume(liveSym.LotsToSize(volLots));

            ui.Title.Text = $"{liveSym.Ticker}   {priceStr}";
            ui.Sub.Text = $"24h: {chgStr}   Vol: {volStr}";
            ui.Sub.Foreground = hasChg ? (chg >= 0 ? Brushes.LightGreen : Brushes.IndianRed) : Brushes.Gray;
        }
    }

    private static string FormatCompactVolume(double vol) => vol switch
    {
        >= 1_000_000 => $"{vol / 1_000_000.0:F2}M",
        >= 1_000 => $"{vol / 1_000.0:F1}K",
        _ => $"{vol:F1}"
    };

    private void UpdateBlotter()
    {
        var (working, positions, history, realized, unrealized) = _emulator.GetSnapshot();
        var activePos = positions.Where(p => p.NetLots != 0)
            .Select(p =>
            {
                var sym = (_engine.TryGetSymbol(p.SymbolId, out var c) && c is not null) ? c.Info : _symbols.First(s => s.SymbolId == p.SymbolId);
                return $"{sym.Ticker}: {FixedPointParser.FormatSize(p.NetLots, sym)} @ {FixedPointParser.FormatPrice(p.AvgEntryTicks, sym)} (uPnL {p.UnrealizedPnl:+0.00;-0.00;0.00})";
            });

        _pnlSummaryText.Text =
            $"PnL | Realized: {realized:+0.00;-0.00;0.00}   Unrealized: {unrealized:+0.00;-0.00;0.00}   Risk MaxLots: {_emulator.Risk.MaxPositionLots}   Working: {working.Count}\n" +
            $"Positions: {(activePos.Any() ? string.Join(" | ", activePos) : "Flat")}";

        var sb = new StringBuilder();
        for (int i = 0; i < working.Count; i++)
            sb.Append(working[i].OrderId).Append(':').Append(working[i].PriceTicks).Append(',');
        string sig = sb.ToString();

        if (!string.Equals(sig, _lastWorkingSig, StringComparison.Ordinal))
        {
            _lastWorkingSig = sig;
            _workingOrdersPanel.Children.Clear();
            for (int i = 0; i < working.Count; i++)
            {
                var o = working[i];
                var sym = (_engine.TryGetSymbol(o.SymbolId, out var c) && c is not null) ? c.Info : _symbols.First(s => s.SymbolId == o.SymbolId);
                long oid = o.OrderId;
                var cancel = MakeButton("Cancel", "#475569", () => { _emulator.CancelOrder(oid); _engine.MarkDirty(DirtyFlags.Orders); });
                cancel.Padding = new Thickness(6, 2);

                _workingOrdersPanel.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        cancel,
                        new TextBlock
                        {
                            Text = $"#{o.OrderId} {sym.Ticker} {o.Side} {o.Type} {FixedPointParser.FormatSize(o.QuantityLots, sym)} @ {FixedPointParser.FormatPrice(o.PriceTicks, sym)}" + (o.OcoGroupId > 0 ? $" [OCO #{o.OcoGroupId}]" : ""),
                            VerticalAlignment = VerticalAlignment.Center,
                            FontFamily = new FontFamily("monospace"),
                            FontSize = 11.5,
                            Foreground = o.Side == Side.Buy ? Brushes.LightGreen : Brushes.IndianRed
                        }
                    }
                });
            }
        }

        string hist = string.Join('\n', history.Select(o =>
        {
            var sym = (_engine.TryGetSymbol(o.SymbolId, out var c) && c is not null) ? c.Info : _symbols.First(s => s.SymbolId == o.SymbolId);
            long px = o.AvgFillPriceTicks > 0 ? o.AvgFillPriceTicks : o.PriceTicks;
            string reason = string.IsNullOrEmpty(o.RejectReason) ? "" : $" ({o.RejectReason})";
            return $"#{o.OrderId} {sym.Ticker} {o.Side} {o.Type} {FixedPointParser.FormatSize(o.QuantityLots, sym)} @ {FixedPointParser.FormatPrice(px, sym)} -> {o.Status}{reason}";
        }));
        if (!string.Equals(hist, _lastHistoryText, StringComparison.Ordinal))
        {
            _lastHistoryText = hist;
            _historyText.Text = hist;
        }
    }

    private void UpdateEventLog()
    {
        _engine.Logs.CopyLatest(_logScratch);
        _logText.Text = string.Join('\n', _logScratch);
    }

    private void LoadOptInPluginsIfEnabled()
    {
        if (!Program.EnablePlugins) return;

        string allowPath = Path.Combine(AppContext.BaseDirectory, "plugins.allowlist");
        if (!File.Exists(allowPath))
        {
            _engine.Log("Plugins skipped: --enable-plugins set but plugins.allowlist file not found.");
            return;
        }

        var hashes = new HashSet<string>(
            File.ReadAllLines(allowPath).Select(l => l.Trim().ToLowerInvariant()).Where(l => l.Length == 64),
            StringComparer.Ordinal);
        var loaded = PluginLoader.LoadFromDirectory<Indicator>(Path.Combine(AppContext.BaseDirectory, "Plugins"), hashes);
        foreach (var ind in loaded)
        {
            foreach (var sym in _symbols)
                _engine.AddIndicator(sym.SymbolId, ind);
        }
        _engine.Log($"Loaded {loaded.Count} SHA-256 verified plugin indicator(s).");
    }

    private void SaveWorkspaceConfig()
    {
        _config.Mode = _modeBox.SelectedIndex == 1 ? "bybit" : "binance";
        _config.Ticker = _symbols.FirstOrDefault(s => s.SymbolId == _currentSymbolId)?.Ticker ?? _symbols[0].Ticker;
        _config.Symbols = _symbols.Select(s => s.Ticker).ToArray();
        _config.TimeframeMinutes = (int)_currentTf.TotalMinutes;
        _config.LinkGroup = _linking.ActiveGroup;
        _config.ChartStyle = _chart.Style;
        _config.ShowFootprint = _chart.ShowFootprint;
        _config.ShowEma = _emaCheck.IsChecked == true;
        _config.ShowVwap = _vwapCheck.IsChecked == true;
        _config.ShowCvd = _cvdCheck.IsChecked == true;
        _config.OrderQuantity = (double)(_qtyInput.Value ?? 0.10m);
        _config.SlTicks = (long)(_slInput.Value ?? 0);
        _config.TpTicks = (long)(_tpInput.Value ?? 0);
        _config.DomTickGrouping = _dom.TickGrouping;
        _config.DomAutoCenter = _dom.AutoCenter;
        _config.MinTapeFilterSize = _tape.MinFilterQty;
        _config.MaxPositionLots = _emulator.Risk.MaxPositionLots;
        _config.MaxDailyLoss = _emulator.Risk.MaxDailyLoss;
        _config.WindowWidth = Bounds.Width > 200 ? Bounds.Width : Width;
        _config.WindowHeight = Bounds.Height > 200 ? Bounds.Height : Height;
        _config.Save(msg => _engine.Log(msg));
    }

    private async Task StopFeedAsync()
    {
        var oldCts = _feedCts;
        _feedCts = new CancellationTokenSource();
        oldCts.Cancel();
        if (_activeVendor is not null)
        {
            await _activeVendor.DisposeAsync().ConfigureAwait(true);
            _activeVendor = null;
        }
        oldCts.Dispose();
    }

    private async Task RestartFeedAsync(bool vendorChanged, TimeSpan? prevTf = null)
    {
        await _feedLock.WaitAsync();
        try
        {
            CancellationToken ct;
            if (vendorChanged || _activeVendor is null)
            {
                await StopFeedAsync();
                ct = _feedCts.Token;

                _emulator.ResetPaperState();
                _activeVendor = _modeBox.SelectedIndex == 1
                    ? new BybitV5Vendor(Program.ProxyUrl)
                    : new BinanceVendor(Program.ProxyUrl);
                _activeVendor.Logger = msg => _engine.Log(msg);
                _activeVendor.Ticker24hCallback = (id, chg, vol, h, l) => _engine.Report24hTicker(id, chg, vol, h, l);
                _activeVendor.KlineCallback = (id, bar) => _engine.PostKlineUpdate(id, bar);
                _activeVendor.CurrentTimeframe = _currentTf;

                await _activeVendor.ConnectAsync(ct);

                var resolved = await _activeVendor.ResolveSymbolsAsync(_symbols.Select(s => s.Ticker).ToList(), ct);
                if (resolved.Count > 0)
                {
                    var byTicker = resolved.ToDictionary(s => s.Ticker, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < _symbols.Count; i++)
                    {
                        if (byTicker.TryGetValue(_symbols[i].Ticker, out var updated))
                        {
                            _symbols[i] = updated.WithId(_symbols[i].SymbolId);
                            _engine.RegisterSymbol(_symbols[i], _currentTf);
                        }
                    }
                }
            }
            else
            {
                ct = _feedCts.Token;
                if (_activeVendor is BinanceVendor bv && prevTf is { } ptf)
                    await bv.UpdateTimeframeStreamsAsync(ptf, _currentTf, ct);
                else
                    _activeVendor.CurrentTimeframe = _currentTf;
            }

            // Load 1,000 klines for all symbols concurrently (~1s instead of 30s)
            var historyTasks = _symbols.Select(async sym =>
            {
                try
                {
                    BarRecord[] bars = await _activeVendor.LoadHistoryAsync(sym, _currentTf, 1000, ct);
                    return (sym, bars, err: (string?)null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return (sym, bars: Array.Empty<BarRecord>(), err: ex.Message);
                }
            }).ToArray();

            var historyResults = await Task.WhenAll(historyTasks);
            foreach (var res in historyResults)
            {
                if (res.err is not null)
                    _engine.Log($"{_activeVendor.Name} history error ({res.sym.Ticker}): {res.err}");
                await _engine.ResetAndLoadHistoryAsync(res.sym.SymbolId, _currentTf, res.bars, clearBookAndTape: vendorChanged, ct);
                if (vendorChanged)
                    await _activeVendor.SubscribeSymbolAsync(res.sym, _engine.Writer, ct);
            }

            if (vendorChanged)
                _dom.Recenter();
            UpdateWatchlistValues();
            _chart.InvalidateVisual();
            _dom.InvalidateVisual();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _engine.Log($"Feed startup error: {ex.Message}");
        }
        finally
        {
            _feedLock.Release();
        }
    }
}
