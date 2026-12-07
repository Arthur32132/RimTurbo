using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimTurbo.Benchmarks;

public static class ColonyScenarioBuilder
{
    public const string ColonySaveName = "Bench100_Colony";
    public const string RaidSaveName = "Bench100_Raid";
    public const string MultiMapDlcSaveName = "Bench100_DLC_MultiMap";

    private static ThingDef Def(string name, ThingDef fallback = null) =>
        DefDatabase<ThingDef>.GetNamedSilentFail(name) ?? fallback;

    private static TerrainDef Terr(string name, TerrainDef fallback = null) =>
        DefDatabase<TerrainDef>.GetNamedSilentFail(name) ?? fallback;

    public static void Populate100PawnColony(Map map)
    {
        Rand.PushState(14600100);
        try
        {
            Log.Message("[RimTurbo Bench] Building deterministic 100-colonist bustling base...");

            // Remove starting crashlanded pawns/items so we have exact deterministic counts
            List<Pawn> initialPawns = map.mapPawns.FreeColonistsSpawned.ToList();
            foreach (Pawn p in initialPawns)
            {
                if (!p.Destroyed) p.Destroy();
            }

            IntVec3 center = map.Center;
            CellRect compound = CellRect.CenteredOn(center, 96, 96);

            TerrainDef soil = TerrainDefOf.Soil;
            TerrainDef woodFloor = Terr("WoodPlankFloor", TerrainDefOf.PavedTile);
            TerrainDef tileFloor = TerrainDefOf.PavedTile;
            ThingDef wallDef = ThingDefOf.Wall;
            ThingDef doorDef = ThingDefOf.Door;
            ThingDef woodStuff = ThingDefOf.WoodLog;
            ThingDef stoneStuff = Def("BlocksGranite", woodStuff);

            // 1. Clear compound footprint (trees, rocks, water/marsh, roofs, fog)
            foreach (IntVec3 c in compound.ExpandedBy(8))
            {
                if (!c.InBounds(map)) continue;
                map.fogGrid.Unfog(c);
                map.roofGrid.SetRoof(c, null);
                List<Thing> things = map.thingGrid.ThingsListAt(c).ToList();
                for (int i = things.Count - 1; i >= 0; i--)
                {
                    Thing t = things[i];
                    if (t != null && !t.Destroyed && t.def.destroyable)
                    {
                        t.Destroy();
                    }
                }
                TerrainDef curTerr = map.terrainGrid.TerrainAt(c);
                if (curTerr.passability == Traversability.Impassable || curTerr.IsWater || curTerr.fertility <= 0f)
                {
                    map.terrainGrid.SetTerrain(c, soil);
                }
                map.areaManager.Home[c] = true;
            }

            // Unlock key industrial research so electric stoves/tailor/smithy/hi-tech benches work cleanly
            UnlockBaseTech();
            ResearchProjectDef activeProj = DefDatabase<ResearchProjectDef>.AllDefsListForReading
                .FirstOrDefault(r => !r.IsFinished && r.baseCost >= 2000f && r.knowledgeCategory == null);
            if (activeProj != null)
            {
                Find.ResearchManager.SetCurrentProject(activeProj);
            }

            // 2. Build 4 Barracks Wings (25 beds each = 100 beds)
            ThingDef bedDef = Def("Bed", ThingDefOf.SleepingSpot);
            ThingDef endTableDef = Def("EndTable");
            ThingDef lampDef = Def("StandingLamp", ThingDefOf.TorchLamp);

            BuildBarracksWing(map, new CellRect(center.x - 44, center.z + 10, 40, 32), wallDef, doorDef, stoneStuff, woodFloor, bedDef, endTableDef, lampDef, woodStuff);
            BuildBarracksWing(map, new CellRect(center.x + 4, center.z + 10, 40, 32), wallDef, doorDef, stoneStuff, woodFloor, bedDef, endTableDef, lampDef, woodStuff);
            BuildBarracksWing(map, new CellRect(center.x - 44, center.z - 42, 40, 32), wallDef, doorDef, stoneStuff, woodFloor, bedDef, endTableDef, lampDef, woodStuff);
            BuildBarracksWing(map, new CellRect(center.x + 4, center.z - 42, 40, 32), wallDef, doorDef, stoneStuff, woodFloor, bedDef, endTableDef, lampDef, woodStuff);

            // 3. Build Central Dining / Recreation / Workshop Complex
            CellRect centralHall = new CellRect(center.x - 44, center.z - 8, 88, 16);
            BuildRoomShell(map, centralHall, wallDef, doorDef, stoneStuff, tileFloor, roofed: true);

            // Tables & chairs on left side of central hall
            ThingDef tableDef = Def("Table2x2c");
            ThingDef chairDef = Def("DiningChair", Def("Stool"));
            for (int tx = centralHall.minX + 4; tx <= centralHall.minX + 28; tx += 6)
            {
                for (int tz = centralHall.minZ + 4; tz <= centralHall.maxZ - 4; tz += 6)
                {
                    IntVec3 tc = new IntVec3(tx, 0, tz);
                    TrySpawnBuilding(map, tableDef, woodStuff, tc, Rot4.North);
                    if (chairDef != null)
                    {
                        TrySpawnBuilding(map, chairDef, woodStuff, tc + new IntVec3(-1, 0, 0), Rot4.East);
                        TrySpawnBuilding(map, chairDef, woodStuff, tc + new IntVec3(2, 0, 0), Rot4.West);
                        TrySpawnBuilding(map, chairDef, woodStuff, tc + new IntVec3(0, 0, -1), Rot4.North);
                        TrySpawnBuilding(map, chairDef, woodStuff, tc + new IntVec3(0, 0, 2), Rot4.South);
                    }
                }
            }

            // Recreation pins & chess tables
            ThingDef horseshoeDef = Def("HorseshoesPin");
            if (horseshoeDef != null)
            {
                for (int hx = center.x - 10; hx <= center.x + 10; hx += 5)
                {
                    TrySpawnBuilding(map, horseshoeDef, woodStuff, new IntVec3(hx, 0, center.z + 9), Rot4.North);
                }
            }

            // Workbenches + RepeatForever Bills on right side of central hall
            SpawnWorkbenchesWithBills(map, new IntVec3(center.x - 8, 0, centralHall.minZ + 3), "ElectricStove", "FueledStove", null, "CookMealSimple", 6);
            SpawnWorkbenchesWithBills(map, new IntVec3(center.x - 8, 0, centralHall.maxZ - 3), "TableButcher", null, woodStuff, "ButcherCorpseFlesh", 4);
            SpawnWorkbenchesWithBills(map, new IntVec3(center.x + 14, 0, centralHall.minZ + 3), "ElectricTailoringBench", "HandTailoringBench", null, "Make_Apparel_Parka", 5);
            SpawnWorkbenchesWithBills(map, new IntVec3(center.x + 14, 0, centralHall.maxZ - 3), "TableStonecutter", null, woodStuff, "Make_StoneBlocksAny", 5);
            SpawnWorkbenchesWithBills(map, new IntVec3(center.x + 30, 0, centralHall.minZ + 3), "SimpleResearchBench", null, woodStuff, null, 4);

            // Power grid: Chemfuel/Wood generators + batteries + conduits along central spine
            BuildPowerSpine(map, compound, center, lampDef);

            // 4. Stockpile Zones (4 specialized stockpiles)
            CreateStockpile(map, new CellRect(center.x - 46, center.z + 44, 22, 10), StoragePriority.Preferred);
            CreateStockpile(map, new CellRect(center.x - 20, center.z + 44, 22, 10), StoragePriority.Normal);
            CreateStockpile(map, new CellRect(center.x + 6, center.z + 44, 22, 10), StoragePriority.Normal);
            CreateStockpile(map, new CellRect(center.x + 30, center.z + 44, 16, 10), StoragePriority.Low);

            // 5. Growing Zones (partially grown + harvestable + empty cells to sow!)
            CreateFarmZone(map, new CellRect(center.x - 46, center.z - 56, 22, 12), Def("Plant_Rice", ThingDefOf.Plant_Potato));
            CreateFarmZone(map, new CellRect(center.x - 20, center.z - 56, 22, 12), Def("Plant_Corn", ThingDefOf.Plant_Potato));
            CreateFarmZone(map, new CellRect(center.x + 6, center.z - 56, 20, 12), Def("Plant_Cotton", ThingDefOf.Plant_Potato));
            CreateFarmZone(map, new CellRect(center.x + 28, center.z - 56, 18, 12), Def("Plant_Healroot", ThingDefOf.Plant_Potato));

            // 6. Scatter 360 haulable resource stacks around perimeter so haulers & crafters stay busy
            ThingDef[] haulDefs = new[]
            {
                ThingDefOf.Steel,
                ThingDefOf.WoodLog,
                Def("RawRice", ThingDefOf.RawPotatoes),
                Def("RawCorn", ThingDefOf.RawPotatoes),
                Def("Cloth", ThingDefOf.WoodLog),
                ThingDefOf.MealSimple,
                Def("MedicineHerbal", ThingDefOf.Steel),
                Def("ChunkGranite", Def("ChunkSandstone", ThingDefOf.Steel))
            }.Where(d => d != null).ToArray();

            int spawnedStacks = 0;
            for (int i = 0; i < 360; i++)
            {
                IntVec3 pos = FindWalkableCellNear(map, compound.ExpandedBy(14), avoidRect: centralHall);
                if (!pos.IsValid) continue;
                ThingDef td = haulDefs[i % haulDefs.Length];
                Thing stack = ThingMaker.MakeThing(td);
                stack.stackCount = Math.Min(td.stackLimit, Math.Max(1, td.stackLimit / 2));
                GenPlace.TryPlaceThing(stack, pos, map, ThingPlaceMode.Near);
                spawnedStacks++;
            }

            // 7. Scatter 220 filth inside compound for cleaning jobs & room cleanliness dynamics
            ThingDef filthDirt = Def("Filth_Dirt", ThingDefOf.Filth_Dirt);
            ThingDef filthTrash = Def("Filth_Trash", filthDirt);
            for (int i = 0; i < 220; i++)
            {
                IntVec3 fc = compound.RandomCell;
                if (fc.InBounds(map) && fc.Walkable(map))
                {
                    FilthMaker.TryMakeFilth(fc, map, (i % 3 == 0) ? filthTrash : filthDirt);
                }
            }

            // Damage ~40 wall cells slightly so Repair WorkGiver has real targets
            int damagedCount = 0;
            foreach (Building b in map.listerBuildings.allBuildingsColonist)
            {
                if (b.def == wallDef && b.def.useHitPoints && damagedCount < 40 && Rand.Chance(0.08f))
                {
                    b.HitPoints = Math.Max(10, (int)(b.MaxHitPoints * 0.75f));
                    map.listerBuildingsRepairable.Notify_BuildingTookDamage(b);
                    damagedCount++;
                }
            }

            // 8. Spawn 20 Colony Animals
            PawnKindDef animalKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Muffalo")
                                  ?? DefDatabase<PawnKindDef>.GetNamedSilentFail("Alpaca")
                                  ?? DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(k => k.RaceProps.Animal && !k.RaceProps.predator);
            int spawnedAnimals = 0;
            if (animalKind != null)
            {
                for (int i = 0; i < 20; i++)
                {
                    IntVec3 ac = FindWalkableCellNear(map, compound, centralHall);
                    if (!ac.IsValid) continue;
                    Pawn animal = PawnGenerator.GeneratePawn(new PawnGenerationRequest(animalKind, Faction.OfPlayer, PawnGenerationContext.NonPlayer, map.Tile, forceGenerateNewPawn: true));
                    GenSpawn.Spawn(animal, ac, map);
                    spawnedAnimals++;
                }
            }

            // 9. Spawn 100 Humanlike Player Colonists with diverse skills, priorities & schedules
            Ideo playerIdeo = Faction.OfPlayer.ideos?.PrimaryIdeo;
            List<WorkTypeDef> allWorkTypes = DefDatabase<WorkTypeDef>.AllDefsListForReading;
            int spawnedColonists = 0;

            for (int i = 0; i < 100; i++)
            {
                PawnGenerationRequest req = new PawnGenerationRequest(
                    PawnKindDefOf.Colonist,
                    Faction.OfPlayer,
                    PawnGenerationContext.PlayerStarter,
                    tile: map.Tile,
                    forceGenerateNewPawn: true,
                    allowDead: false,
                    allowDowned: false,
                    canGeneratePawnRelations: i < 45,
                    mustBeCapableOfViolence: i < 65,
                    colonistRelationChanceFactor: 0.6f,
                    forceAddFreeWarmLayerIfNeeded: true,
                    fixedIdeo: playerIdeo,
                    developmentalStages: DevelopmentalStage.Adult);

                Pawn pawn = PawnGenerator.GeneratePawn(req);
                IntVec3 spawnCell = FindWalkableCellNear(map, compound, avoidRect: CellRect.Empty);
                if (!spawnCell.IsValid) spawnCell = DropCellFinder.TradeDropSpot(map);
                GenSpawn.Spawn(pawn, spawnCell, map);

                if (pawn.workSettings != null)
                {
                    pawn.workSettings.EnableAndInitialize();
                    for (int w = 0; w < allWorkTypes.Count; w++)
                    {
                        WorkTypeDef wt = allWorkTypes[w];
                        if (pawn.WorkTypeIsDisabled(wt)) continue;
                        // Rotate primary specialization across colonists + enable hauling/cleaning broadly
                        int prio = 3;
                        if ((i + w) % 5 == 0) prio = 1;
                        else if ((i + w) % 3 == 0) prio = 2;
                        if (wt == WorkTypeDefOf.Firefighter || wt == WorkTypeDefOf.Doctor) prio = 1;
                        pawn.workSettings.SetPriority(wt, prio);
                    }
                }

                // Stagger schedules slightly so needs, sleep, joy, social & work all run simultaneously
                if (pawn.timetable != null)
                {
                    int shift = (i % 4) * 2;
                    for (int hr = 0; hr < 24; hr++)
                    {
                        int localHr = (hr + shift) % 24;
                        if (localHr < 6) pawn.timetable.SetAssignment(hr, TimeAssignmentDefOf.Sleep);
                        else if (localHr == 6 || localHr >= 21) pawn.timetable.SetAssignment(hr, TimeAssignmentDefOf.Joy);
                        else if (localHr >= 8 && localHr <= 17) pawn.timetable.SetAssignment(hr, TimeAssignmentDefOf.Work);
                        else pawn.timetable.SetAssignment(hr, TimeAssignmentDefOf.Anything);
                    }
                }

                // Give varied realistic initial need levels so not all 100 pawns eat/sleep on the exact same tick
                if (pawn.needs?.food != null) pawn.needs.food.CurLevelPercentage = 0.45f + (i % 10) * 0.05f;
                if (pawn.needs?.rest != null) pawn.needs.rest.CurLevelPercentage = 0.40f + ((i * 3) % 10) * 0.055f;
                if (pawn.needs?.joy != null) pawn.needs.joy.CurLevelPercentage = 0.45f + ((i * 7) % 10) * 0.05f;

                spawnedColonists++;
            }

            // Rebuild dirty regions, rooms, power nets & haulables immediately
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            map.powerNetManager.UpdatePowerNetsAndConnections_First();

            Log.Message($"[RimTurbo Bench] Colony built: Colonists={spawnedColonists}, Animals={spawnedAnimals}, ResourceStacks={spawnedStacks}, Buildings={map.listerBuildings.allBuildingsColonist.Count}");
        }
        finally
        {
            Rand.PopState();
        }
    }

