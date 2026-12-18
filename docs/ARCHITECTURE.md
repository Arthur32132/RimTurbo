# Архитектура RimTurbo 1.7

В этом документе описано устройство подсистем `Source/RimTurbo/`, модель памяти и потокобезопасности, стратегия инвалидации кэшей и гарантии полного паритета симуляции с ванильной игрой **RimWorld 1.7 (`Waylith` / `.NET 8–10`)**.

---

## 1. Принципы проектирования

1. **Никакого «троттлинга» игровой логики:** пешки не пропускают тики потребностей, прицеливания, передвижения или обновления статусов на экране камеры. Любое ускорение достигается за счёт распараллеливания чтения/расчётов, устранения повторных пересчётов одного и того же состояния и замены линейных/квадратичных переборов индексами `O(1)`.
2. **Строгий детерминизм и изоляция мутаций:** рабочие потоки пула (`TurboSpinPool`) исполняют только потокобезопасные вычисления и чтение/заполнение SeqLock-кэшей. Любое изменение глобальных списков игры (`ReservationManager`, `RegionAndRoomUpdater`, `ListerThings`, `ThingGrid`, звук/эффектеры на экране) либо атомарно коммитится на главном потоке в исходном порядке пешек, либо перехватывается сигналом `DeferToMainThreadSignal` и передаётся главному потоку без потери сайд-эффектов.
3. **Защита от MESI False Sharing и GC-пауз:** горячие структуры межпоточного взаимодействия (`PaddedCounter`, `ParallelPawnWork`) выровнены по 64-байтной границе кэш-линии (`[StructLayout(LayoutKind.Sequential, Size = 64)]`), а тракты `OnGUI` (`ColonistBar`, HUD-оверлей, вкладка «Работа») спроектированы без покадровых аллокаций строк и массивов.
4. **Безопасность сохранений и откатов (`Epoch & Version Invalidation`):** все кэши привязаны к глобальным эпохам (`_globalEpoch`, `_envEpoch`, `_reachEpoch`, `_roleEpoch`) и индивидуальным версиям объектов (`ThingVersions`). При загрузке другого сейва, создании новой карты или откате игрового времени (`TicksGame` назад) устаревшие записи мгновенно отвергаются.

---

## 2. Карта модулей (`Source/RimTurbo/`)

### 2.1. Ядро многопоточности и кэширования (`RimTurbo.Core`)

