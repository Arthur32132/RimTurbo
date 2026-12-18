# Инструментальные бенчмарки и верификация: RimWorld 1.6 vs 1.7 vs RimTurbo 1.7

В этом документе собраны результаты строгого инструментального сравнения четырёх конфигураций на идентичных детерминированных сохранениях и результаты 29 автоматических тестов паритета симуляции.

---

## 1. Условия эксперимента (строгий инструментальный паритет)

- **Платформа и железо:** Windows, гибридный CPU на 20 логических потоков (`PriorityClass = AboveNormal`), NVIDIA GeForce RTX 3080 (`1920×1080`, `VSync = 0` / uncapped framerate, `uiScale = 1.0`, `runInBackground = true`).
- **Сравниваемые конфигурации (4-сторонний спектр):**
  1. **Vanilla `1.6` Core-Only (`0 DLC`):** `1.6.4871 rev591` (Unity `2022.3.35f1`, Mono `4.0.30319.42000`, Boehm GC `MaxGeneration = 0`) — чистый `ludeon.rimworld` на детерминированно сгенерированных по тем же сидам (`14600` / `14600100` / `14600999`) сценах на 100 колонистов.
  2. **Vanilla `1.6` + 5 DLC (`Mono`):** `1.6.4871 rev591` + все 5 официальных DLC (*Royalty*, *Ideology*, *Biotech*, *Anomaly*, *Odyssey*) на тех же бинарных `.rws` сейвах, что и в `1.7`.
  3. **Vanilla `1.7` + 5 DLC (`Waylith / .NET`):** `1.7.5028 rev893` (движок Waylith, `.NET 8/10` RyuJIT Tiered Compilation + Dynamic PGO, поколенческий GC) на тех же бинарных `.rws` сейвах.
  4. **`1.7` + 5 DLC + `RimTurbo 1.7`:** финальная Release-сборка `RimTurbo.dll` (`autoAssign = none` в базовых тестах для измерения чистого прироста движка мода без изменения приоритетов работ, плюс отдельные замеры сценария `Экспедиция: 100 колонистов`).
- **Графический конвейер:** в Unity `1.6` флаг `-nographics` вызывает исключения ванильного `GlobalTextureAtlasManager.TryInsertStatic`, поэтому все валидные замеры в `1.6` выполнены в полноценном Direct3D 11 (`-popupwindow 1920x1080`, `vSyncCount = 0`), а в Waylith `1.7` — в Direct3D 11 (`-NoWindow 1920x1080`, `-TargetFrameRate=0`). Во всех валидных прогонах зафиксировано **`0` ошибок старта и `0` ошибок симуляции**.

---

## 2. Полный спектр на окне после загрузки (`Warmup = 150`, `Measure = 2 500 тиков`)

