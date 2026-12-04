# Phase 1 Plan: TickForge Tracer Slice

## Scope
Deliver a lean, zero-bloat end-to-end trading workstation and headless benchmark suite on Linux `.NET 10.0`:

1. **`TickForge.Core`** (`src/TickForge.Core/`): Zero-NuGet BCL-only domain, lock-free SPSC `Channel<TickEvent>` engine, `O(1)` `FlatOrderBook` with optimistic `SeqLock`, contiguous `BarSeriesBuffer` with volume profile, `TradingEmulator`, built-in `EmaIndicator`/`VolumeProfileIndicator`, and `AssemblyLoadContext` `PluginLoader`.
2. **`TickForge.Vendors.Binance`** (`src/TickForge.Vendors.Binance/`): Zero-allocation `BinanceVendor` (`ClientWebSocket` + `Utf8JsonReader`) and offline deterministic `SimulatorVendor`.
3. **`TickForge.App`** (`src/TickForge.App/`): Avalonia 11 native Wayland + GPU Skia (`ICustomDrawOperation`) candlestick/volume-profile chart, cumulative DOM ladder with 1-click Limit/Cancel, `LinkingManager`, `HotkeysManager`, and positions/orders blotter.
4. **`TickForge.Cli`** (`src/TickForge.Cli/`): Deterministic `--self-test` suite and 5,000,000-tick `--benchmark` verifying `>= 1,000,000 ticks/sec`, `~0 B/tick` steady-state allocation, and `< 5 µs` p99 DOM snapshot reads.

## Verification
- `dotnet build TickForge.sln -c Release` (0 warnings, 0 errors)
- `dotnet run -c Release --no-build --project src/TickForge.Cli -- --self-test`
- `dotnet run -c Release --no-build --project src/TickForge.Cli -- --benchmark`