| Модуль | Назначение и ключевые механизмы |
|---|---|
| **`TurboSpinPool.cs`** | Низкоуровневый пул постоянных рабочих потоков. Через Win32 `GetLogicalProcessorInformationEx` определяет как гибридные архитектуры (P-ядра / E-ядра Intel 12–14 поколений), так и физические ядра негибридных SMT-процессоров (Intel 8–11 поколений, AMD Ryzen) в пределах одного домена кэша L3 (`RelationCache`), привязывает потоки симуляции к физическим ядрам (`SetThreadAffinityMask`, без нулевого ядра при `>= 3` ядрах) и отключает системное энергосбережение EcoQoS (`PowerThrottlingExecutionSpeed`). Остаётся в коротком spin-режиме между тиками (`55 мкс`) и паркуется на `Monitor.Wait` после окончания кадра. |
| **`ParallelPreTickEngine.cs`** | Двухфазный конвейер тика списка объектов (`TickList`). Классифицирует пешек по текущему `JobDriver` / `Toil` (`FullPawnStepDelay`, `FullPawnStepWalk`, `FullPawnStepSleep`, `FullPawnStepCooldown`, `FullPawnStepWarmup`, `PreTickActionsLightCommit`, `VerifyAndWarmOnly`), параллельно проверяет `endConditions`, рассчитывает стоимости шага и прогревает `StatDef` / красоту / стиль / ситуативные мысли на воркерах, а затем последовательно применяет коммит на главном потоке. Также ускоряет базовые `Mote` и `WorldPawns`. |
| **`FastStatCache.cs`** | Двухуровневый кэш значений `StatWorker.GetValue`: потоко-локальный **`L1`** (`8 192` слота = `128 КБ` на поток, помещается в L2-кэш ядра без синхронизации) и разделяемый **`L2`** (`262 144` слота = `4.2 МБ`, помещается в L3-кэш CPU) на чётно-нечётном **SeqLock** (`uint Seq`). Ключ учитывает `thingIDNumber`, `ThingVersion`, индекс `StatDef`, `applyPostProcess` и позиционный класс (`PosNone`, `PosGlowOnly`, `PosRoomGlowOutdoors`, `PosFullCell`). |
| **`FastPathFinderPatches.cs`** | Ускорение путеводителя Waylith 1.7 (`PathFinder` и `PathFinderMapData`). Отслеживает грязные индексы через `CalcGridTracker` и `DoorBlockedTracker` (очищая только затронутые ячейки вместо всей сетки карты), кэширует и пакетирует `MapGridRequest` без лишней синхронизации `JobHandle` и заменяет оценку конуса дружественного огня быстрым расчётом без аллокаций (максимальное расхождение с ванилью `0.000000`). |
| **`FastWorkAndSearchPatches.cs`** | Оптимизация `JobGiver_Work`, `WorkGiver_DoBill`, `WorkGiver_Grower`, `Reachability` и боевого поиска целей `AttackTargetFinder`. Включает 32K-слотовый эпохальный кэш `Reachability`, негативный кэш пустых сканеров `EmptyScannerCache`, сегментированный `GrowerSegmentedCellEnumerable` без `yield`-аллокаций (с точным сбросом `wantedPlantDef` на границе каждой зоны посева) и SeqLock-кэш проверки прострела `Verb.CanHitTargetFrom` / `CanSee`. |
| **`MapSpatialCache.cs`** | Покартовый пространственный индекс (`MapData`): разреженно очищаемая сетка занятости клеток пешками `PawnCountPerCell`, клеточные кэши красоты (`CellBeauty`) и доминирования идеологического стиля (`CellStyleVal`), AABB-ограничители врагов и колонистов, счётчики раненых/операций и `O(1)` флаги активных событий всех 5 DLC (ритуалы *Ideology*, кровавый дождь *Anomaly*, вакуум и грави-двигатель *Odyssey*). |
| **`FastPawnTickPatches.cs`** | Динамическое определение того, переопределяют ли конкретные подклассы `Gene`, `Hediff`, `HediffComp`, `Ability` и `AbilityComp` методы `Tick` / `TickInterval`. Для здоровых пешек и чистых счётчиков (`PawnHeldTickCache`, `CleanHealthSlot`, `GeneTickSlot`) устраняет тысячи пустых обходов списков за тик с полным сохранением срабатывания `HediffGiver` (гипотермия, тепловой удар, распад иммунитета). Кэширует комфортные температуры и `CombinedDisabledWorkTags`. |
| **`FastColonyThoughtCache.cs`** | Сводит квадратичные `O(N²)` проверки общеколониальных мыслей к `O(1)` на карту: `ThoughtWorker_YoungstersMoodBase`, `ThoughtWorker_JoyousPresence`, `ThoughtWorker_BedroomJealous`, плотность священных животных `PlayerVeneratedAnimalBodySizePerCapita` и быстрый 89-клеточный радиальный обход `PawnObserver.ObserveSurroundingThings`. |
| **`FastReservationCache.cs`** | Теневой `HashSet<LocalTargetInfo>` в `ConditionalWeakTable` для `ReservationManager` и `PhysicalInteractionReservationManager`: мгновенно отсекает незарезервированные цели за `O(1)` вместо линейного сканирования списка всех резерваций карты. |
| **`FastThingCompPatches.cs`** | Предкомпилированное по `ThingDef.shortHash` расписание `DefCompSchedule`, содержащее только индексы тех `ThingComp`, которые реально переопределяют `CompTick` или `CompTickInterval`. |
| **`OverlayAndSpeedPatches.cs`** | Снятие потолка `900 TPS` на 4-й скорости (`Ultrafast`), кэширование идеологических ролей `Precept_Role`, zero-alloc рендеринг иконок и подписей `ColonistBarColonistDrawer`, отсечение невидимых портретов (`viewport culling`) в окне `Page_ConfigureStartingPawns` для 100 стартовых пешек и отрисовка живого HUD-счётчика `TPS / мс / FPS / Пешек`. |
| **`FieldAccess.cs`** | Типизированные быстрые делегаты и `[UnsafeAccessor]` для обращения к закрытым полям движка без накладных расходов `FieldInfo.GetValue` и боксинга. |
| **`FastMapAndWorldPatches.cs`** | Однопроходный `Plant.TickLong`, кэши `SteadyEnvironmentEffects` / `TempTerrainManager` / `FreezeManager` (*Odyssey*), сброс шейдера ветра `WindManager` один раз за кадр, ускорения `FleckManager`, `WildPlantSpawner`, `PowerNet`, `Ideo`, `WorldObjectsHolder`, `WorldPathGrid`, `QuestManager`, `MapComponentTick` и плоский `WorldPawnGC`. |
| **`SpatialChunkIndex.cs`** | Разбиение карты на чанки `16×16`: отсечение невидимых объектов в `DynamicDrawManager` (до `60×` на плотных картах) и кольцевой поиск `GenClosest` (до `21×`) с точным соблюдением порядка отрисовки, `IHaulSource` и приоритетов. |
| **`FastModdedLookupsPatches.cs`** | `O(1)` таблицы по `Def.index` для `HediffSet`, `Pawn_GeneTracker`, `Pawn_SkillTracker`, `Pawn_NeedsTracker` с проверкой `List<T>._version` (прямые мутации списков модами остаются корректными). |
| **`WorkerThreadSafetyAuditor.cs`** | Рекурсивный IL-аудит графа вызовов (`MaxDepth = 24`) при старте: `ThoughtWorker`, предикаты `Toil`, цепочки `StatWorker` / `StatPart` допускаются на воркеры только при доказанной потокобезопасности (fail-closed). |
| **`FastFrameRenderPatches.cs`** | Рендер и FPS: zero-boxing силуэты пешек на отдалении, кэш активных слоёв секций карты (`Section.DrawSection`, `SunShadows`) и зум-фильтрация `ThingOverlaysOnGUI` / `Pawn.DrawGUIOverlay`. |
| **`ModCompatibility.cs`** | Детектор многоэтажных модов (`dd.Logical Floors` / `MultiFloors`) и внешних Harmony-патчей на те же методы: при обнаружении соответствующие быстрые пути уступают ванильному коду. |

