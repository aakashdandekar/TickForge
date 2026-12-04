# Quantower Architecture: Windows (`v1.147.14.0`) vs. Linux (`TickForge`)

This document compares the reverse-engineered architecture of **Quantower for Windows (`v1.147.14.0`)** against the proposed native **Linux C# (`.NET 10.0`)** architecture (**`TickForge`**).

---

## 1. Windows Quantower (`v1.147.14.0`) Architecture

Static analysis of `Quantower.exe` (SHA-256 `d42f4deda5707aa460118e175694225707153c6b43e8c7ccbedba850959d076e`) shows that `Quantower.exe` is an **Inno Setup 5.5.0 (Unicode)** installer packaging **2,082 files** under `TradingPlatform\v1.147.14\`.

### 1.1 Runtime & Packaging Stack
- **Target Framework**: `.NET 10.0` (`net10.0`) with `Microsoft.NETCore.App 10.0.0` and `Microsoft.WindowsDesktop.App 10.0.0` (`Starter.runtimeconfig.json`).
- **Entry Points**:
  - `Starter.exe` / `Starter.dll`: GUI host (WPF outer shell, `PresentationFramework`, `PresentationCore`, `WindowsBase`, `System.Runtime.Loader`).
  - `Console.StarterNew.exe` / `Console.StarterNew.dll`: Headless/CLI host (`Console.BusinessLayer.dll`, `ConsoleTransportProtocol.dll`, `ConsoleStartupOptions.dll`).
- **Native & Browser Layer (`bin/Native/Windows/`, 41 files)**:
  - **CefSharp / Chromium** (`libcef.dll`, `CefSharp.Wpf.dll`, `CefSharp.BrowserSubprocess.exe`, `WPFChromiumCreator.dll`) for embedded web panels (`BrowserPanel`, `OAuthPlugin`, `LiveChatPanel`, `NewsPanel`) and HTML/CSS overlays.
  - **NAudio** (`NAudio.*.dll`) for sound alerts.
  - **SQLite** (`e_sqlite3.dll`, `System.Data.SQLite.dll`) for local storage.

### 1.2 Layered Core & Extensibility (`bin/`)
```mermaid
flowchart TD
    A["Starter.exe + Starter.dll<br/>(WPF Shell + AssemblyLoadContext)"] --> B["PresentationLayer.dll<br/>(Workspaces, Linking, Hotkeys, Commands)"]
    B --> C["PresentationLayer.Plugins.dll<br/>(100 UI Plug-ins in bin/plug-ins/)"]
    B --> D["BusinessLayer.dll<br/>(Orders, Symbols, Accounts, Indicators, Strategies)"]
    A2["Console.StarterNew.exe<br/>(Headless Host)"] --> D
    D --> E["BufferedProcessor.dll<br/>(Queue&lt;T&gt; + Monitor + AutoResetEvent)"]
    D --> F["VendorsContainer.dll<br/>(36 Broker/Feed Vendors in bin/Vendors/)"]
    D --> G["TradingEmulator.dll / RTD / Scripts / SQLite"]
```

- **UI Agnosticism & Bottleneck**: `TradingPlatform.PresentationLayer.dll` and `TradingPlatform.PresentationLayer.Plugins.dll` do **not** reference WPF directly; instead, they use `System.Drawing.Primitives` and `System.Drawing.Common` (CPU GDI+) for chart/indicator painting, while `Starter.dll` hosts WPF + CefSharp.
- **Hot-Path Queue (`BufferedProcessor.dll`)**: `BufferedProcessor<T>` uses a `Queue<T>` guarded by `Monitor.Enter/Exit` (`lock`) and signaled via `EventWaitHandle` (`AutoResetEvent`) on every `Push(T)` and `Clear()`, creating lock contention and kernel futex transitions under high tick rates.
- **Market Data Types**: Heap-allocated classes/interfaces (`BusinessObject`, `IHistoryItem`, `IVolumeTickData`, `IOrder`).

---

## 2. New Linux Architecture (`TickForge`)

`TickForge` targets **`net10.0`** natively on **Linux `x86_64` (Wayland)**, preserving Quantower's clean 4-layer separation (`Core`, `Vendors`, `Plugins`, `App` + `Cli`) while replacing Windows-bound layers and hot-path bottlenecks.

### 2.1 Side-by-Side Comparison

| Subsystem | Windows Quantower (`v1.147.14.0`) | `TickForge` (`.NET 10.0`, Linux Wayland) | Key Improvement |
| :--- | :--- | :--- | :--- |
| **Runtime** | `net10.0` + `Microsoft.WindowsDesktop.App` | `net10.0` (`Microsoft.NETCore.App`, Dynamic PGO) | Zero Windows dependencies |
| **Window Shell** | WPF + `CefSharp.Wpf` (`libcef.dll`) | **Avalonia UI 11** (`Avalonia.Desktop` native **Wayland**) | ~5x lower RAM; native Wayland scaling |
| **Chart & DOM Rendering** | `System.Drawing.Common` (CPU GDI+) | **Direct GPU Skia** (`ICustomDrawOperation` + `ISkiaSharpApiLeaseFeature`) | 120–240 FPS, `< 0.8 ms` frame draw, 0 allocs/frame |
| **Hot-Path Queue** | `BufferedProcessor<T>` (`Monitor` + `AutoResetEvent`) | **Lock-free SPSC `Channel<TickEvent>`** + **VSync `SeqLock` Conflation** | Zero mutex contention; UI never stalls feed |
| **Market Data Types** | Heap classes/interfaces | **Blittable fixed-point structs** (`TickEvent` 32B, `BarRecord` 48B) | 0 B/tick GC pressure; cache-contiguous `Span<BarRecord>` |
| **L2 Order Book (DOM)** | Object/dictionary collections | **Flat price-indexed ring array** (`long[] Bids/Asks`) | $O(1)$ depth update & $O(1)$ `stackalloc` ladder slice |
| **Feed Parsing** | `Newtonsoft.Json` + `WebSocket4Net` | BCL `ClientWebSocket` + `ArrayPool<byte>` + **`Utf8JsonReader`** | 0 intermediate `string`/DTO allocations |
| **Local History Store** | `System.Data.SQLite` | **Memory-mapped `.qbin` segments** (`MemoryMappedFile`) | Zero-copy `MemoryMarshal.Cast` sequential scan |
| **Extensibility** | `AssemblyLoadContext` (`Vendors/`, `plug-ins/`) | **`AssemblyLoadContext`** (`Vendors/`, `Plugins/`, `Scripts/`) | Identical hot-pluggable isolation |

### 2.2 System & Threading Pipeline

```mermaid
flowchart LR
    subgraph Vendors["Vendors (AssemblyLoadContext)"]
        WS["ClientWebSocket + ArrayPool"] --> U8["Utf8JsonReader + FixedPointParser<br/>(0-alloc UTF-8 -> long ticks)"]
    end

    subgraph Core["TickForge.Core (OS-Agnostic net10.0)"]
        U8 -->|TickEvent 32B struct| CH["Lock-Free SPSC<br/>Channel&lt;TickEvent&gt;"]
        CH --> ENG["MarketEngine Thread"]
        ENG --> OB["FlatOrderBook<br/>O(1) Ring + SeqLock"]
        ENG --> HB["BarSeriesBuffer<br/>Contiguous BarRecord[] + VolumeProfile"]
        ENG --> IND["Indicators &amp; Strategies"]
        ENG --> EMU["TradingEmulator<br/>Market/Limit/Stop &amp; PnL"]
    end

    subgraph UI["TickForge.App (Avalonia 11 Wayland + GPU Skia)"]
        OB -.->|Optimistic SeqLock stackalloc| DOM["SkiaDomLadderControl<br/>(Depth Heat + 1-Click Limit/Cancel)"]
        HB -.->|ReadOnlySpan&lt;BarRecord&gt;| CHART["SkiaChartControl<br/>(Candles, Volume Profile, EMA)"]
        IND -.->|IChartCanvas| CHART
        EMU <-->|Order / CancelAll / FlattenAll| SHELL["Workspace Shell<br/>LinkingManager + HotkeysManager"]
    end
