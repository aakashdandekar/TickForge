using TickForge.Core.Domain;

namespace TickForge.Core.Trading;

/// <summary>
/// Deterministic in-process paper execution engine with Risk Guard, OCO Brackets (SL/TP),
/// zero-alloc snapshots, and Int128 weighted average entry calculation.
/// </summary>
public sealed class TradingEmulator
{
    private const int MaxHistoryEntries = 2000;

    private readonly object _lock = new();
    private readonly Dictionary<int, SymbolInfo> _symbols = new();
    private readonly List<Order> _workingOrders = new();
    private readonly List<Order> _historyOrders = new();
    private readonly Dictionary<int, Position> _positions = new();
    private readonly Dictionary<int, long> _lastPrices = new();
    private readonly List<PriceAlert> _alerts = new();

    private long _nextOrderId = 1;
    private long _nextOcoGroupId = 1;
    private long _nextAlertId = 1;
    private int _workingCount;
    private int _openPositionCount;
    private int _alertCount;

    public RiskSettings Risk { get; set; } = new(MaxPositionLots: 1_000_000, MaxDailyLoss: 1_000_000.0);

    public void SetRiskSettings(long maxPositionLots, double maxDailyLoss) =>
        Risk = new RiskSettings(Math.Max(1L, maxPositionLots), Math.Max(1.0, maxDailyLoss));

    public bool HasWorkingOrders => Volatile.Read(ref _workingCount) > 0;
    public bool HasAnyOpenPosition => Volatile.Read(ref _openPositionCount) > 0;
    public bool HasAlerts => Volatile.Read(ref _alertCount) > 0;

    public bool HasOpenPosition(int symbolId)
    {
        if (!HasAnyOpenPosition)
            return false;
        lock (_lock)
            return _positions.TryGetValue(symbolId, out var pos) && pos.NetLots != 0;
    }

    public PriceAlert AddPriceAlert(int symbolId, long targetPriceTicks, long currentPriceTicks)
    {
        bool triggerAbove = currentPriceTicks <= 0 || targetPriceTicks >= currentPriceTicks;
        lock (_lock)
        {
            var alert = new PriceAlert(_nextAlertId++, symbolId, targetPriceTicks, triggerAbove);
            _alerts.Add(alert);
            Volatile.Write(ref _alertCount, _alerts.Count);
            return alert;
        }
    }

    public bool RemovePriceAlert(long alertId)
    {
        lock (_lock)
        {
            for (int i = _alerts.Count - 1; i >= 0; i--)
            {
                if (_alerts[i].AlertId == alertId)
                {
                    _alerts.RemoveAt(i);
                    Volatile.Write(ref _alertCount, _alerts.Count);
                    return true;
                }
            }
            return false;
        }
    }

    public int CopyPriceAlerts(int symbolId, Span<PriceAlert> dest)
    {
        if (dest.IsEmpty || !HasAlerts) return 0;
        lock (_lock)
        {
            int n = 0;
            for (int i = 0; i < _alerts.Count && n < dest.Length; i++)
            {
                if (_alerts[i].SymbolId == symbolId)
                    dest[n++] = _alerts[i];
            }
            return n;
        }
    }

    public void EvaluateAlerts(int symbolId, long lastPriceTicks, List<PriceAlert> triggered)
    {
        triggered.Clear();
        if (!HasAlerts || lastPriceTicks <= 0) return;
        lock (_lock)
        {
            for (int i = _alerts.Count - 1; i >= 0; i--)
            {
                var a = _alerts[i];
                if (a.SymbolId != symbolId) continue;
                bool hit = a.TriggerAbove ? lastPriceTicks >= a.TargetPriceTicks : lastPriceTicks <= a.TargetPriceTicks;
                if (hit)
                {
                    triggered.Add(a);
                    _alerts.RemoveAt(i);
                }
            }
            Volatile.Write(ref _alertCount, _alerts.Count);
        }
    }

    public void RegisterSymbol(SymbolInfo info)
    {
        lock (_lock)
        {
            _symbols[info.SymbolId] = info;
            if (!_positions.ContainsKey(info.SymbolId))
                _positions[info.SymbolId] = new Position { SymbolId = info.SymbolId };
        }
    }

