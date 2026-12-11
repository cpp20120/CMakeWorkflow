# CMakeWorkflow resource and performance baseline

The measured product revision is `1567bcd8216416854c93ca70050b16f8efcd36ef`. The benchmark changes extend the existing C# performance executable and leave the product and its dependency graph unchanged.

[Machine-readable summary](results/cachyos-1567bcd.json) · [Scaling curves](results/linux-scaling.png)

## Linux measurement environment

Measured on 2026-12-11 on CachyOS x64, kernel `7.3.6-3-cachyos`, AMD Ryzen 7 6800H with 8 cores and 16 logical CPUs. The host had 30.5 GiB RAM and 11.5 GiB available at the start of the CLI section. The CPU governor was `powersave`, with boost enabled. Product and benchmark were built in Release using .NET SDK 10.0.114 and runtime 10.0.14. The native toolchain used CMake 4.5.1, Ninja 1.13.2 and Clang 23.1.5. GNU time was 1.10 and perf was 7.3.6-1. The benchmark runner inherited the default .NET runtime tuning. CLI and real-workload inputs were on ext4 on NVMe. The existing synthetic and durable campaigns use the system temporary directory, which was tmpfs. The machine was shared with desktop workloads, and filesystem cache residency was uncontrolled.

## CLI startup and command latency

Seven new-process launches per cell after two unreported warmups, alternating runtime order. Wall time is median (min–max), in milliseconds. Peak RSS is the highest GNU time observation per variant, in MiB.

| Command | Framework-dependent wall ms | NativeAOT wall ms | Peak RSS framework / NativeAOT |
| --- | ---: | ---: | ---: |
| `--help` usage output | 27.3 (25.9–34.4) | 16.3 (13.9–16.9) | 35.2 / 35.5 |
| `--version` usage output | 27.7 (26.4–28.6) | 15.8 (15.2–16.4) | 35.2 / 35.2 |
| Environment plan | 180.2 (174.8–201.1) | 37.5 (37.0–44.5) | 60.1 / 50.1 |
| Catalog list, one registered workspace | 104.1 (100.2–117.5) | 17.7 (17.4–25.0) | 50.4 / 44.6 |
| Workflow plan, 16 nodes | 159.6 (159.3–175.1) | 20.4 (19.8–29.3) | 57.1 / 49.0 |
| History run list, populated database | 123.7 (119.6–133.6) | 18.5 (17.3–26.8) | 51.5 / 44.2 |
| Recorded workflow report | 211.8 (204.1–216.0) | 23.5 (20.3–30.1) | 64.4 / 51.5 |

On this revision both flags take the usage route and return exit 2 with 11,217 bytes on stderr. All other rows returned zero with identical output sizes across runtimes. The usage route approximates the cost of starting the CLI and emitting help. This baseline does not provide a successful version command or a controlled cold-cache measurement.

## Persistent, stdio and embedded Host

The initial listener became reachable in 163.6 ms for the framework-dependent Host and 33.2 ms for NativeAOT. The median cold CLI invocation of `host status` against those existing instances was 209.8 and 24.2 ms. Host memory, descriptor and thread columns below use the last sample in each window. CPU is the window's process CPU time divided by wall time, as a percentage of one logical CPU. Each pair is framework-dependent / NativeAOT.