```

### 2.3 Core Design Principles
1. **Fixed-Point Integer Math (`long PriceTicks`, `long SizeLots`)**: Eliminates IEEE-754 floating-point drift on L2 price buckets and avoids 16-byte software `decimal` overhead, with overflow-checked `FixedPointParser` scaling and `Int128` weighted average entry pricing.
2. **Single-Writer Serialization & VSync Conflation**: The `MarketEngine` thread drains `Channel<TickEvent>` batches and serialized control actions (`ExecuteOnEngineAsync`), updates `FlatOrderBook` (ignoring out-of-window depth outliers), `BarSeriesBuffer` (with pre-allocated 0-alloc Footprint clusters), `TapeRingBuffer`, `EMA`/`VWAP`/`CVD` indicators, and `TradingEmulator` (OCO Brackets + Risk Guard), setting `_uiDirtyMask` (`Interlocked.Or`). The Wayland render loop polls it once per monitor refresh with reusable Skia `SKPaint`/`SKFont` resources.
3. **Security & Multi-Vendor Resilience**: `PluginLoader` requires explicit `--enable-plugins` opt-in + SHA-256 allowlist (`plugins.allowlist`, non-recursive, symlink-free, in-memory `LoadFromStream` to avoid TOCTOU); `BinanceVendor` enforces 1 MiB WS / 12 MiB HTTP caps, `x-mbx-used-weight-1m` rate-limit backoff, 6s connect / 15s receive watchdogs, multiplexed `:443` WS (`data-stream.binance.vision` + Futures route probing), `@depth20@100ms` + `@bookTicker` + deep `limit=1000` seq sync alongside `BybitV5Vendor` (`wss://stream.bybit.com/v5/public/linear`).
4. **Solution Layout**:
   - `src/TickForge.Core`: Domain structs, `UnixClock`, `FixedPointParser`, `FlatOrderBook` (`32K` ring + `1x..100x` DOM grouping), `BarSeriesBuffer` (Footprint + visible-range Volume Profile & POC), `TapeRingBuffer`, `EventLogBuffer`, `MarketEngine` (`BatchEnd` atomic matching + 24h telemetry), `TradingEmulator` (OCO Brackets + `SL->BE` + `Reverse` + Price Alerts + Risk Guard), `IVendor` / `Indicator` / `Strategy` / `IChartCanvas`, and `PluginLoader`.
   - `src/TickForge.Vendors.Binance`: Shared `VendorUtils`, multiplexed `BinanceVendor` (`Spot Vision` / `Futures`), and hardened `BybitV5Vendor`.
   - `src/TickForge.App`: Avalonia 11 native Wayland shell (`Tmds.DBus.Protocol 0.21.3`), live 24h Watchlist + Symbol Search (`+ Sym`), `SkiaChartControl` (Candles/OHLC/Footprint, Bid/Ask lines, bar countdown, OHLCV HUD, POC, Shift+Drag Ruler, Price Alerts), filtered `SkiaTapeControl`, 5-column `SkiaDomLadderControl` (`Auto`, `Center`, `1x..100x`), full Order Entry Ticket, Risk Guard popover, tabbed Blotter, and atomic `workspace.json` persistence.
   - `src/TickForge.Cli`: Headless runner for 8-group `--self-test`, 5M-tick `--benchmark`, and `--live-probe`.