    public Order PlaceOrder(
        int symbolId,
        Side side,
        OrderType type,
        long quantityLots,
        long priceTicks = 0,
        long bestBid = 0,
        long bestAsk = long.MaxValue,
        BracketConfig? bracket = null)
    {
        lock (_lock)
        {
            if (!_symbols.TryGetValue(symbolId, out var sym) || quantityLots <= 0 || side == Side.None)
                return RejectLocked(symbolId, side, type, quantityLots, priceTicks, "Invalid symbol, side, or quantity");

            if (type != OrderType.Market && priceTicks <= 0)
                return RejectLocked(symbolId, side, type, quantityLots, priceTicks, "Limit/Stop price must be > 0");

            // Risk Guard: allow risk-reducing orders even if limit hit; block risk-increasing orders
            var pos = _positions[symbolId];
            long signedQty = side == Side.Buy ? quantityLots : -quantityLots;
            long projectedNet = pos.NetLots + signedQty;
            bool reducesRisk = Math.Abs(projectedNet) < Math.Abs(pos.NetLots);

            if (!reducesRisk)
            {
                if (Math.Abs(projectedNet) > Risk.MaxPositionLots)
                    return RejectLocked(symbolId, side, type, quantityLots, priceTicks, $"Risk Guard: max position {Risk.MaxPositionLots} lots exceeded");

                double totalPnl = ComputeTotalPnlLocked();
                if (Risk.MaxDailyLoss > 0 && totalPnl <= -Math.Abs(Risk.MaxDailyLoss))
                    return RejectLocked(symbolId, side, type, quantityLots, priceTicks, $"Risk Guard: daily loss limit -{Risk.MaxDailyLoss:F2} reached");
            }

            if (type == OrderType.Market)
            {
                long fillPrice = side == Side.Buy
                    ? (bestAsk != long.MaxValue ? bestAsk : _lastPrices.GetValueOrDefault(symbolId, priceTicks))
                    : (bestBid > 0 ? bestBid : _lastPrices.GetValueOrDefault(symbolId, priceTicks));

                if (fillPrice <= 0)
                    return RejectLocked(symbolId, side, type, quantityLots, priceTicks, "No market price available");

                var order = CreateOrderLocked(symbolId, side, type, quantityLots, fillPrice, ocoGroupId: 0);
                FillOrderLocked(order, fillPrice, sym);
                RecordHistoryLocked(order);
                SpawnBracketIfConfiguredLocked(order, fillPrice, bracket);
                return order;
            }

            // Immediate marketable limit check
            if (type == OrderType.Limit &&
                ((side == Side.Buy && bestAsk != long.MaxValue && priceTicks >= bestAsk) ||
                 (side == Side.Sell && bestBid > 0 && priceTicks <= bestBid)))
            {
                long fillPrice = side == Side.Buy ? bestAsk : bestBid;
                var order = CreateOrderLocked(symbolId, side, type, quantityLots, fillPrice, ocoGroupId: 0);
                FillOrderLocked(order, fillPrice, sym);
                RecordHistoryLocked(order);
                SpawnBracketIfConfiguredLocked(order, fillPrice, bracket);
                return order;
            }

            var working = CreateOrderLocked(symbolId, side, type, quantityLots, priceTicks, ocoGroupId: 0);
            _workingOrders.Add(working);
            Volatile.Write(ref _workingCount, _workingOrders.Count);
            return working;
        }
    }

    public bool CancelOrder(long orderId)
    {
        lock (_lock)
        {
            for (int i = 0; i < _workingOrders.Count; i++)
            {
                if (_workingOrders[i].OrderId == orderId)
                {
                    var o = _workingOrders[i];
                    o.Status = OrderStatus.Canceled;
                    _workingOrders.RemoveAt(i);
                    RecordHistoryLocked(o);
                    if (o.OcoGroupId > 0)
                        CancelOcoSiblingsLocked(o.OcoGroupId, o.OrderId, currentIdx: -1);
                    Volatile.Write(ref _workingCount, _workingOrders.Count);
                    return true;
                }
            }
            return false;
        }
    }