---

### 2.2. Управление крупной колонией и интерфейс (`RimTurbo.Work` и `RimTurbo.UI`)

#### `WorkAutoAssigner.cs` — Математическое распределение приоритетов работ (`1–4`)
1. **Матрица эффективности `Score(pawn, workType)`:** учитывает средний/профильный уровень навыков `relevantSkills`, множитель страсти (`Minor` / `Major`), физические способности пешки (*Работа*, *Зрение*, *Движение*, *Общение*), запреты `WorkTags`, идеологические и титульные ограничения DLC, а для *Охоты* — наличие безопасного дальнобойного оружия без радиуса взрыва (`explosiveRadius == 0`).
2. **Сравнительное преимущество Рикардо:** нормирует оценку каждой работы относительно альтернативной ценности пешки в её лучших профессиях, чтобы редкий врач-учёный не забивался рядовой стройкой или переноской.
3. **Покрытие `[1]` и 2-opt балансировка:** гарантирует назначение лучших специалистов на приоритет `[1]` во всех доступных колонии типах работ с последующей парной 2-opt оптимизацией нагрузки на пешку; формирует эшелон дублёров `[2]`, контур обучения по страсти `[3]`, выделенный тыл носильщиков/уборщиков `[1]` и обнуляет `[0]` непрофильные сложные ремёсла (что одновременно ускоряет `JobGiver_Work`).

#### `ColonistBarGrouping.cs` — Умная группировка портретов верхней панели
- Перехватывает формирование записей `ColonistBar` и раскладывает пешек по стабильным корзинам `GroupBucket`:
  - **По ролям (`ByRole`):** *Тревога*, *В бою*, *Медики*, *Стройка*, *Агро*, *Ремесло*, *Наука*, *Тыл*.
  - **Бой (`ByCombat`):** *Тревога*, *Стрелки*, *Ближний*, *Без оружия*, *Мирные*.
  - **Статус (`ByStatus`):** *Критично*, *Риск срыва*, *В бою*, *Без дела*, *Работа*, *Сон*.
  - **Отряды (`BySquads`):** фиксированные отряды по `10–50` пешек (настраивается слайдером).
  - **Другие карты и караваны:** автоматические чипы `Карта: ...` и `Караван: ...` с быстрым переходом камеры.