| Сценарий и режим (`2 500` тиков) | Метрика | Vanilla `1.6` Core (`0 DLC`) | Vanilla `1.6` + 5 DLC (`Mono`) | Vanilla `1.7` + 5 DLC (`.NET`) | `1.7` + 5 DLC + **RimTurbo 1.7** | **RimTurbo 1.7** vs Ванила `1.6 + 5 DLC` |
|---|---|---:|---:|---:|---:|---|
| **`Bench100_Colony`** (100 колонистов, 65 животных)<br>Ultrafast (Uncapped) | **End-to-End TPS**<br>Pure Sim TPS<br>Mean / P50 / P95 (мс)<br>FPS | **611.58**<br>703.41<br>1.422 / 1.240 / 2.382<br>18.72 | **429.00**<br>493.41<br>2.027 / 1.744 / 4.011<br>18.42 | **317.83**<br>367.22<br>2.723 / 2.243 / 5.710<br>18.05 | **816.45**<br>950.42<br>1.053 / 0.855 / 2.294<br>18.28 | **`+90.3%` (`1.90x`) E2E**<br>**`+33.5%` (`1.34x`) быстрее даже чистой `1.6` без DLC!** |
| **`Bench100_Colony`**<br>Speed 3 (`Superfast`, потолок `360 TPS`) | **End-to-End TPS**<br>**FPS камеры**<br>Pure Sim TPS<br>Mean тик (мс) | **360.43** *(потолок)*<br>**78.72 FPS**<br>634.74<br>1.576 | **355.27**<br>**43.34 FPS**<br>484.80<br>2.063 | **299.19**<br>**32.18 FPS**<br>369.45<br>2.714 | **360.45** *(потолок)*<br>**116.93 FPS**<br>719.59<br>1.390 | **Потолок 360 TPS + в `2.70x` выше FPS (`116.9` vs `43.3`)** |
| **`Bench100_Raid`** (бой 100 vs 70)<br>Ultrafast (Uncapped) | **End-to-End TPS**<br>Pure Sim TPS<br>Mean / P50 / P95 (мс)<br>FPS | **343.55**<br>401.48<br>2.491 / 2.192 / 4.544<br>17.86 | **259.98**<br>302.07<br>3.311 / 2.907 / 5.973<br>17.89 | **203.89**<br>238.38<br>4.195 / 3.634 / 8.069<br>17.62 | **404.37**<br>493.09<br>2.028 / 1.616 / 4.020<br>17.25 | **`+55.5%` (`1.56x`) E2E**<br>**`+17.7%` быстрее `1.6` без DLC** |
| **`Bench100_DLC_MultiMap`** (2 карты, 194 пешки, 5 DLC)<br>Ultrafast (Uncapped) | **End-to-End TPS**<br>Pure Sim TPS<br>Mean / P50 / P95 (мс)<br>FPS | *(требует 5 DLC)* | **333.07**<br>391.52<br>2.554 / 2.213 / 5.671<br>17.99 | **264.62**<br>319.25<br>3.132 / 2.493 / 7.385<br>17.04 | **571.38**<br>701.96<br>1.425 / 1.160 / 3.159<br>17.60 | **`+71.5%` (`1.72x`) E2E**<br>**`-44.2%` время тика** |

### Сколько «стоят» 5 официальных DLC в самой Ваниле `1.6`?
На 100 колонистах подключение всех 5 DLC (*Royalty + Ideology + Biotech + Anomaly + Odyssey*) снижает скорость чистой Ванили `1.6` с **`611.6 TPS` (`1.422 мс/тик`) до `429.0 TPS` (`2.027 мс/тик`)** — то есть **5 DLC отнимают `-29.9%` TPS (`+42.5%` времени CPU на каждый тик)** и роняют плавность камеры на 3-й скорости с `78.7 FPS` до `43.3 FPS` из-за трекеров генов, идеологии, стиля комнат, псионики и вакуума. **RimTurbo 1.7** полностью компенсирует накладные расходы всех 5 DLC и поднимает производительность до **`816.5 TPS`** и **`116.9 FPS`**.

---

## 3. Длинная дистанция (`10 000 тиков` = 4 игровых часа) и эффект Tiered PGO в `.NET`

В первые ~2 500 тиков после загрузки сохранения `.NET 8/10` в `1.7` исполняет тысячи интервальных методов (`TickInterval`, `TickRare`, `NeedInterval` раз в 150 тиков × 30 вызовов до промоушена ≈ 4 500 тиков) в **Tier-0 QuickJIT** со счётчиками Dynamic PGO и перекомпилирует их в фоне в оптимизированный Tier-1 код.

| Сценарий (`10 000` тиков, Ultrafast) | Метрика | Vanilla `1.6` + 5 DLC (`Mono`) | Vanilla `1.7` + 5 DLC (`.NET`) | `1.7` + 5 DLC + **RimTurbo 1.7** | Итог |
|---|---|---:|---:|---:|---|
| **`Bench100_DLC_MultiMap`**<br>(2 карты + орбитальный вакуум Odyssey, 194 пешки, 5 DLC) | **End-to-End TPS**<br>Pure Sim TPS<br>Mean / **P50** / P95 / P99 (мс)<br>Wall Time за 10k тиков | **364.68**<br>420.91<br>2.378 / **1.978** / 5.856 / 9.044<br>**27.46 сек** | **567.34**<br>664.62<br>1.505 / **0.900** / 4.273 / 9.352<br>**17.63 сек** | **714.69**<br>846.89<br>1.181 / **0.908** / **3.143** / **5.707**<br>**13.99 сек** | **RimTurbo 1.7 почти в 2 раза (`+96.0%`, `1.96x`) быстрее Ванилы `1.6 + 5 DLC`** и урезает хвосты задержек P95/P99 на `-26%..-39%` относительно `1.7`! |