    public int CancelAtPrice(int symbolId, long priceTicks)
    {
        lock (_lock)
        {
            int canceled = 0;
            for (int i = _workingOrders.Count - 1; i >= 0; i--)
            {
                if (_workingOrders[i].SymbolId == symbolId && _workingOrders[i].PriceTicks == priceTicks)
                {
                    var o = _workingOrders[i];
                    o.Status = OrderStatus.Canceled;
                    _workingOrders.RemoveAt(i);
                    RecordHistoryLocked(o);
                    canceled++;
                }
            }
            Volatile.Write(ref _workingCount, _workingOrders.Count);
            return canceled;
        }
    }

    public int CancelAllOrders(int? symbolId = null)
    {
        lock (_lock)
        {
            int canceled = 0;
            for (int i = _workingOrders.Count - 1; i >= 0; i--)
            {
                if (symbolId is null || _workingOrders[i].SymbolId == symbolId.Value)
                {
                    var o = _workingOrders[i];
                    o.Status = OrderStatus.Canceled;
                    _workingOrders.RemoveAt(i);
                    RecordHistoryLocked(o);
                    canceled++;
                }
            }
            Volatile.Write(ref _workingCount, _workingOrders.Count);
            return canceled;
        }
    }

    public void FlattenAll(int? symbolId = null, long bestBid = 0, long bestAsk = long.MaxValue, Func<int, (long Bid, long Ask)>? bookLookup = null)
    {
        lock (_lock)
        {
            for (int i = _workingOrders.Count - 1; i >= 0; i--)
            {
                if (symbolId is null || _workingOrders[i].SymbolId == symbolId.Value)
                {
                    var o = _workingOrders[i];
                    o.Status = OrderStatus.Canceled;
                    _workingOrders.RemoveAt(i);
                    RecordHistoryLocked(o);
                }
            }
            Volatile.Write(ref _workingCount, _workingOrders.Count);

            foreach (var kv in _positions)
            {
                if (symbolId is not null && kv.Key != symbolId.Value) continue;
                var pos = kv.Value;
                if (pos.NetLots == 0 || !_symbols.TryGetValue(kv.Key, out var sym)) continue;

                (long bid, long ask) = bookLookup is not null ? bookLookup(kv.Key) : (bestBid, bestAsk);
                Side closeSide = pos.NetLots > 0 ? Side.Sell : Side.Buy;
                long qty = Math.Abs(pos.NetLots);
                long fillPrice = closeSide == Side.Sell
                    ? (bid > 0 ? bid : _lastPrices.GetValueOrDefault(kv.Key, pos.AvgEntryTicks))
                    : (ask != long.MaxValue ? ask : _lastPrices.GetValueOrDefault(kv.Key, pos.AvgEntryTicks));

                if (fillPrice <= 0)
                    fillPrice = pos.AvgEntryTicks;

                var order = CreateOrderLocked(kv.Key, closeSide, OrderType.Market, qty, fillPrice, 0);
                FillOrderLocked(order, fillPrice, sym);
                RecordHistoryLocked(order);
            }
            RefreshOpenPositionCountLocked();
        }
    }

    public bool MoveStopToBreakeven(int symbolId, long currentPriceTicks)
    {
        lock (_lock)
        {
            if (!_positions.TryGetValue(symbolId, out var pos) || pos.NetLots == 0)
                return false;

            long be = pos.AvgEntryTicks;
            if (pos.NetLots > 0 && currentPriceTicks > 0 && currentPriceTicks <= be)
                return false;
            if (pos.NetLots < 0 && currentPriceTicks > 0 && currentPriceTicks >= be)
                return false;

            Side exitSide = pos.NetLots > 0 ? Side.Sell : Side.Buy;
            bool updated = false;
            for (int i = 0; i < _workingOrders.Count; i++)
            {
                var o = _workingOrders[i];
                if (o.SymbolId == symbolId && o.Type == OrderType.Stop && o.Side == exitSide)
                {
                    o.PriceTicks = be;
                    updated = true;
                }
            }

            if (!updated)
            {
                _workingOrders.Add(CreateOrderLocked(symbolId, exitSide, OrderType.Stop, Math.Abs(pos.NetLots), be, 0));
                Volatile.Write(ref _workingCount, _workingOrders.Count);
            }
            return true;
        }
    }