| State | RSS MiB | PSS MiB | FDs | Threads | CPU % |
| --- | ---: | ---: | ---: | ---: | ---: |
| No clients (20 s) | 75.0 / 53.9 | 33.3 / 51.4 | 181 / 10 | 16 / 7 | 0.60 / 0.00 |
| 1 initialized clients | 81.0 / 56.4 | 38.6 / 53.9 | 187 / 11 | 15 / 11 | 2.39 / 0.00 |
| 4 initialized clients | 105.6 / 73.8 | 57.9 / 67.0 | 190 / 14 | 17 / 13 | 10.75 / 0.00 |
| 8 initialized clients | 121.9 / 82.9 | 73.7 / 76.1 | 196 / 18 | 22 / 17 | 22.90 / 0.00 |
| 16 initialized clients | 136.0 / 92.3 | 87.8 / 85.3 | 204 / 26 | 25 / 20 | 11.14 / 0.00 |
| 1 registered workspaces | 163.2 / 116.7 | 115.0 / 109.6 | 204 / 26 | 34 / 29 | 0.40 / 0.00 |
| 10 registered workspaces | 159.3 / 116.8 | 111.1 / 109.7 | 204 / 26 | 34 / 29 | 0.00 / 0.00 |
| 100 registered workspaces | 158.7 / 115.2 | 110.5 / 108.2 | 204 / 26 | 14 / 10 | 0.00 / 0.00 |
| After disconnect (20 s) | 158.8 / 115.0 | 110.5 / 107.9 | 188 / 10 | 12 / 7 | 0.15 / 0.00 |

The 16 initialized connections share one workload workspace. Catalog rows use the same connections while the registered catalog grows. The SDK verified 1, 10 and 100 entries without opening a session in each registered workspace. Catalog files grew from about 117 KiB to 384 KiB. CPU in the five-second connection windows includes work finishing after prior request waves, such as managed runtime warmup. The no-client startup window included 2.86 MiB of block reads for the framework-dependent Host and zero observed for NativeAOT. Both post-disconnect windows showed zero block reads and writes. Private clean plus dirty was 31.4 / 51.4 MiB at first idle and 108.3 / 107.8 MiB after the request waves. The initial RSS advantage coexists with a higher proportion of privately held pages in the NativeAOT process.

The private stdio Host, sampled with pipes open and no initialized session, used a median 65.0 / 48.7 MiB RSS over seven launches. The embedded `LocalDeveloperHost` took 6.15 ms median to start and initialize its SDK connection in the already-running benchmark process. Its median allocation delta through the first operations-list request was 0.85 MiB. The process RSS includes the benchmark caller.

A separate 20-second `dotnet-counters` session on the framework-dependent Host recorded 18 one-second allocation intervals ranging from 28,952 to 89,536 bytes/s and zero observed Gen 0–2 collections or GC pauses. The last-collection heap gauges had no collection to describe. This diagnostic includes runtime observation overhead and was outside the primary timing windows.

## SDK RPC scaling

The small request listed durable operations in an initialized workspace. The larger request planned a 256-node manifest. Each client had one outstanding request. Latency columns report p50 / p95 / p99 / maximum in milliseconds. Throughput is completed requests per second.

| RPC | Clients | Requests per variant | Framework-dependent ms | NativeAOT ms | Framework / NativeAOT req/s |
| --- | ---: | ---: | ---: | ---: | ---: |
| `operations-list` | 1 | 50 | 3.29 / 4.26 / 6.60 / 6.60 | 1.76 / 2.30 / 7.15 / 7.15 | 289 / 514 |
| `operations-list` | 4 | 200 | 2.83 / 3.96 / 4.66 / 5.50 | 2.66 / 3.76 / 4.06 / 4.25 | 1362 / 1485 |
| `operations-list` | 8 | 400 | 5.21 / 6.80 / 8.76 / 10.28 | 5.27 / 6.69 / 8.01 / 8.78 | 1494 / 1490 |
| `operations-list` | 16 | 800 | 12.74 / 14.84 / 16.80 / 17.89 | 13.14 / 16.76 / 21.12 / 24.76 | 1249 / 1208 |
| `plan-256` | 1 | 8 | 17.95 / 21.02 / 21.02 / 21.02 | 5.63 / 9.70 / 9.70 / 9.70 | 54 / 165 |
| `plan-256` | 4 | 32 | 20.69 / 29.46 / 30.35 / 30.35 | 6.01 / 10.69 / 11.13 / 11.13 | 185 / 581 |
| `plan-256` | 8 | 64 | 13.42 / 17.04 / 53.79 / 53.79 | 11.34 / 15.64 / 16.58 / 16.58 | 510 / 676 |
| `plan-256` | 16 | 128 | 18.80 / 27.97 / 34.92 / 41.53 | 24.77 / 33.31 / 35.80 / 37.77 | 783 / 666 |