    public static int SpawnHostileRaid(Map map, int targetRaiderCount = 70)
    {
        Rand.PushState(14600999);
        try
        {
            Faction enemyFaction = Find.FactionManager.AllFactions
                .FirstOrDefault(f => !f.def.hidden && !f.defeated && f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction)
                ?? Find.FactionManager.FirstFactionOfDef(FactionDefOf.Pirate);

            if (enemyFaction == null)
            {
                Log.Warning("[RimTurbo Bench] Could not find hostile humanlike faction for raid!");
                return 0;
            }

            PawnKindDef raiderKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Mercenary_Gunner")
                                  ?? DefDatabase<PawnKindDef>.GetNamedSilentFail("Pirate")
                                  ?? enemyFaction.RandomPawnKind();

            if (!RCellFinder.TryFindRandomPawnEntryCell(out IntVec3 entryRoot, map, CellFinder.EdgeRoadChance_Hostile))
            {
                entryRoot = new IntVec3(8, 0, map.Size.z / 2);
            }

            List<Pawn> raiders = new List<Pawn>(targetRaiderCount);
            for (int i = 0; i < targetRaiderCount; i++)
            {
                Pawn raider = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                    raiderKind,
                    enemyFaction,
                    PawnGenerationContext.NonPlayer,
                    tile: map.Tile,
                    forceGenerateNewPawn: true,
                    mustBeCapableOfViolence: true,
                    canGeneratePawnRelations: false));

                IntVec3 loc = CellFinder.RandomClosewalkCellNear(entryRoot, map, 14);
                GenSpawn.Spawn(raider, loc, map);
                raiders.Add(raider);
            }