    public Order? ReversePosition(int symbolId, long bestBid, long bestAsk, long lastPrice, BracketConfig? bracket = null)
    {
        lock (_lock)
        {
            if (!_positions.TryGetValue(symbolId, out var pos) || pos.NetLots == 0 || !_symbols.TryGetValue(symbolId, out var sym))
                return null;

            long prevNet = pos.NetLots;
            Side flipSide = prevNet > 0 ? Side.Sell : Side.Buy;
            long qty = Math.Abs(prevNet);

            // Cancel working orders & flatten existing position first
            for (int i = _workingOrders.Count - 1; i >= 0; i--)
            {
                if (_workingOrders[i].SymbolId == symbolId)
                {
                    var o = _workingOrders[i];
                    o.Status = OrderStatus.Canceled;
                    _workingOrders.RemoveAt(i);
                    RecordHistoryLocked(o);
                }
            }
            Volatile.Write(ref _workingCount, _workingOrders.Count);

            long fillPrice = flipSide == Side.Sell
                ? (bestBid > 0 ? bestBid : lastPrice)
                : (bestAsk != long.MaxValue ? bestAsk : lastPrice);
            if (fillPrice <= 0)
                fillPrice = pos.AvgEntryTicks;

            var closeOrder = CreateOrderLocked(symbolId, flipSide, OrderType.Market, qty, fillPrice, 0);
            FillOrderLocked(closeOrder, fillPrice, sym);
            RecordHistoryLocked(closeOrder);

            var openOrder = CreateOrderLocked(symbolId, flipSide, OrderType.Market, qty, fillPrice, 0);
            FillOrderLocked(openOrder, fillPrice, sym);
            RecordHistoryLocked(openOrder);
            SpawnBracketIfConfiguredLocked(openOrder, fillPrice, bracket);
            RefreshOpenPositionCountLocked();
            return openOrder;
        }
    }

    public void ResetPaperState()
    {
        lock (_lock)
        {
            _workingOrders.Clear();
            Volatile.Write(ref _workingCount, 0);
            foreach (var pos in _positions.Values)
            {
                pos.NetLots = 0;
                pos.AvgEntryTicks = 0;
                pos.UnrealizedPnl = 0;
            }
            Volatile.Write(ref _openPositionCount, 0);
        }
    }

    public void OnMarketUpdate(int symbolId, long bestBid, long bestAsk, long lastTrade)
    {
        lock (_lock)
        {
            if (lastTrade > 0)
                _lastPrices[symbolId] = lastTrade;

            if (!_symbols.TryGetValue(symbolId, out var sym))
                return;

            for (int i = _workingOrders.Count - 1; i >= 0; i--)
            {
                if (i >= _workingOrders.Count) continue;
                var o = _workingOrders[i];
                if (o.SymbolId != symbolId) continue;

                bool triggered = o.Type switch
                {
                    OrderType.Limit => (o.Side == Side.Buy && ((bestAsk != long.MaxValue && bestAsk <= o.PriceTicks) || (lastTrade > 0 && lastTrade <= o.PriceTicks)))
                                    || (o.Side == Side.Sell && ((bestBid > 0 && bestBid >= o.PriceTicks) || (lastTrade > 0 && lastTrade >= o.PriceTicks))),
                    OrderType.Stop => (o.Side == Side.Buy && lastTrade > 0 && lastTrade >= o.PriceTicks)
                                   || (o.Side == Side.Sell && lastTrade > 0 && lastTrade <= o.PriceTicks),
                    _ => false
                };

                if (triggered)
                {
                    long fillPrice = o.Type == OrderType.Limit ? o.PriceTicks : lastTrade;
                    FillOrderLocked(o, fillPrice, sym);
                    _workingOrders.RemoveAt(i);
                    RecordHistoryLocked(o);
                    if (o.OcoGroupId > 0)
                        i -= CancelOcoSiblingsLocked(o.OcoGroupId, o.OrderId, i);
                }
            }

            Volatile.Write(ref _workingCount, _workingOrders.Count);

            if (_positions.TryGetValue(symbolId, out var pos) && pos.NetLots != 0)
            {
                long mark = lastTrade > 0 ? lastTrade : (pos.NetLots > 0 ? bestBid : bestAsk);
                if (mark > 0 && mark != long.MaxValue)
                    pos.UnrealizedPnl = (mark - pos.AvgEntryTicks) * sym.TickSize * (pos.NetLots * sym.LotStep);
            }
        }
    }