Operations-list throughput peaked around eight clients and fell at 16 in both runtimes. The 16-client NativeAOT plan workload also flattened compared with eight clients. These are endpoint measurements from one persistent Host per variant. Small sample counts for low-concurrency large requests make the tail estimates descriptive.

## In-process scheduling and persistence

The scheduler runs four workers over no-op nodes with seed 42. Diamond graphs exercise fan-out and fan-in. Mixed graphs combine dependencies, four named resources, unconstrained nodes and an exclusive node every 17 indices. Time and allocation columns are medians of seven iterations after two warmups.

| Nodes | Independent planning ms | Independent scheduling ms | Chain ms | Diamond ms | Mixed resources ms | Mixed allocation MiB |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 0.026 | 0.026 | 0.019 | 0.023 | 0.021 | 0.005 |
| 16 | 0.043 | 0.066 | 0.059 | 0.093 | 0.091 | 0.015 |
| 64 | 0.071 | 0.171 | 0.147 | 0.150 | 0.213 | 0.046 |
| 256 | 0.142 | 0.249 | 0.242 | 0.280 | 0.269 | 0.168 |
| 1024 | 0.326 | 0.462 | 0.446 | 0.414 | 0.688 | 0.666 |
| 4096 | 1.430 | 1.918 | 6.353 | 1.638 | 3.931 | 2.682 |

At 4,096 nodes, the independent scheduler sustained about 2.14 million nodes/s and the chain about 0.64 million nodes/s. The observed independent scheduler range was 1.90–3.89 ms. The mixed range was 3.30–6.60 ms. These measurements exclude child process creation, durable checkpoints and History.

The persistence campaign used the production Document Store and CAS on tmpfs. The warm case prepublished the same document. CAS always uses its own initially empty store in this campaign. Values are median milliseconds. Each cell has seven samples, except SQLite commit, with 70.

| Storage operation | 1,024 nodes, fresh | 1,024 nodes, prepublished | 4,096 nodes, fresh |
| --- | ---: | ---: | ---: |
| Initialize Document Store | 10.170 | 9.572 | 9.590 |
| Publish document | 3.621 | 2.555 | 9.431 |
| Deduplicate document | 2.402 | 4.181 | 9.534 |
| Open and verify document | 1.999 | 2.605 | 7.062 |
| Hash canonical payload | 0.102 | 0.104 | 0.413 |
| Action Cache miss | 1.302 | 1.426 | 1.492 |
| CAS insert | 0.858 | 0.835 | 1.450 |
| Action Cache hit and CAS restore | 0.578 | 0.615 | 1.216 |
| SQLite FULL/WAL commit on tmpfs | 0.0063 | 0.0065 | 0.0065 |

A 4,096-node verified document open ranged from 6.51 to 9.39 ms. Publish ranged from 8.44 to 19.35 ms. The SQLite results describe the memory-backed local filesystem. They cannot establish production disk sync latency or physical write amplification.

A separate BenchmarkDotNet microbenchmark compared full checkpoint serialization and SQLite commit with an incremental commit of one changed node. Mean time and managed allocation are per commit. The standard deviations and retained sample counts are in the machine-readable summary. Both paths use the same local tmpfs and WAL settings.

| Checkpoint nodes | Full commit ms | One dirty node ms | Full allocated KiB | One dirty node allocated KiB |
| ---: | ---: | ---: | ---: | ---: |
| 100 | 0.263 | 0.121 | 354.0 | 31.3 |
| 1,000 | 3.366 | 0.144 | 3,444.8 | 34.9 |
| 10,000 | 30.876 | 0.177 | 34,313.4 | 39.7 |
| 16,384 | 49.318 | 0.180 | 56,210.0 | 39.7 |

