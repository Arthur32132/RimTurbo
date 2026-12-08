# Changelog

All notable changes to **RimTurbo 1.7** are documented in this file.

## [1.0.1] - 2026-12-08

### Fixed
- **Critical Alert Notification Audio Spam at Speed 3 / Speed 4**: Removed `AlertsReadoutUpdatePrefix` and `LessonAutoActivatorUpdatePrefix` frame-skipping hooks in `OverlayAndSpeedPatches`. Skipping rendered frames caused `Alert_Critical.AlertActiveUpdate()` (`lastActiveFrame < Time.frameCount - 1`) to treat ongoing critical alerts (such as `Alert_MajorOrExtremeBreakRisk`) as newly triggered every 4th frame, repeating the `ThreatBig` (`AlertRed`) notification sound ~once per second at `Superfast` / `Ultrafast` and breaking `Time.frameCount % 20 == 0` / `TargetHighlighter` cadence.
- **Third-Party Colonist Bar & HUD Mod Compatibility (`[CM] Color Coded Mood Bar`, `Pawn Badge`, `Job In Bar`, `Useful Marks`, etc.)**: Added automatic post-`[StaticConstructorOnStartup]` detection and periodic 120-frame re-validation of external Harmony patches (`owner != "rimturbo.perf17"`) on `ColonistBarColonistDrawer.DrawColonist`, `ColonistBarColonistDrawer.DrawIcons`, `GenMapUI.DrawPawnLabel`, `Widgets.ThingIcon`, `ColonistBar.ColonistBarOnGUI`, and fixed-rect HUD `EventType.Layout` drawers (`MapInterfaceOnGUI_BeforeMainTabs`, `MapInterfaceOnGUI_AfterMainTabs`, `MainButtonsOnGUI`, `AlertsReadoutOnGUI`). When a third-party mod patches any of these methods, `OverlayAndSpeedPatches` automatically yields that method (and upstream `EventType.Layout` dispatch) to the external patch chain instead of short-circuiting via `return false` — restoring weapon icons under portraits and custom mood bar rendering while keeping `ColonistBarGrouping` and `PortraitsCache` fast-paths active. Also ensured `ColonistBarGrouping` break-risk classification falls back cleanly to vanilla `MoodThresholdExtensions.CurrentMoodThresholdFor` when `enableOptimizations` is toggled off.

### Added
- **Automated Regression Tests (`BenchmarkRunner` `edgecases`)**: Added `30_AlertsReadoutEveryFrameNoCriticalAlertSpamAtHighSpeed` and `31_ColonistBarExternalHarmonyModCompatibility` covering multi-frame `Superfast` / `Ultrafast` `Alert_Critical` behavior and dynamic third-party Harmony prefix compatibility on `ColonistBar`.

## [1.0.0] - 2026-12-07

### Added
- **Multi-Core Simulation Engine (`ParallelPreTickEngine` & `TurboSpinPool`)**:
  - Hybrid CPU topology detection (`GetLogicalProcessorInformationEx`) pinning worker threads to high-performance P-cores and disabling Windows EcoQoS power throttling.
  - 64-byte cache-line-padded work ring and pawn items eliminating MESI false sharing, with burst-spin wakeup (`< 2.5 ms` frame bursts) and `65 µs` idle parking.
  - Thread-safe parallel execution of pawn step delays, movement/walk cost preparation, sleep/cooldown/warmup pre-ticks, stat/beauty/style/thought cache warming, and deterministic main-thread state commit.
- **Algorithmic & Lock-Free Caching Subsystems**:
  - `FastStatCache`: Two-tier thread-local L1 (`8,192` slots) + shared SeqLock L2 (`262,144` slots) cache with per-`Thing` version counters and global/environment epoch invalidation.
  - `FastPathFinderPatches`: Delta-cleared `CalcGrid` / door-blocked trackers, cached `MapGridRequest` batching, and zero-allocation friendly-fire cone evaluation with bitwise path parity.
  - `FastWorkAndSearchPatches`: Epoch-validated `Reachability` cache (`32,768` slots), negative `WorkGiver` empty-scanner cache, segmented zero-yield `WorkGiver_Grower` enumerator preserving per-zone `wantedPlantDef`, and SeqLock `CanHitTargetFrom` / `CanSee` combat caches.
  - `MapSpatialCache`: Sparse-cleared pawn occupancy grid, per-cell beauty & Ideology style dominance caches, hostile bounding boxes, and `O(1)` map hazard/DLC flags (Royalty, Ideology, Biotech, Anomaly, Odyssey vacuum & grav-engine).
  - `FastPawnTickPatches`, `FastColonyThoughtCache`, `FastReservationCache`, `FastThingCompPatches`: Dynamic virtual-override schedules for `ThingComp`, `Gene`, `Hediff`, and `Ability` ticking; `O(1)` colony-wide thought caches (`YoungstersMood`, `JoyousPresence`, `BedroomJealous`, venerated animals, 89-cell `PawnObserver`); `ConditionalWeakTable` `HashSet` reservation lookup indices.
- **Smart Work Tab "Auto-Assign" (`WorkAutoAssigner`)**:
  - One-click `[1]–[4]` priority optimizer in the `Work` tab header powered by Ricardian comparative advantage and 2-opt swap balancing.
  - Three right-click presets: *Balanced Optimization*, *Strict Specialization (Max TPS)*, and *Passion & Skill Growth*.
  - Built-in safety guards for unarmed/explosive hunters, doctor/bed-rest separation, DLC obligations, and hidden work types.
- **Smart `ColonistBar` Portrait Grouping (`ColonistBarGrouping`)**:
  - Collapsible category chips above the top colonist bar (*Roles*, *Combat*, *Status & Mood*, *Fixed Squads*, or *Vanilla*) keeping portraits large and readable at 100+ colonists.
  - Dedicated auto-expanding **Alerts** priority chip for downed, bleeding, burning, or severe break-risk colonists.
  - Multi-map and caravan chips, `Ctrl+Click` group selection, `Shift+Click` multi-group pinning, right-click tactical squad menu (Select, Draft/Undraft, Pin, Jump to Map), and zero-allocation IMGUI label/icon rendering.
- **"Expedition: 100 Colonists" Starting Scenario (`RimTurbo_Colony100`)**:
  - Instant 100-colonist expedition start with standing arrival (no drop-pod scatter lag), 600 packaged survival meals, foundational building supplies, and viewport-culled 100-pawn starting configuration screen.
- **HUD Telemetry & Localization**:
  - Live `TPS / ms/tick / FPS / Pawns` bottom-right overlay and optional uncapped Speed 4 (`Ultrafast Boost`).
  - Complete 100% key-parity **English** and **Russian (`Русский`)** localization (`Keyed` + `DefInjected`).
- **In-Engine Benchmark & Verification Harness**:
  - Automated CLI benchmark runner (`Benchmarks/Run-Benchmark.ps1`), `DeepTickProfiler`, and 29 automated edge-case & simulation-parity tests (`0` errors across Vanilla + all 5 official DLCs).