    public int CopyWorkingOrders(int? symbolId, Span<OrderSnapshot> dest)
    {
        if (dest.IsEmpty) return 0;
        lock (_lock)
        {
            int written = 0;
            for (int i = 0; i < _workingOrders.Count && written < dest.Length; i++)
            {
                var o = _workingOrders[i];
                if (symbolId is not null && o.SymbolId != symbolId.Value) continue;
                dest[written++] = new OrderSnapshot
                {
                    OrderId = o.OrderId,
                    SymbolId = o.SymbolId,
                    Side = o.Side,
                    Type = o.Type,
                    PriceTicks = o.PriceTicks,
                    QuantityLots = o.QuantityLots,
                    Status = o.Status,
                    OcoGroupId = o.OcoGroupId
                };
            }
            return written;
        }
    }

    public bool TryGetPositionSnapshot(int symbolId, out PositionSnapshot snap)
    {
        lock (_lock)
        {
            if (_positions.TryGetValue(symbolId, out var p))
            {
                snap = new PositionSnapshot
                {
                    SymbolId = p.SymbolId,
                    NetLots = p.NetLots,
                    AvgEntryTicks = p.AvgEntryTicks,
                    RealizedPnl = p.RealizedPnl,
                    UnrealizedPnl = p.UnrealizedPnl
                };
                return true;
            }
            snap = default;
            return false;
        }
    }

    public (List<Order> Working, List<Position> Positions, List<Order> RecentHistory, double TotalRealized, double TotalUnrealized) GetSnapshot()
    {
        lock (_lock)
        {
            var working = new List<Order>(_workingOrders.Count);
            for (int i = 0; i < _workingOrders.Count; i++)
            {
                var o = _workingOrders[i];
                working.Add(new Order
                {
                    OrderId = o.OrderId,
                    SymbolId = o.SymbolId,
                    Side = o.Side,
                    Type = o.Type,
                    PriceTicks = o.PriceTicks,
                    QuantityLots = o.QuantityLots,
                    FilledLots = o.FilledLots,
                    Status = o.Status,
                    OcoGroupId = o.OcoGroupId,
                    RejectReason = o.RejectReason
                });
            }

            var positions = new List<Position>(_positions.Count);
            double r = 0, u = 0;
            foreach (var p in _positions.Values)
            {
                r += p.RealizedPnl;
                u += p.UnrealizedPnl;
                positions.Add(new Position
                {
                    SymbolId = p.SymbolId,
                    NetLots = p.NetLots,
                    AvgEntryTicks = p.AvgEntryTicks,
                    RealizedPnl = p.RealizedPnl,
                    UnrealizedPnl = p.UnrealizedPnl
                });
            }

            int histTake = Math.Min(30, _historyOrders.Count);
            var history = new List<Order>(histTake);
            for (int i = _historyOrders.Count - 1; i >= _historyOrders.Count - histTake; i--)
                history.Add(_historyOrders[i]);

            return (working, positions, history, r, u);
        }
    }

    private Order CreateOrderLocked(int symbolId, Side side, OrderType type, long qty, long priceTicks, long ocoGroupId) =>
        new()
        {
            OrderId = _nextOrderId++,
            SymbolId = symbolId,
            Side = side,
            Type = type,
            PriceTicks = priceTicks,
            QuantityLots = qty,
            Status = OrderStatus.Working,
            CreatedNs = UnixClock.NowNs(),
            OcoGroupId = ocoGroupId
        };

    private Order RejectLocked(int symbolId, Side side, OrderType type, long qty, long priceTicks, string reason)
    {
        var rejected = new Order
        {
            OrderId = _nextOrderId++,
            SymbolId = symbolId,
            Side = side,
            Type = type,
            PriceTicks = priceTicks,
            QuantityLots = qty,
            Status = OrderStatus.Rejected,
            CreatedNs = UnixClock.NowNs(),
            RejectReason = reason
        };
        RecordHistoryLocked(rejected);
        return rejected;
    }

    private void RecordHistoryLocked(Order order)
    {
        if (_historyOrders.Count >= MaxHistoryEntries)
            _historyOrders.RemoveAt(0);
        _historyOrders.Add(order);
    }

