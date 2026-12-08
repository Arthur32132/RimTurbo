<div align="center">

![RimTurbo 1.7](About/Preview.png)

# RimTurbo 1.7

**High-performance multi-core and algorithmic optimization engine for RimWorld 1.7 (`Waylith` / `.NET 8–10`), engineered for 100+ colonist colonies with zero simulation loss**

[![Steam Workshop](https://img.shields.io/badge/Steam_Workshop-Subscribe_(3852321284)-1b2838?style=flat-square&logo=steam)](https://steamcommunity.com/sharedfiles/filedetails/?id=3852321284)
[![Version](https://img.shields.io/badge/Version-v1.0.3-f0b429?style=flat-square)](https://github.com/Arthur32132/RimTurbo/releases/tag/v1.0.3)
[![RimWorld](https://img.shields.io/badge/RimWorld-1.7-d98b2b?style=flat-square)](https://rimworldgame.com/)
[![Runtime](https://img.shields.io/badge/Runtime-Waylith_%2F_.NET_8--10-512bd4?style=flat-square)](docs/ARCHITECTURE.md)
[![DLC](https://img.shields.io/badge/DLC-Core_%2B_All_5_DLCs-2ea043?style=flat-square)](docs/BENCHMARKS.md)
[![Tests](https://img.shields.io/badge/Edge--Case_Tests-37%2F37_Passing-brightgreen?style=flat-square)](docs/BENCHMARKS.md)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue?style=flat-square)](LICENSE)

[**Steam Workshop**](https://steamcommunity.com/sharedfiles/filedetails/?id=3852321284) · [**Releases (`v1.0.3`)**](https://github.com/Arthur32132/RimTurbo/releases) · [**Русская документация (README.md)**](README.md) · [**Architecture**](docs/ARCHITECTURE.md) · [**Benchmarks**](docs/BENCHMARKS.md) · [**Changelog**](CHANGELOG.md)

</div>

---

## Overview

**RimTurbo 1.7** is a Harmony-based C# performance and large-colony UX mod built specifically for **RimWorld 1.7** (`1.7.5028+`, Waylith `.NET` runtime). It targets late-game settlements with **100+ colonists** across **Core + all 5 official DLCs** (*Royalty*, *Ideology*, *Biotech*, *Anomaly*, *Odyssey*) while preserving **100% vanilla simulation parity**.

Rather than throttling pawn AI or skipping gameplay ticks, **RimTurbo 1.7** accelerates the underlying execution model: dispatching thread-safe pre-tick & pawn steps across hybrid CPU **P-cores**, replacing `O(N × M)` scans with cache-line-aligned SeqLock caches and spatial indices, and providing purpose-built 100-colonist UX tools — one-click mathematical **Work Tab "Auto-Assign"**, collapsible **`ColonistBar` Portrait Grouping**, and the **"Expedition: 100 Colonists"** starting scenario.

> **Save Compatibility:** RimTurbo writes zero custom data into `.rws` save files and is completely safe to **add or remove mid-campaign**.

---

## Key Features

1. **Multi-Core Simulation Engine (`ParallelPreTickEngine` & `TurboSpinPool`)**
   - Detects hybrid CPU topology via Win32 `GetLogicalProcessorInformationEx`, pinning worker threads to high-performance P-cores and disabling Windows EcoQoS power throttling.
   - Zero-allocation 64-byte cache-line-padded work ring eliminating MESI false sharing, staying hot across multi-tick frame bursts (`< 2.5 ms`) and parking within `65 µs` when idle or paused.
   - Executes thread-safe pawn movement/delay/sleep/warmup/cooldown steps and stat/beauty/style/thought cache warming in parallel, with deterministic main-thread state commits and automatic main-thread deferral on any mutating edge path.

2. **Two-Tier Lock-Free Caching & Algorithmic Fast-Paths**
   - **`FastStatCache`:** Thread-local L1 (`8,192` slots) + shared SeqLock L2 (`262,144` slots) keyed by per-`Thing` version counters and global/environment epochs, instantly invalidated on gear, hediff, power, inspiration, role, or save-rollback changes.
   - **`FastPathFinderPatches`:** Delta-cleared `CalcGrid` and door-blocked trackers (eliminating full 250,000-cell resets), batched `MapGridRequest` reuse, and zero-allocation friendly-fire cone evaluation with exact bitwise path parity.
   - **`FastWorkAndSearchPatches` & `MapSpatialCache`:** `32,768`-slot epoch-validated `Reachability` cache, negative `WorkGiver` empty-scanner cache, zero-yield segmented `WorkGiver_Grower` iterator preserving per-zone crop isolation, spatial stockpile/haul indices, SeqLock `CanHitTargetFrom` aiming cache, and `O(1)` map hazard/DLC flags (including *Odyssey* vacuum and grav-engine states).
   - **`FastPawnTickPatches`, `FastColonyThoughtCache`, `FastReservationCache`, `FastThingCompPatches`:** Pre-computed virtual-override schedules for `ThingComp`, `Gene`, `Hediff`, and `Ability` ticking; `O(1)` colony thought caches (*YoungstersMood*, *JoyousPresence*, *BedroomJealous*, venerated animals, 89-cell radial `PawnObserver`); `O(1)` `HashSet` reservation indices.

3. **Smart Work Tab "Auto-Assign" (`WorkAutoAssigner`)**
   - Adds a one-click **Auto-Assign** button to the `Work` tab header that computes optimal `[1]–[4]` numerical priorities across 100+ colonists using **Ricardian comparative advantage** and **2-opt pairwise swap balancing**.
   - Right-click presets: *Balanced Optimization (Recommended)*, *Strict Specialization (Max TPS)*, and *Passion & Skill Growth*.
   - Enforces weapon/explosive hunter safety guards, doctor/patient separation, and DLC work obligations.

4. **Smart `ColonistBar` Portrait Grouping (`ColonistBarGrouping`)**
   - Organizes 100+ top-bar portraits into compact clickable category chips (*Roles*, *Combat*, *Status & Mood*, *Fixed Squads*, or *Vanilla*), keeping active portraits full-sized without covering half the map.
   - Dedicated auto-expanding **Alerts** chip immediately surfaces downed, bleeding, burning, or mental-break-risk colonists.
   - Supports multi-map and caravan chips, `Ctrl+Click` squad selection, `Shift+Click` multi-group viewing, right-click tactical actions (Select, Draft/Undraft, Pin, Jump to Map), and zero-allocation IMGUI rendering.

5. **"Expedition: 100 Colonists" Scenario & Live HUD Telemetry**
   - **`Expedition: 100 Colonists`** (`RimTurbo_Colony100`): start day one with 100 standing colonists, 600 packaged survival meals, and foundational camp materials, backed by viewport-culled 100-pawn character configuration UI.
   - Bottom-right live `TPS / ms/tick / FPS / Pawns` HUD overlay and optional **Uncapped Speed 4 (`Ultrafast Boost`)**.
   - Full **English** and **Russian (`Русский`)** localization (`92/92` keyed strings + `DefInjected`).

---

## Benchmark Summary (`Core + All 5 Official DLCs`, `0` Simulation Errors)

| Workload | Vanilla `1.6` + 5 DLC (`Mono`) | Vanilla `1.7` + 5 DLC (`Waylith`) | `1.7` + 5 DLC + **RimTurbo 1.7** | **RimTurbo 1.7** Speedup |
|---|---:|---:|---:|---|
| **100 Colonists + 65 Animals** (`2,500` ticks, Ultrafast) | `429.0 TPS`<br>`2.027 ms/tick` | `317.8 TPS`<br>`2.723 ms/tick` | **`816.5 TPS`** *(Pure Sim: `950 TPS`)*<br>**`1.053 ms/tick`** *(P50: `0.855 ms`)* | **`+90.3%` (`1.90x`) vs `1.6`**<br>**`2.57x` vs cold-JIT `1.7`** |
| **100 Colonists — Speed 3** (`360 TPS` cap, camera smoothness) | `355.3 TPS`<br>`43.3 FPS` | `299.2 TPS`<br>`32.2 FPS` | **`360.5 TPS`** *(capped)*<br>**`116.9 FPS`** | **Locked 360 TPS + `2.70x` higher camera FPS (`3.63x` vs `1.7`)** |
| **100 vs 70 Active Raid Combat** (`2,500` ticks, Ultrafast) | `260.0 TPS`<br>`3.311 ms/tick` | `203.9 TPS`<br>`4.195 ms/tick` | **`404.4 TPS`** *(Pure Sim: `493 TPS`)*<br>**`2.028 ms/tick`** | **`+55.5%` (`1.56x`) vs `1.6`**<br>**`1.98x` vs `1.7`** |
| **2 Maps + Odyssey Orbital Vacuum** (`194` pawns, `10,000` ticks) | `364.7 TPS`<br>`27.46 s` | `567.3 TPS`<br>`17.63 s` | **`714.7 TPS`** *(Pure Sim: `847 TPS`)*<br>**`13.99 s`** | **`+96.0%` (`1.96x`) faster than `1.6`**<br>**`+26.0%` over PGO-warmed `1.7`** |
| **"Expedition: 100 Colonists" Camp** (`4` biomes, start / `20,000` ticks) | — | `239.6–243.0 TPS`<br>`3.22–3.26 ms/tick` | **`504.8–569.9 TPS`** *(day-1 start)*<br>**`1,025.9 TPS`** *(`20k` ticks, `0.61 ms` P50)* | **`2.2x–2.35x` on day 1**<br>**`> 1,000 TPS` sustained** |

---

## Load Order & Building

### Load Order
1. `Harmony` (`brrainz.harmony`)
2. `Core` (`Ludeon.RimWorld`)
3. Official DLCs (*Royalty*, *Ideology*, *Biotech*, *Anomaly*, *Odyssey* — all optional)
4. Other mods
5. **`RimTurbo 1.7`** (`rimturbo.perf17`)

### Build & Automated Verification
```powershell
# Compile Release assembly into 1.7/Assemblies/RimTurbo.dll:
dotnet build Source\RimTurbo\RimTurbo.csproj -c Release

# Run all 37 in-engine edge-case & simulation-parity tests:
powershell -ExecutionPolicy Bypass -File Benchmarks\Run-Benchmark.ps1 -Mode edgecases -Save Bench100_Colony -Tag verify

# Validate & package a clean ~1.6 MB Steam Workshop release bundle:
powershell -ExecutionPolicy Bypass -File scripts\Prepare-Workshop.ps1

# Sync Preview.png, release bundle, and localized EN/RU descriptions directly to Steam Workshop:
powershell -ExecutionPolicy Bypass -File scripts\Sync-Workshop-Card.ps1
```

## License

Released under the [MIT License](LICENSE).