---

## 4. Замеры стартового сценария «Экспедиция: 100 колонистов» (`RimTurbo_Colony100`)

Проверка реальной игры со старта на 100 колонистах + 600 сухпайках в 4 различных биомах (умеренный лес, засушливые кустарники, горная река, бореальный лес):

| Биом и дистанция | Режим | Vanilla `1.7` + 5 DLC | **RimTurbo 1.7** + 5 DLC | Ускорение |
|---|---|---:|---:|---|
| **Умеренный лес (`W1_Temp_Camp`)** — `2 500` тиков | Ultrafast | ~`240 TPS` | **`504.8–522.4 TPS`** *(Pure Sim: `673.5 TPS`)* | **`~2.15x`** |
| **Засушливый биом (`W2_Arid_Camp`)** — `2 500` тиков | Ultrafast | ~`240 TPS` | **`510.5 TPS`** *(Pure Sim: `666.3 TPS`)* | **`~2.13x`** |
| **Горная река (`W3_MtnRiver_Camp`)** — `2 500` тиков | Ultrafast | `242.95 TPS` (`3.26 мс`) | **`569.89 TPS`** *(Pure Sim: `722.1 TPS`, P50 `0.998 мс`)* | **`2.35x`** |
| **Горная река (`W3_MtnRiver_Camp`)** — `1 500` тиков | Speed 3 (`360` cap) | `239.28 TPS` @ `20.9 FPS` | **`340.73 TPS` @ `51.11 FPS`** *(Pure Sim: `591.9 TPS`)* | **`+42% TPS` и `2.45x FPS`** |
| **Бореальный лес (`W4_Boreal_Camp`)** — `2 500` тиков | Ultrafast | `239.58 TPS` (`3.22 мс`) | **`533.59 TPS`** *(Pure Sim: `699.5 TPS`, P50 `1.156 мс`)* | **`2.23x`** |
| **Умеренный лес (`W1_Temp_Camp`)** — `15 000` тиков | Ultrafast | — | **`762.76 TPS`** *(Pure Sim: `940.8 TPS`, P50 `0.845 мс`)* | **`0` ошибок** |
| **Горная река (`W3_MtnRiver_Camp`)** — `20 000` тиков | Ultrafast | — | **`1 025.88 TPS`** *(Pure Sim: `1 201.7 TPS`, P50 `0.608 мс`)* | **`> 1 000 TPS` E2E, `0` ошибок** |

---

## 4.1. 60-секундные оконные прогоны `Lab100` (сценарий «Экспедиция», 3 мира, `v1.2.0+`)

Режим: `1920×1080` в окне, Ultrafast без потолка, фиксированные `60` секунд реального времени (`-DurationSeconds 60 -Windowed`). Учитываются только лагерные сейвы `*_Camp`, где все 100 колонистов живы до конца прогона в обоих режимах:

| Мир | Vanilla `1.7` (E2E / Pure Sim) | **RimTurbo** (E2E / Pure Sim) | Ускорение E2E |
|---|---:|---:|---|
| `Lab100_World1_Temperate_Camp` | `1 157 / 1 382 TPS` | **`2 705 / 3 180 TPS`** | **`2.34x`** |
| `Lab100_World2_Boreal_Camp` | `1 305 / 1 532 TPS` | **`3 100 / 3 535 TPS`** | **`2.38x`** |
| `Lab100_World3_Desert_Camp` | `1 460 / 1 710 TPS` | **`3 559 / 4 016 TPS`** | **`2.44x`** |

> **Методическая оговорка.** Прогоны `*_Arrival` с фиксированным временем **не используются для сравнения**: за те же 60 секунд оптимизированная версия проматывает 4–10 игровых дней вместо 1.7–2.2, стартовый запас еды заканчивается и колонисты гибнут от голода (`100 → 2–27`). Меньше пешек — быстрее тик, поэтому такие множители (до «`4.5x`») завышены. Корректное сравнение — по одинаковому числу тиков или на сейвах, где число пешек не меняется. Также учтите, что ванильный `TickManagerUpdate` тикает не дольше `45.45 мс` за кадр, поэтому ~15% реального времени на Ultrafast уходит на отрисовку кадра в обоих режимах.