    private double ComputeTotalPnlLocked()
    {
        double total = 0;
        foreach (var p in _positions.Values)
            total += p.RealizedPnl + p.UnrealizedPnl;
        return total;
    }

    private void SpawnBracketIfConfiguredLocked(Order entry, long fillPriceTicks, BracketConfig? bracket)
    {
        if (bracket is not { } b || (b.StopLossTicksOffset <= 0 && b.TakeProfitTicksOffset <= 0))
            return;

        Side exitSide = entry.Side == Side.Buy ? Side.Sell : Side.Buy;
        long ocoId = _nextOcoGroupId++;

        if (b.StopLossTicksOffset > 0)
        {
            long slPrice = entry.Side == Side.Buy
                ? Math.Max(1, fillPriceTicks - b.StopLossTicksOffset)
                : fillPriceTicks + b.StopLossTicksOffset;
            _workingOrders.Add(CreateOrderLocked(entry.SymbolId, exitSide, OrderType.Stop, entry.QuantityLots, slPrice, ocoId));
        }

        if (b.TakeProfitTicksOffset > 0)
        {
            long tpPrice = entry.Side == Side.Buy
                ? fillPriceTicks + b.TakeProfitTicksOffset
                : Math.Max(1, fillPriceTicks - b.TakeProfitTicksOffset);
            _workingOrders.Add(CreateOrderLocked(entry.SymbolId, exitSide, OrderType.Limit, entry.QuantityLots, tpPrice, ocoId));
        }

        Volatile.Write(ref _workingCount, _workingOrders.Count);
    }

    private int CancelOcoSiblingsLocked(long ocoGroupId, long excludingOrderId, int currentIdx)
    {
        int removedBefore = 0;
        for (int i = _workingOrders.Count - 1; i >= 0; i--)
        {
            var o = _workingOrders[i];
            if (o.OcoGroupId == ocoGroupId && o.OrderId != excludingOrderId)
            {
                o.Status = OrderStatus.Canceled;
                _workingOrders.RemoveAt(i);
                RecordHistoryLocked(o);
                if (currentIdx >= 0 && i < currentIdx)
                    removedBefore++;
            }
        }
        return removedBefore;
    }

    private void RefreshOpenPositionCountLocked()
    {
        int n = 0;
        foreach (var p in _positions.Values)
            if (p.NetLots != 0) n++;
        Volatile.Write(ref _openPositionCount, n);
    }

    private void FillOrderLocked(Order order, long fillPriceTicks, SymbolInfo sym)
    {
        order.FilledLots = order.QuantityLots;
        order.AvgFillPriceTicks = fillPriceTicks;
        order.Status = OrderStatus.Filled;

        var pos = _positions[order.SymbolId];
        long signedQty = order.Side == Side.Buy ? order.QuantityLots : -order.QuantityLots;

        if (pos.NetLots == 0)
        {
            pos.NetLots = signedQty;
            pos.AvgEntryTicks = fillPriceTicks;
        }
        else if (Math.Sign(pos.NetLots) == Math.Sign(signedQty))
        {
            Int128 oldAbs = Math.Abs(pos.NetLots);
            Int128 addAbs = Math.Abs(signedQty);
            Int128 newAbs = oldAbs + addAbs;
            pos.AvgEntryTicks = (long)(((Int128)pos.AvgEntryTicks * oldAbs + (Int128)fillPriceTicks * addAbs) / newAbs);
            pos.NetLots += signedQty;
        }
        else
        {
            long closedLots = Math.Min(Math.Abs(pos.NetLots), Math.Abs(signedQty));
            long dir = Math.Sign(pos.NetLots);
            pos.RealizedPnl += dir * (fillPriceTicks - pos.AvgEntryTicks) * sym.TickSize * (closedLots * sym.LotStep);

            long remaining = pos.NetLots + signedQty;
            if (remaining == 0)
            {
                pos.NetLots = 0;
                pos.AvgEntryTicks = 0;
                pos.UnrealizedPnl = 0;
            }
            else if (Math.Sign(remaining) != Math.Sign(pos.NetLots))
            {
                pos.NetLots = remaining;
                pos.AvgEntryTicks = fillPriceTicks;
            }
            else
            {
                pos.NetLots = remaining;
            }
        }

        RefreshOpenPositionCountLocked();
    }
}