## Real CMake and Ninja workload

Seven new-process rounds per case after two warmups. Each variant builds or runs the same native source and binary with the same build configuration. The workflow paths add validation, evidence and, for CTest and the generated three-run benchmark, History indexing. Time is median milliseconds. Both orchestration columns in the delta and ratio fields are framework-dependent / NativeAOT.

| Workload | Direct ms | Framework-dependent ms | NativeAOT ms | Added ms | Total/direct ratio |
| --- | ---: | ---: | ---: | ---: | ---: |
| Clean configure | 261.3 | 1181.6 | 719.0 | 920.4 / 457.8 | 4.5× / 2.8× |
| Ninja clean build | 84.6 | 788.6 | 337.0 | 704.0 / 252.4 | 9.3× / 4.0× |
| Ninja incremental build | 86.2 | 809.9 | 345.4 | 723.8 / 259.3 | 9.4× / 4.0× |
| Ninja no-op build | 12.3 | 759.6 | 271.6 | 747.3 / 259.3 | 61.8× / 22.1× |
| CTest | 16.9 | 1130.5 | 433.1 | 1113.6 / 416.2 | 66.9× / 25.6× |
| Native program launch | 3.7 | 1072.3 | 382.6 | 1068.6 / 378.9 | 291.4× / 104.0× |
| Three-run benchmark | 11.4 | 1593.7 | 615.0 | 1582.3 / 603.6 | 139.6× / 53.9× |

All 147 measured command cases succeeded. Direct no-op builds ranged from 11.6 to 14.5 ms, framework-dependent from 715.7 to 2,692.5 ms, and NativeAOT from 264.3 to 318.1 ms. The single-file fixture exposes fixed orchestration cost. It does not model a long compiler- or linker-bound build. The direct three-run benchmark starts the same executable three times. Its measurement invokes GNU time for each child, whereas the workflow measurement wraps one CLI invocation.

A separate clean-build diagnostic sampled process and visible process-tree RSS at a nominal 10 ms interval. It observed root / tree peaks of **21.3 / 109.7 MiB** for direct CMake, **86.7 / 187.3 MiB** through the framework-dependent CLI and **61.7 / 162.2 MiB** through NativeAOT. The observed tree maxima included up to four direct descendants or five descendants through CMakeWorkflow. The per-process GNU time peaks for the primary clean-build series were approximately 89.8 MiB in all three modes. The compiler can dominate that waited peak while the supervisor still adds simultaneously resident memory.

## Durable Host scaling and completion limit

The production Host ran the same number of inspect nodes per graph, with one measured operation in a fresh Host after a workspace warmup. Each pair is framework-dependent / NativeAOT. Values are medians of three independent Host instances per cell. The runner interval comes from the final report. SDK terminal-observation latency includes admission and waiting for verified finalization.

| Nodes | Admission RPC ms | Runner interval ms | Terminal observed ms | Peak sampled Host RSS MiB | Ledger KiB |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 7.04 / 3.53 | 5.4 / 4.3 | 159.9 / 328.7 | 118.2 / 75.1 | 248 / 248 |
| 16 | 7.51 / 4.38 | 69.5 / 49.6 | 159.9 / 157.3 | 120.9 / 76.8 | 340 / 340 |
| 64 | 9.29 / 4.82 | 678.8 / 311.1 | 815.8 / 531.3 | 134.3 / 88.2 | 656 / 664 |
| 256 | 8.73 / 5.66 | 2763.2 / 3118.7 | 2916.2 / 3339.6 | 158.2 / 100.4 | 1892 / 1892 |

At 256 nodes, terminal observation ranged from 2.61 to 2.94 s for the framework-dependent Host and from 2.57 to 3.51 s for NativeAOT. The smaller NativeAOT working set and quicker admission did not establish quicker completion of this workflow. The isolated engine scheduled 256 no-op nodes in about 0.25 ms. The production interval also performs CMake inspection, checkpointing and result verification, so this comparison localizes the cost outside the isolated ready-queue benchmark without assigning it to a single subsystem.

