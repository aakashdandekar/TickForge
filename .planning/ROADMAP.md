# TickForge Roadmap

**Target Runtime**: `.NET 10.0` (`net10.0`), Linux `x86_64` Native Wayland (`wayland-1`)

## Phases

### Phase 1: Tracer Slice (Completed)
- **Delivered**: Lock-free `Channel<TickEvent>` engine, `O(1)` `FlatOrderBook` + `SeqLock`, `BarSeriesBuffer`, `TradingEmulator`, `BinanceVendor`, `SimulatorVendor`, native Wayland Avalonia 11 + GPU Skia Chart & DOM Ladder, and CLI `--self-test` / `--benchmark` (`17.25M ticks/sec`, `0 B/tick`).

### Phase 2: Audit Fixes, Security Hardening & Core Quantower Parity (Completed)
- **Wave 1 (Correctness, Security & Live Feeds)**: Multiplexed `:443` `BinanceVendor` (`Spot Vision` / `Futures` auto-probe, `6s` connect / `15s` receive watchdogs, `x-mbx-used-weight-1m` backoff, `@depth20@100ms` + `@bookTicker` + `limit=1000` seq sync, `@kline` taker-buy delta, `@miniTicker` 24h stats, `/exchangeInfo` symbol precision & search), hardened `BybitV5Vendor`, `SimulatorVendor` removed completely, `BatchEnd` atomic L2 matching, OCO fix, and TOCTOU-free `PluginLoader.LoadFromStream`.
- **Wave 2 (GPU Skia UX Polish)**: Reusable Skia paints/fonts, right-aligned `1000`-bar Chart (`Candles`/`Bars`/`Footprint`), Bid/Ask lines, bar countdown, OHLCV+Delta HUD, Price Alerts, Shift+Drag Ruler, DOM `Auto`/`Center`/`1x..100x` grouping, Tape min-size filter & Delta flow bar.
- **Wave 3 (Quantower Order Entry & Resilience)**: Zero-alloc Watchlist (`+ Sym` live search), Order Entry Ticket (`Mkt`/`Lmt`/`Stp`, base Qty, `Reverse`, `SL->BE`), Risk Guard settings, tabbed Blotter, and atomic `workspace.json` persistence.

### Phase 3: `.qbin` Persistence, Market Replay & Roslyn Scripting
- Memory-mapped `.qbin` historical storage, `1x`–`100x` `MarketReplay`, and collectible `AssemblyLoadContext` Roslyn C# script hot-reload.

### Phase 4: Multi-Broker Execution & Multi-Monitor Layouts
- Authenticated exchange/broker order routing and multi-window saved layouts.