**Контроль регрессий `v1.3.0`:** `Bench100_Colony`, `2 500` тиков, Ultrafast — **`842.5 TPS`** E2E (`1 006.6` Pure Sim, `0.993 мс/тик`, `0` ошибок, `100 → 100` колонистов) против `816.5 TPS` в `v1.1.0`.

---

## 5. Паритет симуляции (`simulationParity`)

Сравнение контрольных метрик жизнедеятельности колонии между чистой игрой и оптимизированным прогоном подтверждает отсутствие потерь логики (`0` ошибок во всех прогонах):
- **`Bench100_Colony` (`2 500` тиков):** `colonists = 100 → 100`, `animals = 65`, `avgMood = 0.4824`, `avgFood = 0.5953`, `avgRest = 0.6009`, `hauled = 12`, `meals = 1`, `sown = 86–87`, `harvested = 76–78`, `research = 3`, `repaired = 10`, `errors = 0`.
- **`Bench100_Raid` (`2 500` тиков):** `hostiles = 70`, `shotsFired = 411–412`, `damageDealt = 3251–3602`, `errors = 0`.
- **`Bench100_DLC_MultiMap` (`10 000` тиков):** `maps = 2`, `totalPawns = 194`, `colonists = 108 → 108`, `avgRest = 0.5036`, `hauled = 312–319`, `meals = 13–15`, `sown = 412–419`, `harvested = 93–99`, `repaired = 40`, `errors = 0`.

---

## 6. Автоматический набор из 73 тестов корректности и граничных случаев

Запускается командой:
```powershell
powershell -ExecutionPolicy Bypass -File Benchmarks\Run-Benchmark.ps1 -Mode edgecases -Save Bench100_Colony

# Тот же набор с игрой на другом языке (полное имя папки из Data\Core\Languages):
powershell -ExecutionPolicy Bypass -File Benchmarks\Run-Benchmark.ps1 -Mode edgecases -Save Bench100_Colony -Language "ChineseSimplified (简体中文)"
```