The 1,024-node framework-dependent trial recorded 1,024 successful node completions and a successful `workflow_finished` event after about 29 seconds. It had zero durable finalizations after a further two minutes. Host diagnostics identified `resource_limit` with `Too many artifact candidates` during terminal verification. The artifact catalog currently caps candidates at 512, and this workload emits stdout/stderr references. The runner's background execution failed before publishing a final report, leaving the SDK polling for terminal evidence. The test stopped its Host and saved the ledger observation and stderr. The qualified durable performance matrix ends at 256 nodes. The independent scheduler matrix includes both 1,024 and 4,096 nodes.

## 1,000-operation NativeAOT soak

Four SDK clients completed and indexed 1,000 measured durable one-node workflows against one Host in 222.2 seconds, about 4.50 workflows/s. There was one additional warmup workflow. The run also checked reconnection and repeated admission identity. The 4,431 samples were taken with a nominal 50 ms interval.

| Resource | First idle | Around midpoint | After final operation | Observed maximum |
| --- | ---: | ---: | ---: | ---: |
| Host RSS, MiB | 52.3 | 92.7 | 93.7 | 93.7 |
| File descriptors | 10 | 20 | 14 | 37 |
| Threads | 9 | 18 | 16 | 18 |

Final-decile RSS stayed within 93.5–93.7 MiB. The Host accumulated 50.4 CPU seconds. The ledger, History database and execution documents ended at 7.65 MiB, 2.29 MiB and 5.54 MiB respectively, with 15.50 MiB total workspace data. This run measures retained working set and durable artifact growth over about four minutes. It cannot locate retained objects or establish leak freedom over longer operation. Inspect nodes create no workload subprocesses, so the sampled tree peak equaled Host peak for this workload.

| Populated-Host RPC or observation | p50 ms | p95 ms | p99 ms | Maximum ms |
| --- | ---: | ---: | ---: | ---: |
| Admission | 5.39 | 360.10 | 755.77 | 1,208.85 |
| Terminal observation | 483.92 | 1,111.71 | 1,571.80 | 2,150.72 |
| Separate History indexing wait | 1.45 | 452.66 | 835.84 | 1,353.35 |
| History query | 4.08 | 604.92 | 1,055.46 | 1,506.03 |
| Status RPC | 1.36 | 301.92 | 602.77 | 1,054.13 |
| Report RPC | 3.25 | 604.62 | 833.06 | 1,654.65 |

The populated, concurrently mutating workspace showed much longer RPC tails than an idle-workspace read. The trial measures the combined queueing, persistence and dispatch path.

A supplemental churn run completed eight 64-node workflows, then ran 12 cycles with a fresh SDK connection, History query, catalogued artifact chunk read and cancellation request after observing dispatch. Four workflows ended canceled. One accepted cancellation intent raced with a successful completion. The other seven workflows had already completed when cancellation was processed. An exploratory cancellation before dispatch recorded intent with no workflow events or finalization in the observation window. That attempt was excluded from the after-dispatch latency figures.

## Saved trace analysis and History

Each cell has three measured rounds and one warmup. Latencies are medians, RSS is the highest decoder observation, and pairs are framework-dependent / NativeAOT installations. Both installations used identical decoder binaries. CTF raw size is the compressed archive; Perfetto raw size is the decompressed trace. Analysis bytes exclude the raw trace and database.