- Все подписи, ширины чипов и делегаты подсказок кэшируются внутри `GroupBucket` и пересчитываются только при изменении состава группы, масштаба интерфейса (`Prefs.UIScale`) или языка игры.

#### `ChangelogNotifier.cs` — Письмо «Что нового» после обновления (`v1.3.0`)
- **Когда показывается:** Harmony-постфикс `Game.FinalizeInit` → `LongEventHandler.ExecuteWhenFinished` → `TryPostLetter()`. Если `ModMetaData.ModVersion` новее `lastSeenChangelogVersion` из настроек мода, считается список пропущенных версий (`ComputePending`, не более 6). Пустой `lastSeen` (новая установка) → приветствие + только текущая версия. В любом `BenchMode` письмо не создаётся.
- **Как показывается:** `ChangelogLetter : Letter` добавляется напрямую в `LetterStack.LettersListForReading` (минуя `ReceiveLetter`): без звука, автопаузы, записи в `Archive` и расхода `UniqueIDsManager`. `LetterDef` `RimTurbo_ChangelogLetter` — золотой, без мигания и подпрыгивания. ЛКМ открывает `Dialog_RimTurboChangelog`, ПКМ убирает письмо; оба действия вызывают `MarkSeen()` (запись `ModSettings.Write()`, а не `.rws`).
- **Безопасность сохранений:** префикс `LetterStack.ExposeData` (только `Scribe.mode == Saving`) временно изымает `ChangelogLetter` из списка, а `Finalizer` возвращает его на ту же позицию даже при исключении. Мод по-прежнему не пишет в сейв ничего своего.
- **Тексты:** список `Entries` (версия + дата, от новой к старой) и ключи `RimTurbo_Changelog_X_Y_Z` в `Keyed`. Порядок поиска текста: активный язык → английский `Keyed` (для языков без перевода). Версия без ключа не показывается и тихо отмечается просмотренной.
- **При каждом релизе:** добавить строку в `Entries` и ключ `RimTurbo_Changelog_X_Y_Z` во все три файла `Keyed` (паритет проверяет `Prepare-Workshop.ps1`).

---

### 2.3. Локализация (`Languages/`)
- **Языки:** `English` (эталонный набор ключей), `Russian`, `ChineseSimplified` (`简体中文`). Папки названы по legacy-имени языка RimWorld (`ChineseSimplified` сопоставляется с `ChineseSimplified (简体中文)`).
- **Состав:** `Keyed/RimTurbo_Keys.xml` (весь UI, настройки, письмо и тексты изменений) + `DefInjected/ScenarioDef` для сценария `RimTurbo_Colony100`.
- **Фолбэки в коде:** `WorkAutoAssigner.Tr` / `TrFmt` возвращают встроенную английскую строку, если ключа нет в активном языке; `ChangelogNotifier.TryGetText` дополнительно читает английский `Keyed`.
- **Проверка:** `Prepare-Workshop.ps1` требует 100% совпадения ключей EN/RU/ZH; тест `58` проверяет ключи и `DefInjected` на активном языке (запускать с `Run-Benchmark.ps1 -Language "..."`).

---

### 2.4. Встроенный профилировщик и тестовый стенд (`RimTurbo.Benchmarks`)
- **`ColonyScenarioBuilder.cs`** — детерминированный генератор эталонных сохранений (`Bench100_Colony`, `Bench100_Raid`, `Bench100_DLC_MultiMap`, а также стартовых лагерей сценария `RimTurbo_Colony100` в 4 биомах).
- **`BenchmarkRunner.cs`** — автоматический прогонщик режимов `baseline`, `optimized`, `profile`, `fps` и `edgecases` (71 интеграционная проверка внутри живого движка RimWorld 1.7, в т.ч. на любом языке игры через `Run-Benchmark.ps1 -Language`) с выгрузкой JSON-телеметрии (`End-to-End TPS`, `Pure Sim TPS`, `Mean / P50 / P95 / P99`, `FPS`, `simulationParity`, поквартальные окна `tickWindows2500`).
- **`DeepTickProfiler.cs`** — инструментальный профилировщик горячих методов симуляции и UI с экспортом Markdown-отчётов.
