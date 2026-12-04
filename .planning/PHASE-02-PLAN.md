# Phase 2 Plan: Audit Fixes, Security Hardening & Quantower Parity

## Wave 1: Bug Fixes, Security & Bulletproof Feeds
1. **Build & Security**: Pin `Tmds.DBus.Protocol` `0.21.2`, remove `NU1903` suppression, remove `AllowUnsafeBlocks`, gate `PluginLoader` behind explicit SHA-256 allowlist + top-level non-symlink scan.
2. **Core Correctness**: `UnixClock.NowNs()` (Unix epoch ms * 1e6), `FixedPointParser` overflow & tick-scale division, `FlatOrderBook` far-depth ignore + trade-only `RecenterIfNeeded`, `MarketEngine.ExecuteOnEngineAsync` single-writer serialization, `TradingEmulator` `$0` reject + `Int128` entry avg + `FlattenAll` per-symbol pricing + 2k history cap.
3. **Live Feeds**: `BinanceVendor` REST snapshot + `U/u/pu` sync + Spot/proxy fallback + 1 MiB frame / 2 MiB HTTP caps + jitter backoff + diagnostics; new `BybitV5Vendor` (`wss://stream.bybit.com/v5/public/linear`).

## Wave 2 & 3: Zero-Alloc UI & Quantower Features
1. Reusable Skia paints/fonts, clamped scroll, time axis + crosshair HUD, 5-column cumulative DOM (`CBID | BID | PRICE | ASK | CASK`).
2. `BarSeriesBuffer` pre-allocated Footprint ring + `SkiaChartControl` `Bid x Ask` cluster mode.
3. `TapeRingBuffer` + `SkiaTapeControl` (Time & Sales), `EventLogBuffer`, `Watchlist` panel, `VwapIndicator` + `CvdIndicator`.
4. `TradingEmulator` OCO Brackets (`SL`/`TP`) + Risk Guard (`MaxPositionLots`, `MaxDailyLoss`), tabbed Blotter, and `workspace.json` persistence.