Все **73 / 73** in-engine тестов проходят с `errorCount = 0` на английском, русском и китайском (упрощённом) языке игры:
1. `1_MasterToggleLiveSwitch` — горячее переключение главного рубильника оптимизаций на живой колонии из 100 пешек.
2. `2_WorkerThreadConfigurations` — работа при `1` потоке (только Main), `Auto` P-cores и кастомном числе воркеров.
3. `3_SaveAndClearCachesEpochReset` — сохранение игры и полный сброс эпох кэшей без рассинхронизации.
4. `4_FullStockpileDynamicInvalidation` — мгновенное возобновление переноски при освобождении переполненного склада.
5. `5_OneColonistAndZeroPawnEmptyMap` — граничные случаи карты с 1 колонистом и полностью пустой карты с 0 пешек.
6. `6_MultiZoneGrowerCropIsolation` — строгая изоляция культур (`Plant_Rice` vs `Plant_Corn`) между соседними зонами посева.
7. `7_WorldPawnsGCTickExecution` — корректная сборка и тиканье мировых пешек `WorldPawns`.
8. `8_ZeroHediffImmunityDecayAndDoorSubclass` — распад иммунитета у пешек без активных `Hediff` и поддержка кастомных подклассов дверей.
9. `9_ConcurrentPawnCapacitiesRaceSafety` — отсутствие гонок чтения `PawnCapacitiesHandler` при многопоточной нагрузке (`0` повреждённых чтений).
10. `10_DlcHazardsAndDynamicWorkerScaling` — обработка погодных/DLC-угроз и динамическое масштабирование пула потоков.
11. `11_IdeoRoleAssignUnassignImmediateInvalidation` — мгновенное обновление запрещённых `WorkTags` при назначении и снятии роли лидера *Ideology*.
12. `12_SaveRollbackTickInvalidationAllCaches` — защита всех кэшей от устаревших значений из «будущего тика» при загрузке более раннего сохранения.
13. `13_PathFinderAreaSourceDeltaClearFix` — чистота дельта-очистки `AreaSource` в `PathFinderMapData`.
14. `14_FiveDlcsAndOdysseyOrbitalPocketMultiMap` — одновременная симуляция наземной колонии и орбитальной вакуумной карты *Odyssey*.
15. `15_HealthyPawnHypothermiaHediffGiverRegression` — возникновение гипотермии у полностью здоровой пешки на морозе.
16. `16_StatInvalidationPowerAndInspiration` — мгновенный пересчёт характеристик верстака при отключении питания и характеристик пешки при вдохновении.
17. `17_UltrafastOnScreenUpdateRateParity` — сохранение ванильной частоты обновления видимых в камере пешек на `Ultrafast`.
18. `18_WorkAutoAssigner100ColonistsAndEdgeCases` — проверка 3 пресетов авто-назначения на 108 колонистах (`23/23` работ закрыты приоритетом `[1]`).
19. `19_SparsePathFinderAndFriendlyFireParity` — побитовое совпадение маршрутов A* и оценки дружественного огня (`maxDiff = 0.000000`).
20. `20_AutoAssignExplosiveGuardDlcObligationsAndRussianXml` — защита от назначения охотников со взрывчаткой и учёт обязанностей DLC.
21. `21_PathGridAllModesBatchedAStarAndGlowBitwiseParity` — побитовое совпадение всех `250 000` ячеек сетки путей, пакетного A* и освещённости `GlowGrid`.
22. `22_LiveWorkTabWindowImGuiClickAndRussianHudOverlay` — живой IMGUI-тест кликов ЛКМ/ПКМ по кнопке «Авто-назначение», чипам `ColonistBar`, паритета 92 ключей RU/EN и русского HUD-оверлея.
23. `23_ReachabilityClearDirtySplitDeepWaterOffscreenSoundAndMapReuse` — инвалидация достижимости при постройке стены посреди тика, глубокой воде и переиспользовании индекса карты.
24. `24_Scenario100ColonistsAnd600SurvivalMeals` — валидация `ScenarioDef` «Экспедиция: 100 колонистов» (EN + RU `DefInjected`) и спавна ровно 100 пешек и 600 сухпайков.
25. `25_ColonistBarGroupingModesAndEdgeCases` — проверка всех режимов группировки портретов, авто-раскрытия «Тревоги», перетаскивания и мульти-карты.
26. `26_CaravanWorldFocusScenarioEditorDlcDraftAndLayoutFixes` — фокус караванов на карте мира, ввод чисел `100` в редакторе сценариев, блокировка призыва при `Deathrest` (*Biotech*) и смена `UIScale`.
27. `27_MultiBuilderConstructFinishFrameAndImpassableStartParallelSafety` — потокобезопасность одновременной достройки непроходимой стены 16 строителями.
28. `28_BuildRoofFloodFillerMeditateDangerAndHaulToContainerParallelSafety` — потокобезопасность постройки крыши (`FloodFiller`), медитации и очередей переноски в контейнеры.
29. `29_PageConfigureStartingPawns100LiveImGuiViewportCullingAndRandomize` — отсечение невидимых портретов (`viewport culling`), прокрутка и рандомизация слотов `0..99` в окне настройки 100 стартовых пешек.
30. `30_AlertsReadoutEveryFrameNoCriticalAlertSpamAtHighSpeed` — нет повторного звука критической тревоги на Speed 3/4 (`Alert_Critical` обновляется каждый кадр).
31. `31_ColonistBarExternalHarmonyModCompatibility` — `ColonistBar` уступает внешним Harmony-патчам модов панели колонистов.
32. `32_FastStatCacheExternalHarmonyPostfixFacilityPowerAndAbstractShortHash` — сохранение чужих постфиксов `StatWorker`, инвалидация `CompFacility` по питанию, иммунитет к коллизиям `shortHash`.
33. `33_NoPendingNegKeyPoisonOnDisabledWorkGiverAndRottingVsFreshHaulCache` — негативный кэш сканеров не «отравляется» отключёнными `WorkGiver`, свежая и гниющая еда различаются при переноске.
34. `34_HeatedGreenhouseColdCornerCellAndRegionBoundedClosestThingReachable` — посев в отапливаемой теплице с холодным углом и границы `searchRegionsMax`.
35. `35_MapDeinitCacheCleanupAndMultiMapPathFinderColliderIsolation` — очистка кэшей закрытых карт и изоляция коллайдеров `PathFinder` между картами.
36. `36_ModCompatibilityLogicalFloorsDetectionAnd3DSafeModeSimulation` — обнаружение `dd.Logical Floors` и симуляция в 3D safe mode.
37. `37_OdysseyGravshipPostSwapMapAndColonistBarAutoCollapse` — взлёт/посадка гравикорабля: мгновенная инвалидация характеристик и мыслей, стены корпуса, шлюзы, авто-сворачивание панели на 70+ пешках.
38. `38_Wave1And2BestAttackTargetMeleeRangedAndStyleIndexParity` — паритет выбора целей ближнего/дальнего боя и индекса стиля.
39. `39_Wave1And2WorkerIntervalPatherTransitionInfecterAndRegionParity` — паритет интервалов на воркерах, переходов клеток `PatherTick`, заражений и регионов.
40. `40_ReviewAuditParityAndHarmonyRegressions` — регрессии из ревью: паритет и Harmony-фолбэки.
41. `41_MapWorldPlantTickLongParityAndWorldPawnsStress` — паритет `Plant.TickLong`, мировых тиков и стресс `WorldPawns`.
42. `42_Stage2AdversarialAuditRegressions` — регрессии адверсариального аудита (снег/песок при загрузке, `RoomFreezeableCache`, инвалидация Ideo / WorldPathGrid / MapComp).
43. `43_ModdedLookupsParityAndStress` — паритет и стресс `O(1)` поиска `Hediff` / `Gene` / `Skill` / `Need`.
44. `44_SimplePoolWorkerConcurrencyStress` — гонки `SimplePool` и `GenAdjFast` на воркерах.
45. `45_SpatialChunkDrawParityAndStress` — паритет и стресс отсечения отрисовки чанками `16×16`.
46. `46_SpatialChunkGenClosestParityAndStress` — паритет и стресс поиска `GenClosest` по чанкам (`IHaulSource`, приоритеты).
47. `47_Stage5MulticoreConcurrencyHardening` — усиленная многопоточная проверка ядра.
48. `48_Stage5ParityCompatAndMultiMapHardening` — паритет, совместимость и мульти-карта.
49. `49_WaylithConcurrentWorkerIsolation` — изоляция фоновых задач Waylith от воркеров RimTurbo.
50. `50_MultiFloorLogicalFloorsCompleteBypass` — полный обход быстрых путей при `dd.Logical Floors` (двери нижних этажей, края крыш 2-го этажа).
51. `51_PathFinderGatherDataSameTickAreaDelta` — сохранение `AreaSource.areaToDeltas` при повторном `GatherData` в том же тике.
52. `52_SunlightAffecterOdysseyAnimalVacuumAndForcedBill` — `ConditionalStatAffecter_InSunlight`, животные в вакууме *Odyssey*, причины отказа приоритетных заказов.
53. `53_FrameSilhouetteCacheParityInvalidationBypassAndMicroBench` — паритет, инвалидация и микробенч кэша силуэтов.
54. `54_FrameSectionDrawCacheParityInvalidationBypassAndMicroBench` — паритет, инвалидация и микробенч кэша слоёв секций карты.
55. `55_FrameThingOverlaysAndPawnGuiParityInvalidationBypassAndMicroBench` — паритет, инвалидация и микробенч зум-фильтра оверлеев.
56. `56_LabDurationAntiPauseAndAutoLetterHardening` — стенд `Lab100`: защита от пауз, автописем и автосейва в 60-секундных прогонах.
57. `57_DualGrazingSameTickEndOrFailParity` — повторная проверка `EndOrFail` при уничтожении/поедании/резервировании цели в том же тике (два пасущихся животных на одной траве и др.).
58. `58_ChangelogLetterVersionLogicBenchGuardAndSaveExclusion` — письмо «Что нового»: логика версий, запрет в бенчмарках, вставка без архива, исключение из `.rws`, ключи и `DefInjected` на активном языке.
59. `59_RoomVersionEpochNoXorCollapse` — отсутствие самосокращения версий комнат и эпох окружения при чётном числе изменений.
60. `60_TickListProjectileBeforePawnOrderParity` — сохранение точного ванильного порядка тиков снарядов и не-пешек относительно пешек в `TickList`.
61. `61_WorldPawnsNoEarlyMothball` — отсутствие преждевременной консервации мировых пешек `WorldPawns` вне штатного интервала `15 000` тиков.
62. `62_WorkAutoAssignerDownedAndEmptyScannerParity` — сохранение приоритетов работ у сбитых с ног пешек, исключение `WorkGiver_InteractAnimal` из негативного кэша и учёт `SafeTemperatureRange`.
63. `63_MainMenuSettingsHydroponicsFlightPlayingAndVerbTickCompat` — закрытие настроек из Главного меню (`UIRoot_Entry`), посев/сбор гидропоники при холодном кэше `PlantGrowers`, сброс полётной анимации `Pawn_FlightTracker.playing` (Milira) и вызов Harmony-постфиксов `Verb.VerbTick` на оружии в покое (CeleTech).
64. `64_AuditHolderNoDoubleTickBeamVerbRebellionAndReentrantGrower` — отсутствие двойного тика вложенных контейнеров `IThingHolder`, неблокируемость простоя `Verb_ShootBeam`, O(Lords)-проверка побегов/бунтов в `EnemiesAreNearby`, изоляция `wantedPlantDef` при реентрантном вызове `WorkGiver_Grower` и прогон `TurboSpinPool` на >2 оборота буфера.
65. `65_AdversarialAuditCapacitiesReachKeyDormantAndAuditor` — защита `PawnCapacitiesHandler.GetLevel` от залипания `0.0f` при раскрутке сигнала отложенного выполнения, отсутствие коллизий 64-битного ключа `BuildReachKey` на высоких `Region.id` и поворотах цели, тиканье `CompCanBeDormant.TickRareWorker`, соблюдение `Building.MinTickIntervalRate == 6`, отклонение небезопасных полиморфных графов в `WorkerThreadSafetyAuditor` и 100%-ный паритет ключей локализации EN/RU/ZH.
66. `66_TopModCompatibilityGuardsAndDiagnostics` — совместимость с `Camera+` (`Postfix` vs `Prefix` на `DrawDynamicThings`), `Locks` / `Hospitality` (`Building_Door.PawnCanOpen`), `Dubs Bad Hygiene` / `LightsOut` (`SetupMoveIntoNextCell`), `HAR` (`TryCreateThought`), `VEF` / `CE` (`Verb.TryFindShootLineFromTo`, `DoBill`), `Pick Up And Haul` (`StoreUtility.IsGoodStoreCell`), `Slower Pawn Tick Rate` (`Thing.UpdateRateTicks`), `PortraitsCache.Get`, авто-отключение воркеров при `RimThreaded` и генерация диагностического отчёта.
67. `67_CodeReviewRound2Hardening` — сохранение границ `WorkerThreadSafetyAuditor` / `ComfyTempCache` при внутренних `GetValueUnfinalized`-патчах VEF, учёт `StatWorker.StatOffsetFromGear` и перезапись первичного слота `L2` при `cacheStaleAfterTicks = 0`, пробуждение воркеров из `ExcessParkLock` после `0 → N`, защита `CanReserve` на неспавненных зданиях с `InteractionCell`, изоляция `Pawn.DynamicDrawPhaseAt` без раздувания `PreDraw` для статических зданий, детекция `__Canon` generic Harmony-патчей и отклонение `NonVanillaRoot`.
68. `68_BlockACompScheduleObserveAuditorStatLockAndWorldPawns` — `O(1)` проверка `DefCompSchedule` по `_version` и `compsByTypeLast` с защитой от мутаций компов, ленивый BFS регионов в `ObserveSurroundingThings`, границы аудитора и cold-cache deferral (`GetDisabledWorkTypes`, `SkillRecord`, `Precept_Role.IsAssigned`, `VerbTracker`, noble short-circuit `Precept_Weapon`), реентрантная элизия `_tHoldsSharedStatLock` и быстрый путь неспавненных `WorldPawns`.
69. `69_BlockBDoBillSubsetTwoTierSpinPoolWorkerIntervalAndQuestTick` — регистрация коллекций в `SpatialChunkIndex.IsMapManagedCollection` (вкл. `Scribe`-гвард и null-def защиту), subset-поиск и однократная мемоизация `WorkGiver_DoBill.JobOnThing`, двухступенчатый `TurboSpinPool.ParallelForTwoTier` (>2.8 оборота кольца), воркерный `TickInterval` с `SafeCatchUpWorkerIntervalJobChange` (вкл. переходы `Toil` внутри `JobDriver`), 6-клеточный `TryInteractRandomly` и 30-дневный `O(1)` гейт `QuestManagerTick` (вкл. самоудаляющиеся `QuestPart` и `SubquestGenerator`).
70. `70_BlockCLabelCacheAlertsZoomProgressBarPreDrawAndInvisibility` — отсутствие взаимного вытеснения слотов `LabelCache` (`9999f` vs `52f`) и изоляция шрифтов `ThingLabelWidthCache` от `GenUI.GetWidthCached()`, same-tick / same-frame дедупликация `Alert.Recalculate` без задержки `Alert_Critical`, однопроходный `BreakRiskAlertUtility` (с `ThingVersion` и караванами), `Alert_FireInHomeArea` (`FireCountDirty`), зум-отсечение `MoteProgressBar`, фильтрация `_preDrawThings` и SeqLock-кэш `InvisibilityUtility`.
71. `71_PreProdAuditRuntimeHarmonyProgressBarGravshipSlaveCatchUpAndStatGuards` — автоматическая lock-free детекция динамических runtime-патчей и анпатчей Harmony 3.0 (`state` / `originals` / `Installing.v1`), поэкземплярная изоляция стабов `SubEffecter_ProgressBar` (`alwaysShow` без перехвата чужим баром и без off-screen пинг-понга спавна), сохранение `jobsGivenRecentTicks.Count == 0` при `delta == 1` в `SafeCatchUpWorkerIntervalJobChange`, инвалидация `FastStatCache` по `BumpRoleEpoch`, тик добавленных частей у самозаменяющихся `QuestPartActivable`, стабильность кэша `JoyousPresence` для рабов колонии, отсутствие двойного вызова внешних `GetValue(StatRequest)`-постфиксов на `MinifiedThing`, отложенное выполнение внешне пропатченного `PawnCapacitiesHandler.GetLevel` на воркерах, исключение `Alert_Custom` из троттлинга и проверка `IsModdedAssembly` для имён `Systems*` / `Unity*`.
72. `72_ModdedHolderAuditorCoInductiveRecursionGuard` — коиндуктивная защита `WorkerThreadSafetyAuditor` (`EvaluateHolderGroup`, `_activeVerificationMask`, условные гипотезы `_currentHypothesesUsed` / `ProvisionalDeps`) от взаимной бесконечной рекурсии `StackOverflowException` на модовых сборках (`IThingHolder`, `Thing.SpawnedParentOrMe as IThingHolder`, 2-групповые циклы геттеров на примере `ISEKAI RPG Leveling`).
73. `73_PreProdHardeningHarmonyReflectedTypeStaleNeg1BarSmallColonyWeatherUvAndQuestShift` — нормализация `ReflectedType != DeclaringType` и open generic-токенов (`ThingOwner<T>.GetAt`) в `ModCompatibility`, мгновенное обновление `stat.cacheable` характеристик при `cacheStaleAfterTicks = -1` (`ISEKAI LiveMaxHitPoints`), совместимость `ColonistBarGrouping` с `Vehicle Framework` / `Useful Marks` и сворачивание групп на колониях `<= 24` пешек, обёртка UV-координат погоды/шейдеров на Uncapped Speed 4 и защита `QuestManagerTick` от сдвига списка при самоудалении квеста в середине тика.