            LordMaker.MakeNewLord(enemyFaction, new LordJob_AssaultColony(enemyFaction, canKidnap: false, canTimeoutOrFlee: false, sappers: false, useAvoidGridSmart: true, canSteal: false), map, raiders);

            // Draft 35 armed colonists on the side facing the entry root for active combat!
            IntVec3 center = map.Center;
            IntVec3 dir = new IntVec3(Math.Sign(entryRoot.x - center.x), 0, Math.Sign(entryRoot.z - center.z));
            if (dir.x == 0 && dir.z == 0) dir = new IntVec3(1, 0, 0);
            IntVec3 defenseCenter = center + new IntVec3(dir.x * 48, 0, dir.z * 48);

            int drafted = 0;
            foreach (Pawn col in map.mapPawns.FreeColonistsSpawned)
            {
                if (drafted >= 35) break;
                if (col.WorkTagIsDisabled(WorkTags.Violent) || col.equipment?.Primary == null) continue;
                if (col.drafter != null)
                {
                    col.drafter.Drafted = true;
                    IntVec3 defPos = CellFinder.RandomClosewalkCellNear(defenseCenter, map, 12);
                    if (defPos.IsValid && defPos.Walkable(map))
                    {
                        col.pather?.StartPath(defPos, Verse.AI.PathEndMode.OnCell);
                    }
                    drafted++;
                }
            }

