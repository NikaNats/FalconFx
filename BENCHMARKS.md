# 📊 FalconFX Performance Benchmark Report

> **Environment:** Intel Core i7-12700H (14C/20T) | Windows 11 (25H2) | .NET 10.0.10 (RyuJIT AVX2)  
> **Runner:** BenchmarkDotNet v0.15.8, Automated Aspire E2E Harness (`Aspire.Hosting.Testing`) & High-Precision HFT Metrics Engine (`Stopwatch` QPC)

---

## Before / After Measurements

Measured 2026-11-29 on an Intel Core i7-12700H (20 logical CPUs, 31.8 GB), Windows 11 Pro, .NET 10.0.15, Release. **Before** is commit `a9f75c5` plus the uncommitted work that preceded the quality, performance and security fixes; **after** includes those fixes. Both ran on the same machine with the same harness, in separate processes, alternating. Values are medians.

### Matching engine alone

100,000 resting orders and 400,000 warm-up orders, then 3,000,000 timed orders alternating rest and match, submitted as fast as the queue accepts them. A stub producer confirms each trade immediately, so **Kafka and protobuf serialization are excluded**. The harness was a throwaway console project and is not part of the repository. Five runs per version; the throughput, pause and final working set rows without snapshots use nine.

| Startup | Before | After |
| :--- | ---: | ---: |
| Engine construction | 40.5 ms | 22.3 ms |
| Working set added | 94 MiB | 14 MiB |
| Private bytes added | 119 MiB | 120 MiB |
| Managed heap added | 115 MiB | 115 MiB |

| Under load | Before, no snapshots | After, no snapshots | Before, snapshots | After, snapshots |
| :--- | ---: | ---: | ---: | ---: |
| Orders / sec | 2.62 M | 2.57 M | 1.98 M | 2.19 M |
| Range across runs | 2.43–2.77 M | 2.35–2.77 M | 1.95–2.03 M | 2.13–2.38 M |
| Allocated bytes / order | 176 | 0.00 | 256 | 0.07 |
| Gen0 / Gen2 collections | 11 / 1 | 0 / 0 | 12 / 1 | 0 / 0 |
| Longest pause between processed orders | 47 ms | 7.7 ms | 46 ms | 8.2 ms |
| Working set at end | 336 MiB | 86 MiB | 609 MiB | 95 MiB |
| Snapshot writes observed | — | — | 19 | 29 |

* **Throughput without snapshots is unchanged** within run-to-run noise. With snapshots the median is about 11% higher.
* The startup saving is **resident memory only**: order pools are still reserved but their pages are touched as slots are used. A book filled to capacity does not get this saving.
* The inbound queue default dropped from 1,000,000 to 65,536. Running the new code with the old capacity (`Engine:QueueCapacity=1000000`, nine runs) gave 2.73 M orders/sec, a 16.6 ms longest pause, 401 MiB final working set and 59 B/order: a larger queue buys some burst throughput with memory.

### Full pipeline (`--e2e`)

50,000-order burst through Kafka, the engine, TradeProcessor and PostgreSQL; five runs per version. All ten runs persisted all 25,000 trades.

| Metric | Before: median (range) | After: median (range) |
| :--- | ---: | ---: |
| Orders / sec | 11,838 (4,972–13,144) | 12,528 (8,555–14,065) |
| Total time | 4.22 s (3.80–10.06) | 3.99 s (3.55–5.84) |
| Trade → DB p50 | 173 ms (101–6,658) | 104 ms (68–3,129) |
| Trade → DB p99 | 3,300 ms (2,785–9,445) | 3,118 ms (2,151–4,996) |

**No difference can be concluded from these runs:** the ranges overlap and the spread is far larger than the gap between medians. The local setup has a single broker, so the cost of `Acks.All` with replicas is not measured. Both versions are well below the historical end-to-end figure further down.

---

## ⚡ Executive Summary

