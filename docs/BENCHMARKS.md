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

## 5. Паритет симуляции (`simulationParity`)

Сравнение контрольных метрик жизнедеятельности колонии между чистой игрой и оптимизированным прогоном подтверждает отсутствие потерь логики (`0` ошибок во всех прогонах):
- **`Bench100_Colony` (`2 500` тиков):** `colonists = 100 → 100`, `animals = 65`, `avgMood = 0.4824`, `avgFood = 0.5953`, `avgRest = 0.6009`, `hauled = 12`, `meals = 1`, `sown = 86–87`, `harvested = 76–78`, `research = 3`, `repaired = 10`, `errors = 0`.
- **`Bench100_Raid` (`2 500` тиков):** `hostiles = 70`, `shotsFired = 411–412`, `damageDealt = 3251–3602`, `errors = 0`.
- **`Bench100_DLC_MultiMap` (`10 000` тиков):** `maps = 2`, `totalPawns = 194`, `colonists = 108 → 108`, `avgRest = 0.5036`, `hauled = 312–319`, `meals = 13–15`, `sown = 412–419`, `harvested = 93–99`, `repaired = 40`, `errors = 0`.

---

## 6. Автоматический набор из 29 тестов корректности и граничных случаев

Запускается командой:
```powershell
powershell -ExecutionPolicy Bypass -File Benchmarks\Run-Benchmark.ps1 -Mode edgecases -Save Bench100_Colony
```

Все **29 / 29** in-engine тестов проходят с `errorCount = 0`:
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