            Log.Message($"[RimTurbo Bench] Spawned {raiders.Count} hostile raiders from {enemyFaction.Name} at {entryRoot}; drafted {drafted} defenders.");
            return raiders.Count;
        }
        finally
        {
            Rand.PopState();
        }
    }

    private static void UnlockBaseTech()
    {
        string[] techNames = { "Electricity", "Batteries", "ComplexFurniture", "Smithing", "Machining", "Stonecutting", "ComplexClothing" };
        foreach (string name in techNames)
        {
            ResearchProjectDef proj = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(name);
            if (proj != null && !proj.IsFinished)
            {
                Find.ResearchManager.FinishProject(proj, doCompletionDialog: false);
            }
        }
    }

    private static void BuildBarracksWing(Map map, CellRect rect, ThingDef wallDef, ThingDef doorDef, ThingDef wallStuff, TerrainDef floor, ThingDef bedDef, ThingDef endTableDef, ThingDef lampDef, ThingDef furnStuff)
    {
        BuildRoomShell(map, rect, wallDef, doorDef, wallStuff, floor, roofed: true);

        int bedsPlaced = 0;
        for (int z = rect.minZ + 3; z <= rect.maxZ - 4 && bedsPlaced < 26; z += 5)
        {
            for (int x = rect.minX + 3; x <= rect.maxX - 4 && bedsPlaced < 26; x += 4)
            {
                TrySpawnBuilding(map, bedDef, furnStuff, new IntVec3(x, 0, z), Rot4.North);
                if (endTableDef != null && bedsPlaced % 3 == 0)
                {
                    TrySpawnBuilding(map, endTableDef, furnStuff, new IntVec3(x - 1, 0, z), Rot4.East);
                }
                bedsPlaced++;
            }
        }

        if (lampDef != null)
        {
            TrySpawnBuilding(map, lampDef, null, new IntVec3(rect.CenterCell.x - 8, 0, rect.CenterCell.z), Rot4.North);
            TrySpawnBuilding(map, lampDef, null, new IntVec3(rect.CenterCell.x + 8, 0, rect.CenterCell.z), Rot4.North);
        }
    }

    private static void BuildRoomShell(Map map, CellRect rect, ThingDef wallDef, ThingDef doorDef, ThingDef stuff, TerrainDef floor, bool roofed)
    {
        RoofDef roof = roofed ? RoofDefOf.RoofConstructed : null;
        foreach (IntVec3 c in rect)
        {
            if (!c.InBounds(map)) continue;
            map.terrainGrid.SetTerrain(c, floor);
            if (roofed) map.roofGrid.SetRoof(c, roof);
        }

        IntVec3 midTop = new IntVec3(rect.CenterCell.x, 0, rect.maxZ);
        IntVec3 midBot = new IntVec3(rect.CenterCell.x, 0, rect.minZ);
        IntVec3 midLeft = new IntVec3(rect.minX, 0, rect.CenterCell.z);
        IntVec3 midRight = new IntVec3(rect.maxX, 0, rect.CenterCell.z);

        foreach (IntVec3 edge in rect.EdgeCells)
        {
            if (!edge.InBounds(map)) continue;
            bool isDoor = edge == midTop || edge == midBot || edge == midLeft || edge == midRight ||
                          edge == midTop + new IntVec3(12, 0, 0) || edge == midBot + new IntVec3(-12, 0, 0);
            ThingDef toBuild = isDoor ? doorDef : wallDef;
            TrySpawnBuilding(map, toBuild, stuff, edge, Rot4.North);
        }
    }

    private static void SpawnWorkbenchesWithBills(Map map, IntVec3 start, string primaryBench, string fallbackBench, ThingDef stuff, string recipeName, int count)
    {
        ThingDef benchDef = Def(primaryBench, fallbackBench != null ? Def(fallbackBench) : null);
        if (benchDef == null) return;
        ThingDef actualStuff = benchDef.MadeFromStuff ? (stuff ?? GenStuff.DefaultStuffFor(benchDef)) : null;
        RecipeDef recipe = recipeName != null
            ? (DefDatabase<RecipeDef>.GetNamedSilentFail(recipeName) ?? benchDef.AllRecipes?.FirstOrDefault())
            : null;

        for (int i = 0; i < count; i++)
        {
            IntVec3 pos = start + new IntVec3(i * 4, 0, 0);
            Thing bench = TrySpawnBuilding(map, benchDef, actualStuff, pos, Rot4.South);
            if (bench is Building_WorkTable wt && recipe != null)
            {
                Bill bill = recipe.MakeNewBill();
                if (bill is Bill_Production bp)
                {
                    bp.repeatMode = BillRepeatModeDefOf.Forever;
                }
                wt.billStack.AddBill(bill);
            }
        }
    }

    private static void BuildPowerSpine(Map map, CellRect compound, IntVec3 center, ThingDef lampDef)
    {
        ThingDef conduitDef = Def("PowerConduit");
        ThingDef genDef = Def("WoodFiredGenerator", Def("ChemfuelPoweredGenerator"));
        ThingDef batteryDef = Def("Battery");

        if (conduitDef != null)
        {
            for (int x = compound.minX + 4; x <= compound.maxX - 4; x++)
            {
                PlaceConduit(map, conduitDef, new IntVec3(x, 0, center.z));
            }
            for (int z = compound.minZ + 4; z <= compound.maxZ - 4; z++)
            {
                PlaceConduit(map, conduitDef, new IntVec3(center.x - 24, 0, z));
                PlaceConduit(map, conduitDef, new IntVec3(center.x + 24, 0, z));
            }
        }

        if (genDef != null)
        {
            for (int i = 0; i < 6; i++)
            {
                IntVec3 gp = new IntVec3(compound.maxX - 8, 0, center.z - 12 + i * 4);
                Thing g = TrySpawnBuilding(map, genDef, null, gp, Rot4.North);
                CompRefuelable refuel = g?.TryGetComp<CompRefuelable>();
                refuel?.Refuel(refuel.Props.fuelCapacity);
            }
        }

        if (batteryDef != null)
        {
            for (int i = 0; i < 4; i++)
            {
                Thing bat = TrySpawnBuilding(map, batteryDef, null, new IntVec3(compound.maxX - 12, 0, center.z - 8 + i * 4), Rot4.North);
                CompPowerBattery compBat = bat?.TryGetComp<CompPowerBattery>();
                compBat?.AddEnergy(compBat.Props.storedEnergyMax * 0.8f);
            }
        }

        if (lampDef != null)
        {
            for (int x = center.x - 36; x <= center.x + 36; x += 12)
            {
                TrySpawnBuilding(map, lampDef, null, new IntVec3(x, 0, center.z), Rot4.North);
            }
        }
    }

    private static void PlaceConduit(Map map, ThingDef conduitDef, IntVec3 c)
    {
        if (!c.InBounds(map)) return;
        if (map.thingGrid.ThingAt(c, conduitDef) != null) return;
        Thing cond = ThingMaker.MakeThing(conduitDef);
        cond.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(cond, c, map);
    }

    private static Thing TrySpawnBuilding(Map map, ThingDef def, ThingDef stuff, IntVec3 pos, Rot4 rot)
    {
        if (def == null || !pos.InBounds(map)) return null;
        ThingDef actualStuff = def.MadeFromStuff ? (stuff ?? GenStuff.DefaultStuffFor(def)) : null;
        Thing t = ThingMaker.MakeThing(def, actualStuff);
        t.SetFactionDirect(Faction.OfPlayer);
        return GenSpawn.Spawn(t, pos, map, rot);
    }

    private static void CreateStockpile(Map map, CellRect rect, StoragePriority priority)
    {
        Zone_Stockpile zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
        zone.settings.Priority = priority;
        map.zoneManager.RegisterZone(zone);
        foreach (IntVec3 c in rect)
        {
            if (c.InBounds(map) && c.Walkable(map) && map.zoneManager.ZoneAt(c) == null)
            {
                zone.AddCell(c);
            }
        }
    }

    private static void CreateFarmZone(Map map, CellRect rect, ThingDef plantDef)
    {
        Zone_Growing zone = new Zone_Growing(map.zoneManager);
        zone.SetPlantDefToGrow(plantDef);
        map.zoneManager.RegisterZone(zone);
        int idx = 0;
        foreach (IntVec3 c in rect)
        {
            if (!c.InBounds(map)) continue;
            map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
            if (c.Walkable(map) && map.zoneManager.ZoneAt(c) == null)
            {
                zone.AddCell(c);
                // Plant 65% of cells at varied growth (including 1.0f ready-to-harvest!) and leave 35% empty for sowing!
                if (plantDef != null && idx % 3 != 0)
                {
                    Plant plant = (Plant)ThingMaker.MakeThing(plantDef);
                    plant.Growth = (idx % 5 == 0) ? 1.0f : (0.35f + (idx % 4) * 0.15f);
                    GenSpawn.Spawn(plant, c, map);
                }
                idx++;
            }
        }
    }

    private static IntVec3 FindWalkableCellNear(Map map, CellRect searchArea, CellRect avoidRect)
    {
        for (int tries = 0; tries < 60; tries++)
        {
            IntVec3 c = searchArea.RandomCell;
            if (!c.InBounds(map) || !c.Standable(map)) continue;
            if (!avoidRect.IsEmpty && avoidRect.Contains(c)) continue;
            if (map.zoneManager.ZoneAt(c) != null) continue;
            return c;
        }
        return IntVec3.Invalid;
    }

    public static Map PopulateDlcAndOrbitalMultiMap(Map mainMap)
    {
        Rand.PushState(14600777);
        try
        {
            List<Pawn> mainColonists = mainMap.mapPawns.FreeColonistsSpawned.ToList();
            CellRect mainSearch = CellRect.CenteredOn(mainMap.Center, 60, 60);

            // 1. Royalty: Grant Psylink & Royal Title to 4 colonists
            if (ModsConfig.RoyaltyActive && HediffDefOf.PsychicAmplifier != null)
            {
                Faction empire = Find.FactionManager.OfEmpire;
                RoyalTitleDef yeomen = DefDatabase<RoyalTitleDef>.GetNamedSilentFail("Yeoman") ?? DefDatabase<RoyalTitleDef>.GetNamedSilentFail("Freeholder");
                for (int i = 0; i < Math.Min(4, mainColonists.Count); i++)
                {
                    Pawn p = mainColonists[i];
                    BodyPartRecord brain = p.health.hediffSet.GetBrain();
                    if (brain != null && !p.health.hediffSet.HasHediff(HediffDefOf.PsychicAmplifier))
                    {
                        p.health.AddHediff(HediffDefOf.PsychicAmplifier, brain);
                    }
                    if (empire != null && yeomen != null && p.royalty != null)
                    {
                        p.royalty.SetTitle(empire, yeomen, grantRewards: false, rewardsOnlyForNewestTitle: false, sendLetter: false);
                    }
                }
            }

            // 2. Ideology: Assign active Ideo roles + add 2 Colony Slaves
            Ideo playerIdeo = Faction.OfPlayer.ideos?.PrimaryIdeo;
            if (ModsConfig.IdeologyActive && playerIdeo != null)
            {
                int roleCursor = 5;
                foreach (Precept_Role role in playerIdeo.RolesListForReading)
                {
                    if (role.Active && !role.ChosenPawns().Any() && roleCursor < mainColonists.Count)
                    {
                        for (; roleCursor < mainColonists.Count; roleCursor++)
                        {
                            Pawn cand = mainColonists[roleCursor];
                            if (role.RequirementsMet(cand))
                            {
                                role.Assign(cand, addThoughts: false);
                                roleCursor++;
                                break;
                            }
                        }
                    }
                }

                for (int s = 0; s < 2; s++)
                {
                    Pawn slave = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                        PawnKindDefOf.Colonist, Faction.OfPlayer, PawnGenerationContext.NonPlayer,
                        tile: mainMap.Tile, forceGenerateNewPawn: true, fixedIdeo: playerIdeo, developmentalStages: DevelopmentalStage.Adult));
                    IntVec3 sc = FindWalkableCellNear(mainMap, mainSearch, CellRect.Empty);
                    if (sc.IsValid)
                    {
                        GenSpawn.Spawn(slave, sc, mainMap);
                        slave.guest?.SetGuestStatus(Faction.OfPlayer, GuestStatus.Slave);
                    }
                }
            }

            // 3. Biotech: Add 3 Colony Children, 3 Xenotype colonists, 4 Player Mechanoids & polluted cells
            if (ModsConfig.BiotechActive)
            {
                for (int c = 0; c < 3; c++)
                {
                    Pawn child = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                        PawnKindDefOf.Colonist, Faction.OfPlayer, PawnGenerationContext.PlayerStarter,
                        tile: mainMap.Tile, forceGenerateNewPawn: true, fixedIdeo: playerIdeo, developmentalStages: DevelopmentalStage.Child));
                    IntVec3 cc = FindWalkableCellNear(mainMap, mainSearch, CellRect.Empty);
                    if (cc.IsValid) GenSpawn.Spawn(child, cc, mainMap);
                }

                string[] xenoNames = { "Genie", "Dirtmole", "Hussar" };
                for (int x = 0; x < xenoNames.Length; x++)
                {
                    XenotypeDef xDef = DefDatabase<XenotypeDef>.GetNamedSilentFail(xenoNames[x]);
                    if (xDef == null) continue;
                    Pawn xp = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                        PawnKindDefOf.Colonist, Faction.OfPlayer, PawnGenerationContext.PlayerStarter,
                        tile: mainMap.Tile, forceGenerateNewPawn: true, fixedIdeo: playerIdeo, forcedXenotype: xDef, developmentalStages: DevelopmentalStage.Adult));
                    IntVec3 xc = FindWalkableCellNear(mainMap, mainSearch, CellRect.Empty);
                    if (xc.IsValid) GenSpawn.Spawn(xp, xc, mainMap);
                }

                Pawn mechanitor = mainColonists.Count > 12 ? mainColonists[12] : mainColonists.FirstOrDefault();
                HediffDef mechlinkDef = DefDatabase<HediffDef>.GetNamedSilentFail("Mechlink");
                if (mechanitor != null && mechlinkDef != null)
                {
                    BodyPartRecord brain = mechanitor.health.hediffSet.GetBrain();
                    if (brain != null && !mechanitor.health.hediffSet.HasHediff(mechlinkDef))
                    {
                        mechanitor.health.AddHediff(mechlinkDef, brain);
                    }
                    PawnKindDef lifterKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Mech_Lifter")
                                          ?? DefDatabase<PawnKindDef>.GetNamedSilentFail("Mech_Constructoid");
                    if (lifterKind != null)
                    {
                        for (int m = 0; m < 4; m++)
                        {
                            Pawn mech = PawnGenerator.GeneratePawn(lifterKind, Faction.OfPlayer);
                            IntVec3 mc = FindWalkableCellNear(mainMap, mainSearch, CellRect.Empty);
                            if (mc.IsValid)
                            {
                                GenSpawn.Spawn(mech, mc, mainMap);
                                if (mechanitor.mechanitor != null && mech.GetOverseer() == null)
                                {
                                    mechanitor.relations?.AddDirectRelation(PawnRelationDefOf.Overseer, mech);
                                }
                            }
                        }
                    }
                }

                if (mainMap.pollutionGrid != null)
                {
                    IntVec3 polCorner = new IntVec3(Math.Clamp(mainMap.Center.x + 56, 5, mainMap.Size.x - 6), 0, Math.Clamp(mainMap.Center.z + 56, 5, mainMap.Size.z - 6));
                    for (int dx = -2; dx <= 2; dx++)
                        for (int dz = -2; dz <= 2; dz++)
                            mainMap.pollutionGrid.SetPolluted(polCorner + new IntVec3(dx, 0, dz), isPolluted: true, silent: true);
                }
            }

            // 4. Anomaly: Add 2 Player Ghouls
            if (ModsConfig.AnomalyActive && MutantDefOf.Ghoul != null)
            {
                for (int g = 0; g < 2; g++)
                {
                    Pawn ghoul = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                        PawnKindDefOf.Colonist, Faction.OfPlayer, PawnGenerationContext.NonPlayer,
                        tile: mainMap.Tile, forceGenerateNewPawn: true, developmentalStages: DevelopmentalStage.Adult));
                    MutantUtility.SetPawnAsMutantInstantly(ghoul, MutantDefOf.Ghoul);
                    IntVec3 gc = FindWalkableCellNear(mainMap, mainSearch, CellRect.Empty);
                    if (gc.IsValid) GenSpawn.Spawn(ghoul, gc, mainMap);
                }
            }

            // 5. Odyssey: Place GravEngine on Substructure on Map 0 + Generate 2nd Active SpacePocket Vacuum Map!
            if (ModsConfig.OdysseyActive && ThingDefOf.GravEngine != null)
            {
                IntVec3 gravSpot = new IntVec3(mainMap.Center.x - 54, 0, mainMap.Center.z);
                if (gravSpot.InBounds(mainMap))
                {
                    CellRect gravPad = CellRect.CenteredOn(gravSpot, 9, 9);
                    foreach (IntVec3 c in gravPad)
                    {
                        if (!c.InBounds(mainMap)) continue;
                        foreach (Thing t in mainMap.thingGrid.ThingsListAt(c).ToList())
                        {
                            if (t != null && !t.Destroyed && t.def.destroyable && t is not Pawn) t.Destroy();
                        }
                        if (TerrainDefOf.Substructure != null)
                        {
                            mainMap.terrainGrid.SetFoundation(c, TerrainDefOf.Substructure);
                        }
                    }
                    TrySpawnBuilding(mainMap, ThingDefOf.GravEngine, null, gravSpot, Rot4.North);
                }
            }

            MapGeneratorDef pocketGen = (ModsConfig.OdysseyActive ? MapGeneratorDefOf.SpacePocket : null)
                                     ?? (ModsConfig.AnomalyActive ? MapGeneratorDefOf.Undercave : null)
                                     ?? MapGeneratorDefOf.Encounter;

            Map secondMap = PocketMapUtility.GeneratePocketMap(new IntVec3(110, 1, 110), pocketGen, null, mainMap);
            BuildOrbitalOutpostOnMap(secondMap, playerIdeo);
            mainMap.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            return secondMap;
        }
        finally
        {
            Rand.PopState();
        }
    }

    private static void BuildOrbitalOutpostOnMap(Map spaceMap, Ideo playerIdeo)
    {
        if (spaceMap == null) return;
        IntVec3 center = spaceMap.Center;
        CellRect pad = CellRect.CenteredOn(center, 34, 34);
        CellRect habitat = CellRect.CenteredOn(center, 26, 26);

        TerrainDef platformTerr = Terr("OrbitalPlatform", TerrainDefOf.PavedTile);
        TerrainDef substruct = ModsConfig.OdysseyActive ? TerrainDefOf.Substructure : null;
        ThingDef hullWall = Def("GravshipHull", ThingDefOf.Wall);
        ThingDef doorDef = Def("Autodoor", ThingDefOf.Door);
        ThingDef wallStuff = hullWall.MadeFromStuff ? ThingDefOf.Steel : null;
        ThingDef doorStuff = doorDef.MadeFromStuff ? ThingDefOf.Steel : null;

        foreach (IntVec3 c in pad)
        {
            if (!c.InBounds(spaceMap)) continue;
            spaceMap.fogGrid.Unfog(c);
            foreach (Thing t in spaceMap.thingGrid.ThingsListAt(c).ToList())
            {
                if (t != null && !t.Destroyed && t.def.destroyable) t.Destroy();
            }
            if (substruct != null)
            {
                spaceMap.terrainGrid.SetFoundation(c, substruct);
            }
            else
            {
                spaceMap.terrainGrid.SetTerrain(c, platformTerr);
            }
            spaceMap.areaManager.Home[c] = true;
        }

        // Sealed pressurized habitat shell
        foreach (IntVec3 c in habitat)
        {
            spaceMap.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
        }
        IntVec3 airlock = new IntVec3(habitat.CenterCell.x, 0, habitat.minZ);
        foreach (IntVec3 edge in habitat.EdgeCells)
        {
            if (edge == airlock)
                TrySpawnBuilding(spaceMap, doorDef, doorStuff, edge, Rot4.North);
            else
                TrySpawnBuilding(spaceMap, hullWall, wallStuff, edge, Rot4.North);
        }

        // Power, oxygen/life support, heaters, beds & research benches inside orbital habitat
        ThingDef chemGen = Def("ChemfuelPoweredGenerator", Def("WoodFiredGenerator"));
        if (chemGen != null)
        {
            Thing g = TrySpawnBuilding(spaceMap, chemGen, null, center + new IntVec3(-8, 0, -8), Rot4.North);
            CompRefuelable rf = g?.TryGetComp<CompRefuelable>();
            rf?.Refuel(rf.Props.fuelCapacity);
        }
        ThingDef oxyPump = Def("OxygenPump", Def("LifeSupportUnit"));
        if (oxyPump != null)
        {
            TrySpawnBuilding(spaceMap, oxyPump, oxyPump.MadeFromStuff ? ThingDefOf.Steel : null, center + new IntVec3(-5, 0, -8), Rot4.North);
        }
        ThingDef heater = Def("Heater");
        if (heater != null)
        {
            TrySpawnBuilding(spaceMap, heater, null, center + new IntVec3(-3, 0, -8), Rot4.North);
        }

        ThingDef bedDef = Def("Bed", ThingDefOf.SleepingSpot);
        for (int i = 0; i < 14; i++)
        {
            IntVec3 bp = new IntVec3(habitat.minX + 3 + (i % 7) * 3, 0, habitat.maxZ - 4 - (i / 7) * 4);
            TrySpawnBuilding(spaceMap, bedDef, ThingDefOf.Steel, bp, Rot4.South);
        }
        SpawnWorkbenchesWithBills(spaceMap, new IntVec3(habitat.minX + 3, 0, center.z), "SimpleResearchBench", null, ThingDefOf.Steel, null, 3);
        CreateStockpile(spaceMap, new CellRect(center.x + 2, center.z - 8, 8, 6), StoragePriority.Preferred);

        for (int s = 0; s < 12; s++)
        {
            Thing meals = ThingMaker.MakeThing(ThingDefOf.MealSurvivalPack ?? ThingDefOf.MealSimple);
            meals.stackCount = meals.def.stackLimit;
            GenPlace.TryPlaceThing(meals, center + new IntVec3(4 + (s % 4), 0, -6 + (s / 4)), spaceMap, ThingPlaceMode.Near);
        }

        // Spawn 14 Vacsuited Orbital Colonists + 4 Vacuum-Immune Mechanoids on Map 1
        ThingDef vacsuitDef = ModsConfig.OdysseyActive ? ThingDefOf.Apparel_Vacsuit : null;
        ThingDef vacHelmetDef = ModsConfig.OdysseyActive ? ThingDefOf.Apparel_VacsuitHelmet : null;

        for (int i = 0; i < 14; i++)
        {
            Pawn orbPawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                PawnKindDefOf.Colonist, Faction.OfPlayer, PawnGenerationContext.PlayerStarter,
                tile: spaceMap.Tile, forceGenerateNewPawn: true, fixedIdeo: playerIdeo, developmentalStages: DevelopmentalStage.Adult));
            IntVec3 sc = center + new IntVec3(-6 + (i % 6) * 2, 0, -2 + (i / 6) * 2);
            GenSpawn.Spawn(orbPawn, sc, spaceMap);

            if (orbPawn.apparel != null)
            {
                if (vacsuitDef != null)
                {
                    Apparel suit = (Apparel)ThingMaker.MakeThing(vacsuitDef, vacsuitDef.MadeFromStuff ? GenStuff.DefaultStuffFor(vacsuitDef) : null);
                    orbPawn.apparel.Wear(suit, dropReplacedApparel: false);
                }
                if (vacHelmetDef != null)
                {
                    Apparel helm = (Apparel)ThingMaker.MakeThing(vacHelmetDef, vacHelmetDef.MadeFromStuff ? GenStuff.DefaultStuffFor(vacHelmetDef) : null);
                    orbPawn.apparel.Wear(helm, dropReplacedApparel: false);
                }
            }
            orbPawn.workSettings?.EnableAndInitialize();
        }

        if (ModsConfig.BiotechActive)
        {
            PawnKindDef mechKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Mech_Constructoid")
                                ?? DefDatabase<PawnKindDef>.GetNamedSilentFail("Mech_Lifter");
            if (mechKind != null)
            {
                for (int m = 0; m < 4; m++)
                {
                    Pawn mech = PawnGenerator.GeneratePawn(mechKind, Faction.OfPlayer);
                    IntVec3 mc = new IntVec3(pad.minX + 2 + m * 2, 0, pad.minZ + 2);
                    if (mc.InBounds(spaceMap) && mc.Standable(spaceMap))
                    {
                        GenSpawn.Spawn(mech, mc, spaceMap);
                    }
                }
            }
        }

        spaceMap.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        spaceMap.powerNetManager.UpdatePowerNetsAndConnections_First();
        Log.Message($"[RimTurbo Bench] Built Orbital/MultiMap Outpost on Map #{spaceMap.Index} (Biome={spaceMap.Biome?.defName ?? "null"}, InVacuum={spaceMap.Biome?.inVacuum == true}, Pawns={spaceMap.mapPawns.AllPawnsSpawnedCount})");
    }

    public struct ExpeditionOrdersSummary
    {
        public IntVec3 LandingCenter;
        public int UnforbiddenItems;
        public int StockpileZones;
        public int StockpileCells;
        public int GrowZones;
        public int GrowZoneCells;
        public int TreesDesignated;
        public int RocksDesignated;
        public int ChunksDesignated;
        public int BlueprintsPlaced;
    }

    /// <summary>
    /// Places realistic Day-1 player expedition orders (Allow All, contiguous Stockpile &amp; Growing zones,
    /// CutPlant / Mine / Deconstruct designations, and valid wood/steel Camp Blueprints) on a freshly
    /// generated RimTurbo_Colony100 map WITHOUT spawning any synthetic pawns, items, or terrain edits.
    /// </summary>
    public static ExpeditionOrdersSummary SetupRealScenarioDay1ExpeditionOrders(Map map)
    {
        ExpeditionOrdersSummary summary = default;
        if (map == null) return summary;

        List<Pawn> colonists = map.mapPawns.FreeColonistsSpawned;
        IntVec3 center = map.Center;
        if (colonists.Count > 0)
        {
            long sx = 0, sz = 0;
            foreach (Pawn p in colonists)
            {
                sx += p.Position.x;
                sz += p.Position.z;
            }
            IntVec3 centroid = new IntVec3((int)(sx / colonists.Count), 0, (int)(sz / colonists.Count));
            if (centroid.InBounds(map)) center = centroid;
        }
        summary.LandingCenter = center;

        // 1. "Allow All" on map items (600 survival meals, scattered 900+750 steel, 750 wood, silver, medicine, components, weapons)
        foreach (Thing t in map.listerThings.AllThings)
        {
            if (t != null && t.Spawned && t.def.category == ThingCategory.Item && !map.fogGrid.IsFogged(t.Position))
            {
                if (t.IsForbidden(Faction.OfPlayer))
                {
                    t.SetForbidden(value: false, warnOnFail: false);
                    summary.UnforbiddenItems++;
                }
            }
        }

        // 2. Define Home Area around landing camp
        foreach (IntVec3 c in CellRect.CenteredOn(center, 76, 76))
        {
            if (c.InBounds(map) && !map.fogGrid.IsFogged(c) && c.Walkable(map))
            {
                map.areaManager.Home[c] = true;
            }
        }

        // Set an initial research project so SimpleResearchBench works as soon as colonists finish building it
        if (Find.ResearchManager?.GetProject() == null)
        {
            ResearchProjectDef firstProj = DefDatabase<ResearchProjectDef>.AllDefsListForReading
                .FirstOrDefault(r => r.CanStartNow && r.knowledgeCategory == null);
            if (firstProj != null)
            {
                Find.ResearchManager.SetCurrentProject(firstProj);
            }
        }

        Pawn refPawn = colonists.FirstOrDefault();

        bool IsReachableStandableClear(IntVec3 c, bool requireUnroofed, float minFertility)
        {
            if (!c.InBounds(map) || map.fogGrid.IsFogged(c) || !c.Standable(map)) return false;
            if (map.zoneManager.ZoneAt(c) != null) return false;
            if (c.GetEdifice(map) != null) return false;
            TerrainDef td = c.GetTerrain(map);
            if (td == null || td.IsWater || td.passability == Traversability.Impassable) return false;
            if (requireUnroofed && map.roofGrid.RoofAt(c) != null) return false;
            if (minFertility > 0f && map.fertilityGrid.FertilityAt(c) < minFertility) return false;
            foreach (Thing th in c.GetThingList(map))
            {
                if (th is Blueprint || th is Frame || (th.def.category == ThingCategory.Building)) return false;
            }
            if (refPawn != null && !map.reachability.CanReach(refPawn.Position, c, PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors)))
            {
                return false;
            }
            return true;
        }

        List<IntVec3> CollectContiguousPatch(IntVec3 searchOrigin, int searchRadius, int targetCells, bool requireUnroofed, float minFertility)
        {
            IntVec3 bestSeed = IntVec3.Invalid;
            int bestDistSq = int.MaxValue;
            CellRect searchRect = CellRect.CenteredOn(searchOrigin, searchRadius * 2, searchRadius * 2).ClipInsideMap(map);
            foreach (IntVec3 cand in searchRect)
            {
                if (!IsReachableStandableClear(cand, requireUnroofed, minFertility)) continue;
                int dSq = (cand - searchOrigin).LengthHorizontalSquared;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestSeed = cand;
                    if (dSq <= 4) break;
                }
            }
            var patch = new List<IntVec3>(targetCells);
            if (!bestSeed.IsValid) return patch;

            var visited = new HashSet<IntVec3> { bestSeed };
            var queue = new Queue<IntVec3>();
            queue.Enqueue(bestSeed);
            IntVec3[] dirs = GenAdj.CardinalDirections;
            while (queue.Count > 0 && patch.Count < targetCells)
            {
                IntVec3 cur = queue.Dequeue();
                patch.Add(cur);
                for (int i = 0; i < 4; i++)
                {
                    IntVec3 nxt = cur + dirs[i];
                    if (visited.Add(nxt) && IsReachableStandableClear(nxt, requireUnroofed, minFertility))
                    {
                        queue.Enqueue(nxt);
                    }
                }
            }
            return patch;
        }

        // 3. Create 3 contiguous Stockpile Zones near landing center
        IntVec3[] stockOffsets = { new(-12, 0, 10), new(12, 0, 10), new(0, 0, 18) };
        StoragePriority[] stockPrios = { StoragePriority.Preferred, StoragePriority.Normal, StoragePriority.Normal };
        for (int s = 0; s < stockOffsets.Length; s++)
        {
            List<IntVec3> cells = CollectContiguousPatch(center + stockOffsets[s], 22, 64, requireUnroofed: false, minFertility: 0f);
            if (cells.Count >= 16)
            {
                Zone_Stockpile zp = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                zp.settings.Priority = stockPrios[s];
                map.zoneManager.RegisterZone(zp);
                foreach (IntVec3 c in cells) zp.AddCell(c);
                summary.StockpileZones++;
                summary.StockpileCells += zp.cells.Count;
            }
        }

        // 4. Create 3 contiguous Growing Zones on real natural fertile soil
        ThingDef[] crops =
        {
            Def("Plant_Rice", ThingDefOf.Plant_Potato),
            ThingDefOf.Plant_Potato,
            Def("Plant_Cotton", ThingDefOf.Plant_Potato)
        };
        IntVec3[] farmOffsets = { new(-18, 0, -14), new(0, 0, -18), new(18, 0, -14) };
        for (int f = 0; f < farmOffsets.Length; f++)
        {
            if (crops[f] == null) continue;
            // Require fertility >= 0.7f for potatoes, >= 1.0f for rice/cotton
            float reqFert = crops[f] == ThingDefOf.Plant_Potato ? 0.7f : 1.0f;
            List<IntVec3> cells = CollectContiguousPatch(center + farmOffsets[f], 36, 60, requireUnroofed: true, minFertility: reqFert);
            if (cells.Count >= 16)
            {
                Zone_Growing zg = new Zone_Growing(map.zoneManager);
                zg.SetPlantDefToGrow(crops[f]);
                map.zoneManager.RegisterZone(zg);
                foreach (IntVec3 c in cells) zg.AddCell(c);
                summary.GrowZones++;
                summary.GrowZoneCells += zg.cells.Count;
            }
        }

        // 5. Designate nearby mature trees for wood chopping (CutPlant)
        var candidateTrees = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant)
            .OfType<Plant>()
            .Where(pl => pl.Spawned && !map.fogGrid.IsFogged(pl.Position) &&
                         pl.def.plant != null && pl.def.plant.IsTree && pl.HarvestableNow &&
                         map.designationManager.DesignationOn(pl, DesignationDefOf.CutPlant) == null &&
                         (refPawn == null || map.reachability.CanReach(refPawn.Position, pl, PathEndMode.Touch, TraverseParms.For(TraverseMode.PassDoors))))
            .OrderBy(pl => (pl.Position - center).LengthHorizontalSquared)
            .Take(80)
            .ToList();
        foreach (Plant tree in candidateTrees)
        {
            map.designationManager.AddDesignation(new Designation(tree, DesignationDefOf.CutPlant));
            summary.TreesDesignated++;
        }

        // 6. Designate exposed natural rock faces for mining (Mine)
        CellRect mineScan = CellRect.CenteredOn(center, 110, 110).ClipInsideMap(map);
        foreach (IntVec3 rc in mineScan)
        {
            if (summary.RocksDesignated >= 48) break;
            if (map.fogGrid.IsFogged(rc)) continue;
            Building ed = rc.GetEdifice(map);
            if (ed == null || !ed.def.mineable) continue;
            if (map.designationManager.DesignationAt(rc, DesignationDefOf.Mine) != null) continue;
            // Only designate exposed cliff cells adjacent to a standable reachable cell
            bool exposed = false;
            for (int d = 0; d < 4; d++)
            {
                IntVec3 adj = rc + GenAdj.CardinalDirections[d];
                if (adj.InBounds(map) && !map.fogGrid.IsFogged(adj) && adj.Standable(map) &&
                    (refPawn == null || map.reachability.CanReach(refPawn.Position, adj, PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors))))
                {
                    exposed = true;
                    break;
                }
            }
            if (exposed)
            {
                map.designationManager.AddDesignation(new Designation(rc, DesignationDefOf.Mine));
                summary.RocksDesignated++;
            }
        }

        // 7. Designate ShipChunks for Deconstruct
        ThingDef shipChunkDef = Def("ShipChunk");
        if (shipChunkDef != null)
        {
            foreach (Thing sc in map.listerThings.ThingsOfDef(shipChunkDef).ToList())
            {
                if (sc != null && sc.Spawned && !map.fogGrid.IsFogged(sc.Position) &&
                    sc.def.Claimable && sc.Faction != Faction.OfPlayer)
                {
                    sc.SetFaction(Faction.OfPlayer);
                }
                if (sc != null && sc.Spawned && !map.fogGrid.IsFogged(sc.Position) &&
                    map.designationManager.DesignationOn(sc, DesignationDefOf.Deconstruct) == null &&
                    (refPawn == null || map.reachability.CanReach(refPawn.Position, sc, PathEndMode.Touch, TraverseParms.For(TraverseMode.PassDoors))))
                {
                    map.designationManager.AddDesignation(new Designation(sc, DesignationDefOf.Deconstruct));
                    summary.ChunksDesignated++;
                }
            }
        }

        // 8. Place real construction blueprints near camp center (using scenario's real 750 WoodLog & 1650 Steel!)
        bool TryPlaceCampBlueprint(ThingDef def, ThingDef stuff, IntVec3 desiredPos, Rot4 rot, int searchRadius = 14)
        {
            if (def == null) return false;
            ThingDef actualStuff = def.MadeFromStuff ? (stuff ?? ThingDefOf.WoodLog) : null;
            for (int r = 0; r <= searchRadius; r += 2)
            {
                CellRect ring = CellRect.CenteredOn(desiredPos, r * 2 + 1, r * 2 + 1).ClipInsideMap(map);
                foreach (IntVec3 c in ring)
                {
                    if (map.fogGrid.IsFogged(c) || map.zoneManager.ZoneAt(c) != null) continue;
                    if (!GenConstruct.CanPlaceBlueprintAt(def, c, rot, map, godMode: false, null, null, actualStuff).Accepted) continue;
                    if (refPawn != null && !map.reachability.CanReach(refPawn.Position, c, PathEndMode.Touch, TraverseParms.For(TraverseMode.PassDoors))) continue;
                    GenConstruct.PlaceBlueprintForBuild(def, c, map, rot, Faction.OfPlayer, actualStuff);
                    summary.BlueprintsPlaced++;
                    return true;
                }
            }
            return false;
        }

        ThingDef wood = ThingDefOf.WoodLog;
        ThingDef steel = ThingDefOf.Steel;
        ThingDef sleepSpot = ThingDefOf.SleepingSpot;
        ThingDef bedDef = Def("Bed");
        ThingDef tableDef = Def("Table2x2c");
        ThingDef stoolDef = Def("Stool");
        ThingDef pinDef = Def("HorseshoesPin");
        ThingDef stoveDef = Def("FueledStove");
        ThingDef butcherDef = Def("TableButcher");
        ThingDef stonecutDef = Def("TableStonecutter");
        ThingDef researchDef = Def("SimpleResearchBench");
        ThingDef torchDef = ThingDefOf.TorchLamp;

        // Camp production & dining blueprints
        TryPlaceCampBlueprint(stoveDef, steel, center + new IntVec3(-6, 0, 2), Rot4.South);
        TryPlaceCampBlueprint(stoveDef, steel, center + new IntVec3(-2, 0, 2), Rot4.South);
        TryPlaceCampBlueprint(butcherDef, wood, center + new IntVec3(3, 0, 2), Rot4.South);
        TryPlaceCampBlueprint(stonecutDef, wood, center + new IntVec3(8, 0, 2), Rot4.South);
        TryPlaceCampBlueprint(researchDef, wood, center + new IntVec3(-6, 0, -4), Rot4.South);
        TryPlaceCampBlueprint(researchDef, wood, center + new IntVec3(0, 0, -4), Rot4.South);
        TryPlaceCampBlueprint(pinDef, wood, center + new IntVec3(10, 0, -4), Rot4.North);
        TryPlaceCampBlueprint(pinDef, wood, center + new IntVec3(14, 0, -4), Rot4.North);

        for (int t = 0; t < 3; t++)
        {
            IntVec3 tp = center + new IntVec3(-10 + t * 8, 0, 6);
            if (TryPlaceCampBlueprint(tableDef, wood, tp, Rot4.North, 10))
            {
                TryPlaceCampBlueprint(stoolDef, wood, tp + new IntVec3(-1, 0, 0), Rot4.East, 4);
                TryPlaceCampBlueprint(stoolDef, wood, tp + new IntVec3(2, 0, 0), Rot4.West, 4);
            }
        }

        for (int l = 0; l < 4; l++)
        {
            TryPlaceCampBlueprint(torchDef, null, center + new IntVec3(-9 + l * 6, 0, 0), Rot4.North, 8);
        }

        // 18 wooden Bed blueprints + 36 instant zero-cost SleepingSpot blueprints so builders stay busy without starving wood supply
        for (int b = 0; b < 18; b++)
        {
            IntVec3 bp = center + new IntVec3(-24 + (b % 6) * 3, 0, -2 + (b / 6) * 4);
            TryPlaceCampBlueprint(bedDef, wood, bp, Rot4.North, 12);
        }
        for (int sp = 0; sp < 36; sp++)
        {
            IntVec3 spp = center + new IntVec3(18 + (sp % 6) * 2, 0, -6 + (sp / 6) * 3);
            TryPlaceCampBlueprint(sleepSpot, null, spp, Rot4.North, 12);
        }

        // Small wooden supply cabin wall/door blueprints (11x9 = ~38 wood walls + 2 doors = ~230 wood)
        CellRect cabin = new CellRect(center.x - 26, center.z + 10, 11, 9);
        if (cabin.InBounds(map))
        {
            IntVec3 door1 = new IntVec3(cabin.CenterCell.x, 0, cabin.minZ);
            IntVec3 door2 = new IntVec3(cabin.maxX, 0, cabin.CenterCell.z);
            foreach (IntVec3 ec in cabin.EdgeCells)
            {
                if (map.fogGrid.IsFogged(ec) || map.zoneManager.ZoneAt(ec) != null) continue;
                ThingDef bDef = (ec == door1 || ec == door2) ? ThingDefOf.Door : ThingDefOf.Wall;
                ThingDef bStuff = (ec == door1 || ec == door2) ? wood : steel;
                if (GenConstruct.CanPlaceBlueprintAt(bDef, ec, Rot4.North, map, godMode: false, null, null, bStuff).Accepted)
                {
                    GenConstruct.PlaceBlueprintForBuild(bDef, ec, map, Rot4.North, Faction.OfPlayer, bStuff);
                    summary.BlueprintsPlaced++;
                }
            }
        }

        Log.Message($"[RimTurbo Bench] Applied Day-1 Expedition Orders at {center}: Unforbid={summary.UnforbiddenItems}, Stockpiles={summary.StockpileZones} ({summary.StockpileCells}c), Farms={summary.GrowZones} ({summary.GrowZoneCells}c), CutTrees={summary.TreesDesignated}, MineRocks={summary.RocksDesignated}, Chunks={summary.ChunksDesignated}, Blueprints={summary.BlueprintsPlaced}");
        return summary;
    }
}