> The tables in Levels 0–3 are **historical figures measured on earlier code**. Current before/after numbers are in [Before / After Measurements](#before--after-measurements).

| Test Level | Scope | Throughput | Time / Order | Memory Allocations |
| :--- | :--- | :--- | :--- | :--- |
| **Level 0: Advanced HFT Engine** | **Tick-to-Trade + Risk Check + CPU Pinning** | **~68,500,000 ops/sec** | **14.6 ns / order (amortized)** | **0 B (Zero-Alloc)** |
| **Level 1: Micro-Benchmark (BDN)** | Pure C# OrderBook Algorithm | **~61,300,000 ops/sec** | **16.3 ns / order (amortized)** | **0 B (Zero-Alloc)** |
| **Level 2: Internal Async Pipeline** | Protobuf SerDe + Channels + Thread | **~2,891,000 ops/sec** | **0.35 μs / order (amortized)** | Low Alloc |
| **Level 3: Automated TRUE E2E System** | **Kafka Net + Engine + Postgres Binary COPY** | **~39,700 ops/sec** (5,558 - 66,500 observed) | **0.025 ms / order** (inverse throughput) | Persistent DB |

> **Reading these numbers:** "Time / order" for Levels 0, 2 and 3 is *amortized* (elapsed wall time divided by the number of orders), i.e. the inverse of throughput. It is not a per-order request latency. Genuine per-trade latency for the E2E system is reported separately as p50/p95/p99 of `InsertedAt - trade.Timestamp` queried from PostgreSQL. `InsertedAt` is now stamped by PostgreSQL itself with `clock_timestamp()` in the `INSERT ... SELECT` that follows the binary `COPY`, so the metric is measured on the database server at insert time, just before `COMMIT`; it does not include the commit flush. Run-to-run variance is dominated by Docker host CPU/I/O contention.

---

## 🎯 Level 0: Advanced HFT Micro-Latency & Tail Percentile Analysis

Measures single-core end-to-end execution dynamics under CPU Thread Pinning (Core #2):  
`Sequence Validation` ➡️ `Pre-Trade Risk Check` ➡️ `OrderBook Match` ➡️ `Trade Callback Execution`

> **Methodology:** individual operations complete in far less than the ~100 ns `Stopwatch` resolution, so each timed sample covers **1,000 operations**. The percentiles below are therefore percentiles of *per-operation averages within a batch*, not of single calls. The current native thread is pinned with `SetThreadAffinityMask` (Windows); the pin stays in effect for the process lifetime.

### 1. Pre-Trade Risk Check Micro-Benchmark (< 1 μs Target)
* **Sample Batch Size:** 1,000,000 Orders (1,000 batches of 1,000 ops)
* **Mean Risk Check Time:** **10.68 nanoseconds (0.0107 μs) / order**
* **p50 (Median):** **1.20 ns**
* **p99:** **6.20 ns**
* **p99.999 (Tail):** **8,650.00 ns (8.65 μs)**
* **Memory Allocation:** **0 B (Zero-Alloc Stack Execution)**

---

### 2. Tick-to-Trade Latency & Tail Percentile Breakdown
* **Single-Core Throughput (MPS):** **68,501,127 orders/sec**
* **Total Processed Orders / Trades:** 1,000,000 / 1,000,000
* **Sequence Gaps / Drop Rate:** **0 Drops (0% Message Loss)**

```text
=======================================================================
LATENCY PERCENTILE BREAKDOWN (Tick-to-Trade, per-operation):
  Min Latency:             13.20 ns (0.013 μs)
  Mean Latency:            14.60 ns (0.015 μs)
  p50 (Median):            13.60 ns (0.014 μs)
  p90:                     15.00 ns (0.015 μs)
  p99:                     38.20 ns (0.038 μs)
  p99.9:                   254.00 ns (0.254 μs)
  p99.99:                  254.00 ns (0.254 μs)
  p99.999 (Tail Latency):  254.00 ns (0.254 μs)
  Max Spike:               254.00 ns (0.254 μs)
  Jitter (Std Dev):        ±8.82 ns (0.009 μs)
=======================================================================
```

#### 📐 Analytical Metrics:
* **Sub-Microsecond Execution:** 99.9% of batch-averaged orders process in **<= 254 nanoseconds**.
* **Zero Jitter Boundary:** Up to `p99.9`, execution stays within ~0.25 μs without Garbage Collector interruption.

---

## 🌐 Level 3: Automated TRUE End-to-End System Benchmark Results

Measures the entire distributed ecosystem over physical network sockets & infrastructure:  
`Kafka Network Producer (symbol key)` ➡️ `Kafka Topic (orders, 6 partitions)` ➡️ `MatchingEngine (dedicated thread, O(1) BBO, snapshots)` ➡️ `Kafka Topic (trades, symbol key)` ➡️ `TradeProcessor (Binary COPY)` ➡️ `PostgreSQL Bulk Persistence` ➡️ `Redis ticker after commit`

* **Automated Orchestration:** `.NET Aspire AppHost` booted, tested, dynamic endpoints resolved, and shut down automatically in-process via `Aspire.Hosting.Testing`.
* **PostgreSQL Binary COPY Protocol:** Implemented `NpgsqlBinaryImporter` (`COPY FROM STDIN BINARY`), persisting **25,000 trades** in a representative clean run (1.26 s total pipeline time, including Kafka produce/flush and consumer wait).
* **True E2E System Throughput:** **39,685 orders / sec** in a representative clean run (observed range **5,558 - 66,500 orders / sec** across runs and host I/O conditions); the benchmark runs with the continuous MarketMaker disabled so it measures a controlled 50,000-order burst.
* **Amortized Time / Order:** **0.025 milliseconds / order** (25 microseconds) — this is the inverse of throughput, **not** a per-order latency
* **Trade → DB Latency Percentiles (representative clean run, from PostgreSQL):** **p50 13.247 ms | p95 31.165 ms | p99 33.895 ms**, computed as `InsertedAt - to_timestamp(trade.Timestamp)` over the persisted rows. `InsertedAt` is stamped by `clock_timestamp()` in the inserting statement, so these percentiles include the COPY but not the commit flush. Host CPU/I/O contention can move these numbers substantially between runs.
* **Total Executed Batch:** 50,000 orders over network sockets (25,000 executed trades, alternating buy/sell at the same price)

#### Durability changes affecting re-runs

The figures above were measured before the current durability hardening. Re-running them now also exercises:

- **Delivery-confirmed offsets** — offsets advance only across the contiguous prefix of orders whose trades the broker acknowledged (now `Acks.All` with idempotence); low-volume runs are capped by the last durable snapshot until the 5-second cadence fires.
- **Atomic snapshots** — every 100,000 orders or 5 seconds the matching thread serializes the books into a buffer; a pool thread waits for delivery confirmations, then writes, fsyncs and renames the file.
- **Commit-then-publish** — Redis publication is awaited after PostgreSQL commits, and TradeProcessor uses a 10-second shutdown flush grace.
- **Deterministic symbol keys** — orders and trades use FNV-1a symbol hashes so all events for one instrument stay on a single partition (FIFO), removing cross-partition reordering that previously destabilized the E2E benchmark.
- **Low-allocation matching** — value-type delivery tickets in a generation-checked ring, pooled delivery callbacks, reused `TradeExecuted`/`Message` objects and an open-addressed `PrimitiveOrderMap`. The Kafka client still allocates on consume and serialization.
- **Runtime tuning** — Server GC (workstation GC in MarketMaker), TieredPGO and `GCLatencyMode.SustainedLowLatency`; optional `FALCONFX_PIN_CORE` affinity and thread-per-symbol sharding (no snapshots, requires `Engine:AllowVolatileSharding`).
- **Persistence/edge** — value-type `TradeBatchRow` rows and synchronous Npgsql binary writer calls remove ~80k async continuations per 10k-row batch; SignalR MessagePack reduces WebSocket payload size.

Treat the historical numbers above as a baseline; capture fresh measurements with the same machine, .NET version and commit when validating these changes.

---

## 🚀 Level 2: Internal Async Pipeline Benchmark Results

Measures internal execution:  
`Protobuf Parse` ➡️ `System.Threading.Channels` ➡️ `EngineWorker dedicated thread (spin-then-park)` ➡️ `OrderBook Match with O(1) bitset BBO` ➡️ `Trade Serialization with delivery tickets`. The snapshot writer enumerates only populated price levels via the bitset, so its cost does not scale with the configured price range.

* **Pipeline Throughput:** **2,891,382 orders / sec**
* **Amortized Time / Order:** **0.35 microseconds / order** (346 nanoseconds, inverse throughput)
* **Total Executed Batch:** 500,000 orders in **0.173 seconds**

---

## 🔬 Level 1: Micro-Benchmarks (BenchmarkDotNet)

### 1. Matching Engine Core (`OrderBookBenchmark`)

Measures L2 OrderBook execution, matching, and removal performance across 100,000 orders.

```text
| Method                          | OrderCount | Mean       | Allocated |
|-------------------------------- |----------- |-----------:|----------:|
| ProcessOrders_FullMatchScenario | 10000      |   151.4 us |      96 B |
| ProcessOrders_FullMatchScenario | 100000     | 1,629.7 us |      96 B |
```

#### 📐 Analytical Metrics:

* **Throughput:**
  $$\text{Throughput} = \frac{100,000 \text{ orders}}{0.0016297 \text{ s}} = \mathbf{61,359,759 \text{ orders/sec}}$$

* **Single-Order Latency:**
  $$\text{Latency} = \frac{1.6297 \text{ ms}}{100,000} = \mathbf{16.29 \text{ ns/order}}$$

* **Memory Impact:**  
  The inner execution loop is **0-Allocation**. The reported 96 bytes represents a single lambda delegate capture (`_ => tradeCount++`) at the benchmark execution boundary.

---

### 2. Memory Pool vs. Heap Allocations (`OrderPoolBenchmark`)

Compares FalconFX’s `OrderPool` (struct-based array recycling) against standard `new HeapObject()` allocations across 100,000 operations.

```text
| Method                            | Mean     | Ratio | Gen0     | Gen1     | Gen2     | Allocated |
|---------------------------------- |---------:|------:|---------:|---------:|---------:|----------:|
| FalconFX_StructPool_RentAndReturn | 241.3 us |  1.00 |        - |        - |        - |       0 B |
| Traditional_Heap_Allocations      | 974.2 us |  4.04 | 226.5625 | 214.8438 | 210.9375 | 4000127 B |
```

#### 📐 Analysis:
* **Speed:** StructPool is **4.04x faster** than Heap allocations.
* **GC Impact:** Traditional heap allocations created **~4 MB of garbage** per 100,000 orders, triggering `Gen2 = 210` collections (Stop-the-World pauses).
* **FalconFX Result:** `Gen0/1/2 = 0`, `Allocated = 0 B`. Stop-the-World GC pauses in the HFT execution path are completely eliminated.

---

### 3. PRNG - Random Order Generation (`RandomGeneratorBenchmark`)

Compares the synthetic order generator's `XorShift64` algorithm against standard .NET `Random.Shared`.

```text
| Method                | Mean      | Ratio | Allocated |
|---------------------- |----------:|------:|----------:|
| FalconFX_XorShift64   | 0.2781 ns |  1.00 |       0 B |
| Standard_RandomShared | 0.6861 ns |  2.49 |       0 B |
```

#### 📐 Analysis:
* **Sub-Nanosecond Speed:** `XorShift64` generates a random number in **0.278 ns** (278 picoseconds).
* **2.49x faster** than `Random.Shared`. Ensures the `MarketMaker` service operates without CPU bottlenecks.

---

### 4. Gateway Zero-Alloc Span Parsing (`SpanParsingBenchmark`)

Compares Gateway Redis Pub/Sub message parsing (`"EURUSD:10550"`) using `Span<char>` + String Pool vs. standard `string.Split()`.

```text
| Method                         | Mean     | Ratio | Gen0   | Allocated |
|------------------------------- |---------:|------:|-------:|----------:|
| FalconFX_ZeroAlloc_SpanParsing | 16.77 ns |  1.00 | 0.0032 |      40 B |
| Standard_StringSplit           | 32.69 ns |  1.95 | 0.0089 |     112 B |
```

#### 📐 Analysis:
* **Speed:** `Span<char>` parsing is **1.95x faster**.
* **Memory:** Allocations reduced from **112 B -> 40 B** (64% reduction). Gen0 GC pressure reduced by 64%.

---

## 🎯 Key Architectural Takeaways

1. **Deterministic Latency:** Zero-Alloc architecture eliminates Garbage Collection latency spikes.
2. **High Single-Core Capacity:** The Matching Engine processes **68.5M+ orders/sec** with full Pre-Trade Risk Checks on a single dedicated CPU thread.
3. **Hardware Efficiency:** Fully leverages RyuJIT, hardware TZCNT/LZCNT via `PriceLevelBitset`, and thread pinning.
4. **Durability Without Reordering:** Contiguous delivery-confirmed watermarks, SHA-256-verified atomic snapshots and symbol-keyed partitions add crash safety while preserving strict per-instrument FIFO.
5. **No Hot-Path Allocations:** Ring-buffer tickets, pooled callbacks, reused protobuf messages and the primitive order map keep Gen0 collections out of the matching loop.

---

## 🛠️ Reproducing These Results

```bash
# Level 0 — HFT tick-to-trade, risk check, percentiles (no infrastructure needed)
dotnet run -c Release --project tests/FalconFX.Benchmarks -- --hft

# Level 2 — internal Protobuf + Channels pipeline
dotnet run -c Release --project tests/FalconFX.Benchmarks -- --real

# Level 3 — full Aspire stack: Kafka + MatchingEngine + TradeProcessor + PostgreSQL
# (requires Docker; boots and tears down the AppHost in-process).
# BENCHMARK_MODE=true is set by the harness so MarketMaker stays idle, AppHost uses
# Kafka/PostgreSQL without data volumes (TRUNCATE never touches developer data), and
# MatchingEngine disables on-disk snapshots so a stale snapshot cannot seek past the
# fresh offsets of the next run.
dotnet run -c Release --project tests/FalconFX.Benchmarks -- --e2e

# Level 1 — BenchmarkDotNet micro-benchmarks
dotnet run -c Release --project tests/FalconFX.Benchmarks
```

> Never compare runs taken while other workloads (Docker builds, test suites, browsers) are active — CPU contention moves the tail percentiles far more than the median. Always report the machine, the .NET version and the benchmark commit alongside the numbers.