| Fixture | Raw bytes | Decoder startup ms | Decode ms | Peak decoder RSS MiB | CLI import and analysis ms | History import ms | Analysis bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| CTF clean packet | 146,621 | 27.2 / 25.0 | 1251 / 1241 | 138.9 / 139.1 | 1448 / 1317 | 243 / 82 | 869,324 |
| CTF lossy packet | 99,764 | 27.4 / 26.6 | 1201 / 1205 | 143.2 / 138.4 | 1403 / 1295 | 222 / 81 | 5,611 |
| CTF full capture | 5,176,690 | 25.6 / 26.2 | 6600 / 6454 | 147.9 / 147.5 | 6710 / 6809 | 230 / 78 | 88,338 |
| Perfetto loss trace | 1,588,884 | 2.6 / 2.8 | 55 / 58 | 37.2 / 37.2 | 204 / 94 | 233 / 74 | 6,319 |
| Perfetto sampling trace | 3,482,629 | 2.6 / 2.5 | 103 / 105 | 67.6 / 67.9 | 319 / 189 | 230 / 82 | 95,619 |
| Perfetto jank trace | 4,379,353 | 2.4 / 2.9 | 105 / 98 | 48.6 / 48.7 | 313 / 206 | 244 / 79 | 6,352 |

The full CTF worker took 6.12–6.80 s across the measured rounds, with median decoder throughput of 0.75–0.76 MiB/s of compressed input. Starting the worker contributed about 25–27 ms. The processor-only Perfetto sampling case took 102–122 ms, with 31.7–32.2 MiB/s at the median. The Perfetto decoder probe loads the trace and counts scheduler rows. The CTF probe writes the full scheduler worker response. Compare the timings within each decoder across trace sizes and CLI installations. The artifacts carry different evidence, and loss handling can sharply change artifact size even when many events were decoded.

The larger fixtures were `TestData/LTTng/lttng-kernel-trace.ctf` and `TestData/Perfetto/jankFrame.pftrace` from the [pinned Microsoft fixture repository](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/tree/ce6dda3aa0c29293d5eba323e093848e02671453/TestData).

| Measured binary or large fixture | SHA-256 |
| --- | --- |
| Framework-dependent CLI assembly | `a5a33ac9eac27eaf953c165b4b03d1d73b3bcc76355ce0bd839a6089075af767` |
| NativeAOT CLI | `185bdd0d181ddbf6135dac911270c7c38a14a719d442f0da4b275f8c0d7add3a` |
| Isolated Microsoft worker assembly | `367a360b4785831f4391f761f9a5d478431f68e46b3799c7e198c6a7d8406bfc` |
| Perfetto Trace Processor v51.2 | `9e70b7c057d906b25a44b42638f1ed87bc38ee11610e199375ec10b0fedcc7ff` |
| Full LTTng CTF archive | `4bff155b27b7bf1e57e47cee7f0b51204c6a90de3432d322c832a02e804b4e3c` |
| Perfetto jank trace | `6641e18222a65df523e00d1200847a4e087f9a4c2ec427a35c52028189c72436` |

### Linux perf capture and equivalent replay

The existing native profile target runs for about three seconds of CPU time. In seven paired rounds, direct execution took 3,019.8 ms median (3,018.3–3,029.7) and `perf record -e cpu-clock:u -F 49` took 3,073.8 ms (3,066.8–3,080.5). This was **54.0 ms or 1.8%** extra wall time. Waited peak RSS was 1.8 / 19.4 MiB, and the median raw capture was 24,228 bytes. This is a user-mode sampling capture on the available hardware. Scheduler tracepoints require a different capture.

The replay comparison ran four fresh rounds per fixture, alternating analyzer order. It checked the SHA-256 of the common projection on each round.

| Common evidence | Microsoft worker / legacy perf wall ms | Worker / perf peak RSS MiB | Shared output bytes | Worker / perf intermediate bytes |
| --- | ---: | ---: | ---: | ---: |
| 52 CPU sample identities, timestamps and periods | 183.9 / 25.0 | 52.6 / 17.3 | 1,987 | 5,124 / 14,594 |
| 285 context-switch CPU, timestamp and TID rows | 208.0 / 19.1 | 53.3 / 17.6 | 6,804 | 13,812 / 212,701 |

The common output was byte-identical across both analyzers and all rounds. This qualifies the compared projections on these fixtures. Stack unwinding, symbolization and interval semantics have separate acceptance criteria.

## Ranked findings and remaining qualification

1. **Durable terminal evidence gates larger workflows.** The 1,024-node run completed its nodes in about 29 seconds and failed at the 512-candidate artifact verification limit. It never provided terminal evidence to the waiting client.
2. **The production path dominates fixed orchestration cost.** The 256-node in-process schedule was 0.25 ms, while its corresponding production inspect workflow took 2.92–3.34 s at the median across runtimes. NativeAOT reduced a no-op build to 272 ms from 760 ms, with 12 ms for direct CMake driving Ninja.
3. **Concurrent durable work drives RPC tails.** In the 1,000-operation run, report RPC p95 was 605 ms and status p95 was 302 ms. Read-only operations-list at eight clients reached about 1,490 requests/s at a 6.7 ms p95 on the initialized, lightly populated workspace.
4. **CTF decoding dominates larger replay.** For the full fixture, the decoder alone took about 6.5–6.6 s versus about 26 ms to start it. The NativeAOT launcher materially reduced History import and lightweight command time, with similar CTF decode time.

These observations support a local persistent developer Host baseline for bounded workloads. Machine-level readiness still depends on reliable terminal publication above the observed artifact limit, long-running resource measurements across independent hosts, and production-filesystem durability measurements.

Windows ETW and Microsoft TraceProcessing resource consumption, macOS runs, and live scheduler capture costs for LTTng, Perfetto and system-wide perf are unavailable in this run. Linux tracefs denied access to scheduler event formats, and this process had no effective capabilities and `NoNewPrivs=1`. Run the separately dispatched Windows ETW and Linux tracefs acceptance workflows on qualified runners to collect live inputs. The idle stdio measurement held its pipes open without a session. The active clean-build tree diagnostic supplies RSS; per-command private bytes for the fastest commands, native allocator breakdown, and physical write amplification remain unavailable.

## Reproduce locally

Run these commands from the checkout root. Use a fresh output directory for each section, and run time-sensitive sections serially. The following example uses Linux x64 and a Bourne-compatible shell.

```sh
dotnet msbuild eng/Architecture.proj -t:Validate
dotnet build CMakeWorkflow.slnx -c Release -warnaserror
dotnet build benchmarks/CMakeWorkflow.Performance -c Release -warnaserror
dotnet publish src/CMakeWorkflow -c Release -p:PublishAot=false --self-contained false -warnaserror -o out/resource-baseline/bin/framework
dotnet publish src/CMakeWorkflow -c Release -r linux-x64 -warnaserror -o out/resource-baseline/bin/native

runner=benchmarks/CMakeWorkflow.Performance/bin/Release/net10.0/CMakeWorkflow.Performance.dll
framework=out/resource-baseline/bin/framework/CMakeWorkflow
native=out/resource-baseline/bin/native/CMakeWorkflow

dotnet "$runner" --baseline cli "$framework" "$native" out/resource-baseline/results/cli
dotnet "$runner" --baseline host "$framework" "$native" out/resource-baseline/results/host
dotnet "$runner" --baseline scheduler "$framework" "$native" out/resource-baseline/results/scheduler
dotnet "$runner" --baseline real "$framework" "$native" out/resource-baseline/results/real
dotnet "$runner" --baseline durable "$framework" "$native" out/resource-baseline/results/durable
dotnet "$runner" --baseline soak "$framework" "$native" out/resource-baseline/results/soak
dotnet "$runner" --baseline churn "$framework" "$native" out/resource-baseline/results/churn

dotnet "$runner" --bdn --in-process --filter \
  '*IncrementalCheckpointBenchmarks.FullCheckpointCommit' '*IncrementalCheckpointBenchmarks.CommitOneDirtyNode'

dotnet run --file benchmarks/plot-perfomance.cs -- \
  --output out/resource-baseline/results/linux-scaling.png --resource-baseline out/resource-baseline/results \
  out/resource-baseline/results/scheduler/*/results.json out/resource-baseline/results/durable/*/results.json

# Independent reproduction of the large-graph terminal evidence failure.
dotnet "$runner" --mode host --host-mode jit --host "$framework" --nodes 1024 \
  --iterations 1 --warmup 0 --timeout 90 --output out/resource-baseline/results/limit-1024
```

For profiling, publish the isolated worker separately into each CLI installation's `perf-toolkit-reader/` directory, and place the checksum-verified Perfetto Trace Processor from the Linux CI job in each installation's `perfetto/` directory. The raw fixture identities are recorded in [the fixture README](../../tests/fixtures/profile-formats/README.md).

```sh
dotnet publish src/CMakeWorkflow.PerfToolkitReader -c Release -r linux-x64 --self-contained -warnaserror \
  -o out/resource-baseline/bin/native/perf-toolkit-reader
cp -a out/resource-baseline/bin/native/perf-toolkit-reader out/resource-baseline/bin/framework/
dotnet "$runner" --baseline profiling "$framework" "$native" out/resource-baseline/results/profiling
dotnet "$runner" --baseline perf-record "$framework" "$native" out/resource-baseline/results/perf-record
```

Set `CMW_BASELINE_CTF_LARGE` and `CMW_BASELINE_PERFETTO_LARGE` to absolute paths for larger saved traces. For equivalent perf evidence, run the two comparison commands in [ADR 0028](../adr/0028-microsoft-profile-analysis-workers.md#equivalent-output-measurements). For Windows, build both CLI variants on Windows with `win-x64`, pass their `.exe` paths to `--baseline cli`, `host`, `real` and `durable`, and use the repository's [Windows profiling workflow](../../.github/workflows/p11-windows-etw-live.yml) for ETL qualification. Windows processes expose handle counts in Host measurements. A Windows-native sampler is needed to reproduce the Linux per-command CPU, faults and RSS columns.

Use the [dispatch-only baseline workflow](../../.github/workflows/performance-baseline.yml) for an independent Linux run with downloadable JSON. The local raw results and log files are under `out/resource-baseline/results/`. The resource baseline leaves production code untouched. Strict Release, the 37-project architecture check, the benchmark self-test, History regression, P11 trace contracts, binary NativeAOT trace import and NativeAOT Host acceptance passed locally.

## Measurement boundaries

- Each CLI trial starts a fresh process. Cache state was uncontrolled. The process timer includes pipe draining and GNU time's start/exit overhead; elapsed time comes from a monotonic high-resolution clock. CPU times from GNU time have 10 ms resolution. Its waited peak RSS is a high-water mark, separate from a concurrent tree RSS sum. GNU time may account for waited descendants. Its figures cannot be subtracted from a sampled Host RSS to infer child memory. The runner records stdout and stderr separately.
- Persistent Host idle measurements are windows with regular operating-system samples. RSS, PSS and private dirty/clean are distinct fields. Process-tree RSS sums resident memory across visible processes and can double-count shared pages. Threads and file descriptors are process-only. Embedded Host managed allocations and collections include the caller in the same process, and the standalone Host lacks continuous managed heap instrumentation in the primary runs.
- The SDK measures end-to-end RPC latency, including serialization, transport, queueing and execution. Scheduler-only campaigns use the existing in-process engine. Durable campaigns use the production Host, ledger, reports and History. Those timings describe different paths.
- Real-workload setups occur outside the measurement windows. The fixture intentionally builds one small native executable and runs one CTest test. A clean build starts after Ninja clean, an incremental build follows a source edit, and a no-op build follows a successful build. Native execution through `target run` includes verifying or building the target.
- The direct CTest command uses the existing build. Workflow CTest explicitly adopts the existing tree, runs a mandatory build prerequisite, and indexes the workflow result in History. The time difference includes these operations.
- The CTF and Perfetto decoder-only and CLI import stages have different output contracts. Decoder startup uses a capability or version invocation. Capture overhead is a separate measurement and requires the appropriate kernel providers and privileges.
