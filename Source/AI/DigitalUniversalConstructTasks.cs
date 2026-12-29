using System;
using System.Collections.Generic;
using System.Reflection;
using DigitalStorage.Components;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace DigitalStorage.AI
{
    /// <summary>
    /// 仅用于调用 RimWorld 原版抽象基类（<see cref="WorkGiver_ConstructAffectFloor"/> /
    /// <see cref="JobDriver_AffectFloor"/> / <see cref="WorkGiver_RemoveBuilding"/> /
    /// <see cref="JobDriver_RemoveBuilding"/> / <see cref="JobDriver_AffectRoof"/>）的
    /// protected 多态成员，自动兼容原版及任意第三方派生类。
    /// </summary>
    internal static class VanillaConstructReflect
    {
        public static readonly PropertyInfo P_WorkGiver_AffectFloor_DesDef =
            AccessTools.Property(typeof(WorkGiver_ConstructAffectFloor), "DesDef");
        public static readonly PropertyInfo P_AffectFloor_BaseWorkAmount =
            AccessTools.Property(typeof(JobDriver_AffectFloor), "BaseWorkAmount");
        public static readonly PropertyInfo P_AffectFloor_DesDef =
            AccessTools.Property(typeof(JobDriver_AffectFloor), "DesDef");
        public static readonly FieldInfo F_AffectFloor_clearSnow =
            AccessTools.Field(typeof(JobDriver_AffectFloor), "clearSnow");
        public static readonly MethodInfo M_AffectFloor_DoEffect =
            AccessTools.Method(typeof(JobDriver_AffectFloor), "DoEffect", new[] { typeof(IntVec3) });

        public static readonly PropertyInfo P_WorkGiver_RemoveBuilding_Designation =
            AccessTools.Property(typeof(WorkGiver_RemoveBuilding), "Designation");
        public static readonly PropertyInfo P_RemoveBuilding_Designation =
            AccessTools.Property(typeof(JobDriver_RemoveBuilding), "Designation");
        public static readonly PropertyInfo P_RemoveBuilding_TotalNeededWork =
            AccessTools.Property(typeof(JobDriver_RemoveBuilding), "TotalNeededWork");
        public static readonly MethodInfo M_RemoveBuilding_FinishedRemoving =
            AccessTools.Method(typeof(JobDriver_RemoveBuilding), "FinishedRemoving", Type.EmptyTypes);

        public static readonly MethodInfo M_AffectRoof_DoEffect =
            AccessTools.Method(typeof(JobDriver_AffectRoof), "DoEffect", Type.EmptyTypes);
        public static readonly MethodInfo M_AffectRoof_DoWorkFailOn =
            AccessTools.Method(typeof(JobDriver_AffectRoof), "DoWorkFailOn", Type.EmptyTypes);
    }

    // ============================================================================
    // Family A: Polymorphic AffectFloor Adapter & Task
    // 自动覆盖 RemoveFloor、RemoveFoundation（逆重飞船基架/桥）、SmoothFloor 及任意模组派生类
    // ============================================================================
    public sealed class DigitalTaskAdapter_AffectFloor : DigitalTaskAdapter_CellOnly
    {
        private static readonly string[] Homes = { "Construction" };

        public override Type WorkGiverClass
        {
            get { return typeof(WorkGiver_ConstructAffectFloor); }
        }

        public override string[] HomeWorkTypes
        {
            get { return Homes; }
        }

        public override DigitalTask MakeCellTask(IntVec3 cell, Map map, Pawn pawn, WorkGiver_Scanner scanner, CompDigitalWorker comp)
        {
            if (map == null || pawn == null || !(scanner is WorkGiver_ConstructAffectFloor))
            {
                return null;
            }
            if (!cell.InBounds(map) || (map.fogGrid != null && map.fogGrid.IsFogged(cell)))
            {
                return null;
            }
            DesignationDef desDef = VanillaConstructReflect.P_WorkGiver_AffectFloor_DesDef != null
                ? VanillaConstructReflect.P_WorkGiver_AffectFloor_DesDef.GetValue(scanner, null) as DesignationDef
                : null;
            if (desDef == null || map.designationManager.DesignationAt(cell, desDef) == null)
            {
                return null;
            }
            if (!TerrainActionReady(map, cell, desDef))
            {
                return null;
            }

            Job job;
            try
            {
                job = scanner.JobOnCell(pawn, cell, false);
            }
            catch
            {
                return null;
            }
            if (job == null || job.def == null)
            {
                return null;
            }
            JobDriver_AffectFloor driver = job.MakeDriver(pawn) as JobDriver_AffectFloor;
            if (driver == null)
            {
                return null;
            }

            int baseWork = 200;
            if (VanillaConstructReflect.P_AffectFloor_BaseWorkAmount != null)
            {
                baseWork = Math.Max(1, (int)VanillaConstructReflect.P_AffectFloor_BaseWorkAmount.GetValue(driver, null));
            }
            bool clearSnow = VanillaConstructReflect.F_AffectFloor_clearSnow != null
                && (bool)VanillaConstructReflect.F_AffectFloor_clearSnow.GetValue(driver);
            DesignationDef driverDes = VanillaConstructReflect.P_AffectFloor_DesDef != null
                ? (VanillaConstructReflect.P_AffectFloor_DesDef.GetValue(driver, null) as DesignationDef ?? desDef)
                : desDef;

            return new DigitalTask_AffectFloor(comp, cell, job, driver, driverDes, baseWork, clearSnow, scanner.def.label ?? desDef.defName);
        }

        internal static bool TerrainActionReady(Map map, IntVec3 cell, DesignationDef desDef)
        {
            if (desDef == DesignationDefOf.RemoveFoundation)
            {
                return map.terrainGrid.CanRemoveFoundationAt(cell);
            }
            if (desDef == DesignationDefOf.RemoveFloor)
            {
                return map.terrainGrid.CanRemoveTopLayerAt(cell);
            }
            if (desDef == DesignationDefOf.SmoothFloor)
            {
                TerrainDef t = cell.GetTerrain(map);
                return t != null && t.smoothedTerrain != null;
            }
            return true;
        }
    }

    public sealed class DigitalTask_AffectFloor : DigitalTask
    {
        private readonly IntVec3 cell;
        private readonly Job job;
        private readonly JobDriver_AffectFloor driver;
        private readonly DesignationDef desDef;
        private readonly float totalWork;
        private readonly bool clearSnow;
        private readonly string label;
        private float workLeft;
        private bool completed;

        public DigitalTask_AffectFloor(
            CompDigitalWorker comp,
            IntVec3 cell,
            Job job,
            JobDriver_AffectFloor driver,
            DesignationDef desDef,
            float totalWork,
            bool clearSnow,
            string label)
        {
            this.comp = comp;
            this.cell = cell;
            this.job = job;
            this.driver = driver;
            this.desDef = desDef;
            this.totalWork = Math.Max(1f, totalWork);
            this.workLeft = this.totalWork;
            this.clearSnow = clearSnow;
            this.label = label;
        }

        public override string Label { get { return label; } }
        public override IntVec3 TargetCell { get { return cell; } }
        public override bool Finished { get { return Abort || completed; } }
        public override float Progress01 { get { return Mathf.Clamp01(1f - workLeft / totalWork); } }

        public override void Claim(Map map, CompDigitalWorker me)
        {
            DigitalWorkerClaims.TryClaimCell(map, cell, me);
        }

        public override void Release(Map map, CompDigitalWorker me)
        {
            DigitalWorkerClaims.ReleaseCell(map, cell, me);
        }

        public override bool StillValid(Pawn pawn, Map map)
        {
            if (Abort || completed || map == null || !cell.InBounds(map))
            {
                return false;
            }
            if (map.designationManager.DesignationAt(cell, desDef) == null)
            {
                return false;
            }
            return DigitalTaskAdapter_AffectFloor.TerrainActionReady(map, cell, desDef);
        }

        public override void Work(Pawn pawn, Map map, float speedMult)
        {
            if (Abort || completed || map == null)
            {
                return;
            }
            if (clearSnow)
            {
                if (map.snowGrid != null) map.snowGrid.SetDepth(cell, 0f);
                if (map.sandGrid != null) map.sandGrid.SetDepth(cell, 0f);
            }
            if (workLeft > 0f)
            {
                workLeft -= Math.Max(0.01f, speedMult) * 1.7f;
                StrikeCount++;
                if (workLeft > 0f)
                {
                    return;
                }
            }
            if (!DigitalWorkBudget.AllowCompletion())
            {
                return;
            }
            if (map.designationManager.DesignationAt(cell, desDef) == null)
            {
                Abort = true;
                return;
            }
            driver.pawn = pawn;
            driver.job = job;
            if (VanillaConstructReflect.M_AffectFloor_DoEffect != null)
            {
                VanillaConstructReflect.M_AffectFloor_DoEffect.Invoke(driver, new object[] { cell });
            }
            Designation des = map.designationManager.DesignationAt(cell, desDef);
            if (des != null)
            {
                des.Delete();
            }
            completed = true;
        }
    }

    // ============================================================================
    // Family B: Polymorphic RemoveBuilding Adapter & Task
    // 注册在 DigitalTaskAdapter_Deconstruct 之后：拆除走原生适配器，
    // Uninstall、FillIn 及任意模组 WorkGiver_RemoveBuilding 派生类走多态执行。
    // ============================================================================
    public sealed class DigitalTaskAdapter_RemoveBuildingGeneric : DigitalTaskAdapter
    {
        private static readonly string[] Homes = { "Construction" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_RemoveBuilding); } }
        public override string[] HomeWorkTypes { get { return Homes; } }
        public override bool TrustWorkGiver { get { return false; } }

        public override bool CanTarget(Pawn pawn, Thing t)
        {
            return t != null && !t.Destroyed && t.Spawned && t.GetInnerIfMinified() is Building;
        }

        private static List<WorkGiver_RemoveBuilding> cachedNonDeconstructGivers;

        private static List<WorkGiver_RemoveBuilding> GetNonDeconstructGivers()
        {
            if (cachedNonDeconstructGivers != null)
            {
                return cachedNonDeconstructGivers;
            }
            List<WorkGiver_RemoveBuilding> list = new List<WorkGiver_RemoveBuilding>();
            List<WorkGiverDef> defs = DefDatabase<WorkGiverDef>.AllDefsListForReading;
            for (int i = 0; i < defs.Count; i++)
            {
                WorkGiverDef wgDef = defs[i];
                if (wgDef != null && wgDef.giverClass != null
                    && wgDef.giverClass != typeof(WorkGiver_Deconstruct)
                    && typeof(WorkGiver_RemoveBuilding).IsAssignableFrom(wgDef.giverClass))
                {
                    WorkGiver_RemoveBuilding scanner = wgDef.Worker as WorkGiver_RemoveBuilding;
                    if (scanner != null)
                    {
                        list.Add(scanner);
                    }
                }
            }
            cachedNonDeconstructGivers = list;
            return cachedNonDeconstructGivers;
        }

        public override DigitalTask MakeTask(Thing t, CompDigitalWorker comp)
        {
            Map map = t != null ? t.Map : null;
            if (t == null || map == null)
            {
                return null;
            }
            Pawn pawn = comp != null ? comp.Worker : null;
            if (pawn == null)
            {
                return null;
            }
            List<WorkGiver_RemoveBuilding> givers = GetNonDeconstructGivers();
            for (int i = 0; i < givers.Count; i++)
            {
                WorkGiver_RemoveBuilding scanner = givers[i];
                DesignationDef des = VanillaConstructReflect.P_WorkGiver_RemoveBuilding_Designation != null
                    ? VanillaConstructReflect.P_WorkGiver_RemoveBuilding_Designation.GetValue(scanner, null) as DesignationDef
                    : null;
                if (des == null || map.designationManager.DesignationOn(t, des) == null)
                {
                    continue;
                }
                Job job;
                try
                {
                    job = scanner.JobOnThing(pawn, t, false);
                }
                catch
                {
                    continue;
                }
                if (job == null || job.def == null)
                {
                    continue;
                }
                JobDriver_RemoveBuilding driver = job.MakeDriver(pawn) as JobDriver_RemoveBuilding;
                if (driver == null)
                {
                    continue;
                }
                driver.pawn = pawn;
                driver.job = job;
                float needed = 90f;
                try
                {
                    if (VanillaConstructReflect.P_RemoveBuilding_TotalNeededWork != null)
                    {
                        needed = Mathf.Clamp((float)VanillaConstructReflect.P_RemoveBuilding_TotalNeededWork.GetValue(driver, null), 10f, 3000f);
                    }
                }
                catch
                {
                    needed = 90f;
                }
                return new DigitalTask_RemoveBuildingGeneric(comp, t, job, driver, des, needed, scanner.def.label ?? des.defName);
            }
            return null;
        }
    }

    public sealed class DigitalTask_RemoveBuildingGeneric : DigitalTask
    {
        private readonly Job job;
        private readonly JobDriver_RemoveBuilding driver;
        private readonly DesignationDef desDef;
        private readonly float totalWork;
        private readonly string label;
        private float workLeft;
        private bool completed;

        public DigitalTask_RemoveBuildingGeneric(
            CompDigitalWorker comp,
            Thing target,
            Job job,
            JobDriver_RemoveBuilding driver,
            DesignationDef desDef,
            float totalWork,
            string label)
        {
            this.comp = comp;
            this.target = target;
            this.job = job;
            this.driver = driver;
            this.desDef = desDef;
            this.totalWork = Math.Max(1f, totalWork);
            this.workLeft = this.totalWork;
            this.label = label;
        }

        public override string Label { get { return label; } }
        public override bool Finished { get { return Abort || completed || target == null || target.Destroyed || !target.Spawned; } }
        public override float Progress01 { get { return Mathf.Clamp01(1f - workLeft / totalWork); } }

        public override bool StillValid(Pawn pawn, Map map)
        {
            if (Abort || completed || target == null || target.Destroyed || !target.Spawned || map == null)
            {
                return false;
            }
            if (desDef != null && map.designationManager.DesignationOn(target, desDef) == null)
            {
                return false;
            }
            Building b = target.GetInnerIfMinified() as Building;
            if (b == null || b.Destroyed)
            {
                return false;
            }
            CompExplosive exp = b.TryGetComp<CompExplosive>();
            return exp == null || !exp.wickStarted;
        }

        public override void Work(Pawn pawn, Map map, float speedMult)
        {
            if (Abort || completed || target == null || target.Destroyed || map == null)
            {
                return;
            }
            if (workLeft > 0f)
            {
                workLeft -= Math.Max(0.01f, speedMult) * 1.7f;
                StrikeCount++;
                if (workLeft > 0f)
                {
                    return;
                }
            }
            if (!DigitalWorkBudget.AllowCompletion())
            {
                return;
            }
            Thing t = target;
            Building b = t.GetInnerIfMinified() as Building;
            if (b == null || b.Destroyed)
            {
                Abort = true;
                return;
            }
            if (t.Faction != null)
            {
                t.Faction.Notify_BuildingRemoved(b, pawn);
            }
            ForeignJobRelease.BeforeVanishing(t, pawn);
            driver.pawn = pawn;
            driver.job = job;
            if (VanillaConstructReflect.M_RemoveBuilding_FinishedRemoving != null)
            {
                VanillaConstructReflect.M_RemoveBuilding_FinishedRemoving.Invoke(driver, null);
            }
            map.designationManager.RemoveAllDesignationsOn(t);
            completed = true;
        }
    }

    // ============================================================================
    // Family C: Polymorphic AffectRoof Adapters & Task (BuildRoof + RemoveRoof)
    // ============================================================================
    public sealed class DigitalTaskAdapter_BuildRoof : DigitalTaskAdapter_CellOnly
    {
        private static readonly string[] Homes = { "Construction" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_BuildRoof); } }
        public override string[] HomeWorkTypes { get { return Homes; } }

        public override IEnumerable<IntVec3> CandidateCells(Map map, Pawn pawn, WorkGiver_Scanner scanner)
        {
            if (map == null || map.areaManager == null || map.areaManager.BuildRoof == null || map.roofGrid == null)
            {
                yield break;
            }
            FogGrid fog = map.fogGrid;
            foreach (IntVec3 cell in map.areaManager.BuildRoof.ActiveCells)
            {
                if (cell.InBounds(map) && !map.roofGrid.Roofed(cell) && (fog == null || !fog.IsFogged(cell)))
                {
                    yield return cell;
                }
            }
        }

        public override DigitalTask MakeCellTask(IntVec3 cell, Map map, Pawn pawn, WorkGiver_Scanner scanner, CompDigitalWorker comp)
        {
            if (map == null || pawn == null || !cell.InBounds(map) || (map.fogGrid != null && map.fogGrid.IsFogged(cell)))
            {
                return null;
            }
            if (!map.areaManager.BuildRoof[cell] || cell.Roofed(map))
            {
                return null;
            }
            if (!RoofCollapseUtility.WithinRangeOfRoofHolder(cell, map) || !RoofCollapseUtility.ConnectedToRoofHolder(cell, map, true))
            {
                return null;
            }
            Thing blocker = RoofUtility.FirstBlockingThing(cell, map);
            if (blocker != null && !(blocker is Plant))
            {
                return null;
            }
            Job job = JobMaker.MakeJob(JobDefOf.BuildRoof, cell, cell);
            JobDriver_AffectRoof driver = job.MakeDriver(pawn) as JobDriver_AffectRoof;
            if (driver == null)
            {
                return null;
            }
            return new DigitalTask_AffectRoof(comp, cell, job, driver, true, scanner.def.label ?? "BuildRoof");
        }
    }

    public sealed class DigitalTaskAdapter_RemoveRoof : DigitalTaskAdapter_CellOnly
    {
        private static readonly string[] Homes = { "Construction" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_RemoveRoof); } }
        public override string[] HomeWorkTypes { get { return Homes; } }

        public override IEnumerable<IntVec3> CandidateCells(Map map, Pawn pawn, WorkGiver_Scanner scanner)
        {
            if (map == null || map.areaManager == null || map.areaManager.NoRoof == null || map.roofGrid == null)
            {
                yield break;
            }
            FogGrid fog = map.fogGrid;
            foreach (IntVec3 cell in map.areaManager.NoRoof.ActiveCells)
            {
                if (cell.InBounds(map) && map.roofGrid.Roofed(cell) && (fog == null || !fog.IsFogged(cell)))
                {
                    yield return cell;
                }
            }
        }

        public override DigitalTask MakeCellTask(IntVec3 cell, Map map, Pawn pawn, WorkGiver_Scanner scanner, CompDigitalWorker comp)
        {
            if (map == null || pawn == null || !cell.InBounds(map) || (map.fogGrid != null && map.fogGrid.IsFogged(cell)))
            {
                return null;
            }
            if (!map.areaManager.NoRoof[cell] || !cell.Roofed(map))
            {
                return null;
            }
            Job job = JobMaker.MakeJob(JobDefOf.RemoveRoof, cell, cell);
            JobDriver_AffectRoof driver = job.MakeDriver(pawn) as JobDriver_AffectRoof;
            if (driver == null)
            {
                return null;
            }
            return new DigitalTask_AffectRoof(comp, cell, job, driver, false, scanner.def.label ?? "RemoveRoof");
        }
    }

    public sealed class DigitalTask_AffectRoof : DigitalTask
    {
        private const float BaseWork = 65f;
        private readonly IntVec3 cell;
        private readonly Job job;
        private readonly JobDriver_AffectRoof driver;
        private readonly bool isBuild;
        private readonly string label;
        private float workLeft = BaseWork;
        private bool completed;

        public DigitalTask_AffectRoof(CompDigitalWorker comp, IntVec3 cell, Job job, JobDriver_AffectRoof driver, bool isBuild, string label)
        {
            this.comp = comp;
            this.cell = cell;
            this.job = job;
            this.driver = driver;
            this.isBuild = isBuild;
            this.label = label;
        }

        public override string Label { get { return label; } }
        public override IntVec3 TargetCell { get { return cell; } }
        public override bool Finished { get { return Abort || completed; } }
        public override float Progress01 { get { return Mathf.Clamp01(1f - workLeft / BaseWork); } }

        public override void Claim(Map map, CompDigitalWorker me)
        {
            DigitalWorkerClaims.TryClaimCell(map, cell, me);
        }

        public override void Release(Map map, CompDigitalWorker me)
        {
            DigitalWorkerClaims.ReleaseCell(map, cell, me);
        }

        public override bool StillValid(Pawn pawn, Map map)
        {
            if (Abort || completed || map == null || !cell.InBounds(map))
            {
                return false;
            }
            if (isBuild)
            {
                if (!map.areaManager.BuildRoof[cell] || cell.Roofed(map))
                {
                    return false;
                }
                if (!RoofCollapseUtility.WithinRangeOfRoofHolder(cell, map) || !RoofCollapseUtility.ConnectedToRoofHolder(cell, map, true))
                {
                    return false;
                }
                Thing blocker = RoofUtility.FirstBlockingThing(cell, map);
                return blocker == null || blocker is Plant;
            }
            return map.areaManager.NoRoof[cell] && cell.Roofed(map);
        }

        public override void Work(Pawn pawn, Map map, float speedMult)
        {
            if (Abort || completed || map == null)
            {
                return;
            }
            if (isBuild)
            {
                Thing blocker = RoofUtility.FirstBlockingThing(cell, map);
                Plant plant = blocker as Plant;
                if (plant != null && !plant.Destroyed && plant.Spawned)
                {
                    DigitalPlantWork.Harvest(pawn, plant, false);
                    return;
                }
                if (blocker != null)
                {
                    Abort = true;
                    return;
                }
            }

            if (workLeft > 0f)
            {
                workLeft -= Math.Max(0.01f, speedMult) * 1.7f;
                StrikeCount++;
                if (workLeft > 0f)
                {
                    return;
                }
            }
            if (!DigitalWorkBudget.AllowCompletion())
            {
                return;
            }
            driver.pawn = pawn;
            driver.job = job;
            bool failOn = VanillaConstructReflect.M_AffectRoof_DoWorkFailOn != null
                && (bool)VanillaConstructReflect.M_AffectRoof_DoWorkFailOn.Invoke(driver, null);
            if (failOn)
            {
                completed = true;
                return;
            }
            if (VanillaConstructReflect.M_AffectRoof_DoEffect != null)
            {
                VanillaConstructReflect.M_AffectRoof_DoEffect.Invoke(driver, null);
            }
            completed = true;
        }
    }

    // ============================================================================
    // Family D: Unified Declarative Task Engine (DigitalTask_DirectAction) + Repair
    // 驱动 SmoothWall、FixBrokenDownBuilding、PaintBuilding/Floor、RemovePaintBuilding/Floor
    // ============================================================================
    public sealed class DigitalTask_DirectAction : DigitalTask
    {
        private readonly bool isCell;
        private readonly IntVec3 cell;
        private readonly float totalWork;
        private readonly string label;
        private readonly ThingDef consumableDef;
        private readonly int consumableCount;
        private readonly Func<Pawn, Map, bool> validator;
        private readonly Action<Pawn, Map> onComplete;
        private float workLeft;
        private bool completed;

        public DigitalTask_DirectAction(
            CompDigitalWorker comp,
            Thing target,
            IntVec3 cell,
            bool isCell,
            float totalWork,
            string label,
            Func<Pawn, Map, bool> validator,
            Action<Pawn, Map> onComplete,
            ThingDef consumableDef = null,
            int consumableCount = 0)
        {
            this.comp = comp;
            this.target = target;
            this.cell = cell;
            this.isCell = isCell;
            this.totalWork = Math.Max(1f, totalWork);
            this.workLeft = this.totalWork;
            this.label = label;
            this.validator = validator;
            this.onComplete = onComplete;
            this.consumableDef = consumableDef;
            this.consumableCount = consumableCount;
        }

        public override string Label { get { return label; } }
        public override IntVec3 TargetCell { get { return isCell ? cell : base.TargetCell; } }
        public override bool Finished { get { return Abort || completed || (!isCell && (target == null || target.Destroyed || !target.Spawned)); } }
        public override float Progress01 { get { return Mathf.Clamp01(1f - workLeft / totalWork); } }

        public override void Claim(Map map, CompDigitalWorker me)
        {
            if (isCell) DigitalWorkerClaims.TryClaimCell(map, cell, me);
            if (target != null) DigitalWorkerClaims.TryClaim(map, target, me);
        }

        public override void Release(Map map, CompDigitalWorker me)
        {
            if (isCell) DigitalWorkerClaims.ReleaseCell(map, cell, me);
            if (target != null) DigitalWorkerClaims.Release(map, target, me);
        }

        public override bool StillValid(Pawn pawn, Map map)
        {
            if (Abort || completed || map == null)
            {
                return false;
            }
            if (consumableDef != null && consumableCount > 0)
            {
                if (DigitalCoreMaterials.FreeCoreCountOf(map, consumableDef, true) < consumableCount)
                {
                    return false;
                }
            }
            return validator == null || validator(pawn, map);
        }

        public override void Work(Pawn pawn, Map map, float speedMult)
        {
            if (Abort || completed || map == null)
            {
                return;
            }
            if (workLeft > 0f)
            {
                workLeft -= Math.Max(0.01f, speedMult) * 1.7f;
                StrikeCount++;
                if (workLeft > 0f)
                {
                    return;
                }
            }
            if (!DigitalWorkBudget.AllowCompletion())
            {
                return;
            }
            if (validator != null && !validator(pawn, map))
            {
                Abort = true;
                return;
            }
            if (consumableDef != null && consumableCount > 0)
            {
                if (!DigitalCoreMaterials.TryConsumeFreeFromCores(map, consumableDef, consumableCount, true))
                {
                    Abort = true;
                    return;
                }
            }
            if (onComplete != null)
            {
                onComplete(pawn, map);
            }
            completed = true;
        }
    }

    public sealed class DigitalTaskAdapter_SmoothWall : DigitalTaskAdapter_CellOnly
    {
        private static readonly string[] Homes = { "Construction" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_ConstructSmoothWall); } }
        public override string[] HomeWorkTypes { get { return Homes; } }

        public override DigitalTask MakeCellTask(IntVec3 cell, Map map, Pawn pawn, WorkGiver_Scanner scanner, CompDigitalWorker comp)
        {
            if (map == null || !cell.InBounds(map) || map.designationManager.DesignationAt(cell, DesignationDefOf.SmoothWall) == null)
            {
                return null;
            }
            Building edifice = cell.GetEdifice(map);
            if (edifice == null || edifice.Destroyed || !edifice.def.IsSmoothable)
            {
                return null;
            }
            if (DigitalWorkerClaims.OwnerOf(map, edifice) != null || DigitalWorkerClaims.IsReservedByPlayerColonist(map, edifice))
            {
                return null;
            }
            return new DigitalTask_DirectAction(
                comp,
                edifice,
                cell,
                true,
                6500f,
                scanner.def.label ?? "SmoothWall",
                (p, m) => !edifice.Destroyed && edifice.Spawned && edifice.def.IsSmoothable
                    && m.designationManager.DesignationAt(cell, DesignationDefOf.SmoothWall) != null,
                (p, m) =>
                {
                    if (!edifice.Destroyed && edifice.Spawned && edifice.def.IsSmoothable)
                    {
                        Thing smoothed = SmoothableWallUtility.SmoothWall(edifice, p);
                        SmoothableWallUtility.Notify_SmoothedByPawn(smoothed, p);
                    }
                    Designation des = m.designationManager.DesignationAt(cell, DesignationDefOf.SmoothWall);
                    if (des != null)
                    {
                        des.Delete();
                    }
                });
        }
    }

    public sealed class DigitalTaskAdapter_Repair : DigitalTaskAdapter
    {
        private static readonly string[] Homes = { "Construction" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_Repair); } }
        public override string[] HomeWorkTypes { get { return Homes; } }
        public override bool TrustWorkGiver { get { return false; } }

        public override bool CanTarget(Pawn pawn, Thing t)
        {
            Building b = t as Building;
            return b != null
                && !b.Destroyed
                && b.Spawned
                && b.Map != null
                && b.HitPoints < b.MaxHitPoints
                && b.def.useHitPoints
                && b.def.building != null
                && b.def.building.repairable
                && !b.IsBurning()
                && b.Map.areaManager.Home[b.Position]
                && b.Map.designationManager.DesignationOn(b, DesignationDefOf.Deconstruct) == null
                && (!b.def.mineable || (b.Map.designationManager.DesignationAt(b.Position, DesignationDefOf.Mine) == null
                    && b.Map.designationManager.DesignationAt(b.Position, DesignationDefOf.MineVein) == null));
        }

        public override DigitalTask MakeTask(Thing t, CompDigitalWorker comp)
        {
            Building b = t as Building;
            return b != null ? new DigitalTask_Repair(comp, b) : null;
        }
    }

    public sealed class DigitalTask_Repair : DigitalTask
    {
        private const float TicksBetweenRepairs = 20f;
        private float accum;
        private bool completed;

        public DigitalTask_Repair(CompDigitalWorker comp, Building b)
        {
            this.comp = comp;
            this.target = b;
        }

        public override string Label { get { return "Repair".Translate().ToString(); } }
        public override bool Finished { get { return Abort || completed || target == null || target.Destroyed || !target.Spawned || target.HitPoints >= target.MaxHitPoints; } }
        public override float Progress01 { get { return (target != null && target.MaxHitPoints > 0) ? Mathf.Clamp01((float)target.HitPoints / target.MaxHitPoints) : -1f; } }

        public override bool StillValid(Pawn pawn, Map map)
        {
            Building b = target as Building;
            if (Abort || completed || b == null || b.Destroyed || !b.Spawned || map == null)
            {
                return false;
            }
            if (b.HitPoints >= b.MaxHitPoints || b.IsBurning() || !map.areaManager.Home[b.Position])
            {
                return false;
            }
            return map.designationManager.DesignationOn(b, DesignationDefOf.Deconstruct) == null;
        }

        public override void Work(Pawn pawn, Map map, float speedMult)
        {
            Building b = target as Building;
            if (Abort || completed || b == null || b.Destroyed || map == null)
            {
                return;
            }
            accum += Math.Max(0.01f, speedMult) * 1.7f;
            StrikeCount++;
            while (accum >= TicksBetweenRepairs && b.HitPoints < b.MaxHitPoints)
            {
                accum -= TicksBetweenRepairs;
                b.HitPoints = Mathf.Min(b.HitPoints + 1, b.MaxHitPoints);
                map.listerBuildingsRepairable.Notify_BuildingRepaired(b);
                if (b.HitPoints >= b.MaxHitPoints)
                {
                    if (pawn != null && pawn.records != null)
                    {
                        pawn.records.Increment(RecordDefOf.ThingsRepaired);
                    }
                    completed = true;
                    break;
                }
            }
        }
    }

    public sealed class DigitalTaskAdapter_FixBrokenDown : DigitalTaskAdapter
    {
        private static readonly string[] Homes = { "Construction" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_FixBrokenDownBuilding); } }
        public override string[] HomeWorkTypes { get { return Homes; } }
        public override bool TrustWorkGiver { get { return false; } }

        public override bool CanTarget(Pawn pawn, Thing t)
        {
            Building b = t as Building;
            return b != null
                && !b.Destroyed
                && b.Spawned
                && b.Map != null
                && b.Faction == Faction.OfPlayer
                && b.IsBrokenDown()
                && !b.IsBurning()
                && b.Map.areaManager.Home[b.Position]
                && b.Map.designationManager.DesignationOn(b, DesignationDefOf.Deconstruct) == null
                && DigitalCoreMaterials.FreeCoreCountOf(b.Map, ThingDefOf.ComponentIndustrial, true) >= 1;
        }

        public override DigitalTask MakeTask(Thing t, CompDigitalWorker comp)
        {
            Building b = t as Building;
            if (b == null)
            {
                return null;
            }
            return new DigitalTask_DirectAction(
                comp,
                b,
                b.Position,
                false,
                1000f,
                "FixBrokenDownBuilding".Translate().ToString(),
                (p, m) => !b.Destroyed && b.Spawned && b.IsBrokenDown() && !b.IsBurning()
                    && m.areaManager.Home[b.Position]
                    && m.designationManager.DesignationOn(b, DesignationDefOf.Deconstruct) == null,
                (p, m) =>
                {
                    CompBreakdownable bd = b.TryGetComp<CompBreakdownable>();
                    if (bd != null)
                    {
                        bd.Notify_Repaired();
                    }
                },
                ThingDefOf.ComponentIndustrial,
                1);
        }
    }

    public sealed class DigitalTaskAdapter_PaintBuilding : DigitalTaskAdapter
    {
        private static readonly string[] Homes = { "Construction", "Art" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_PaintBuilding); } }
        public override string[] HomeWorkTypes { get { return Homes; } }
        public override bool TrustWorkGiver { get { return false; } }

        public override bool CanTarget(Pawn pawn, Thing t)
        {
            return t != null
                && !t.Destroyed
                && t.Spawned
                && t.Map != null
                && t.def.building != null
                && t.def.building.paintable
                && !t.IsBurning()
                && t.Map.designationManager.DesignationOn(t, DesignationDefOf.PaintBuilding) != null
                && t.Map.designationManager.DesignationOn(t, DesignationDefOf.Deconstruct) == null
                && t.Map.designationManager.DesignationOn(t, DesignationDefOf.RemovePaintBuilding) == null
                && DigitalCoreMaterials.FreeCoreCountOf(t.Map, ThingDefOf.Dye, true) >= 1;
        }

        public override DigitalTask MakeTask(Thing t, CompDigitalWorker comp)
        {
            if (t == null)
            {
                return null;
            }
            return new DigitalTask_DirectAction(
                comp,
                t,
                t.Position,
                false,
                60f,
                "DesignatorPaint".Translate().ToString(),
                (p, m) => !t.Destroyed && t.Spawned && !t.IsBurning()
                    && m.designationManager.DesignationOn(t, DesignationDefOf.PaintBuilding) != null
                    && m.designationManager.DesignationOn(t, DesignationDefOf.Deconstruct) == null,
                (p, m) =>
                {
                    Designation des = m.designationManager.DesignationOn(t, DesignationDefOf.PaintBuilding);
                    if (des != null)
                    {
                        Building b = t as Building;
                        if (b != null)
                        {
                            b.ChangePaint(des.colorDef);
                        }
                        else if (des.colorDef != null)
                        {
                            t.SetColor(des.colorDef.color);
                        }
                        m.designationManager.RemoveDesignation(des);
                    }
                },
                ThingDefOf.Dye,
                1);
        }
    }

    public sealed class DigitalTaskAdapter_PaintFloor : DigitalTaskAdapter_CellOnly
    {
        private static readonly string[] Homes = { "Construction", "Art" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_PaintFloor); } }
        public override string[] HomeWorkTypes { get { return Homes; } }

        public override DigitalTask MakeCellTask(IntVec3 cell, Map map, Pawn pawn, WorkGiver_Scanner scanner, CompDigitalWorker comp)
        {
            if (map == null || !cell.InBounds(map) || (map.fogGrid != null && map.fogGrid.IsFogged(cell)))
            {
                return null;
            }
            TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
            if (terrain == null || !terrain.isPaintable)
            {
                return null;
            }
            if (map.designationManager.DesignationAt(cell, DesignationDefOf.PaintFloor) == null
                || map.designationManager.DesignationAt(cell, DesignationDefOf.RemoveFloor) != null
                || map.designationManager.DesignationAt(cell, DesignationDefOf.RemovePaintFloor) != null)
            {
                return null;
            }
            if (DigitalCoreMaterials.FreeCoreCountOf(map, ThingDefOf.Dye, true) < 1)
            {
                return null;
            }
            return new DigitalTask_DirectAction(
                comp,
                null,
                cell,
                true,
                60f,
                "DesignatorPaint".Translate().ToString(),
                (p, m) =>
                {
                    TerrainDef cur = m.terrainGrid.TerrainAt(cell);
                    return cur != null && cur.isPaintable
                        && m.designationManager.DesignationAt(cell, DesignationDefOf.PaintFloor) != null
                        && m.designationManager.DesignationAt(cell, DesignationDefOf.RemoveFloor) == null;
                },
                (p, m) =>
                {
                    Designation des = m.designationManager.DesignationAt(cell, DesignationDefOf.PaintFloor);
                    if (des != null)
                    {
                        m.terrainGrid.SetTerrainColor(cell, des.colorDef);
                        m.designationManager.RemoveDesignation(des);
                    }
                },
                ThingDefOf.Dye,
                1);
        }
    }

    public sealed class DigitalTaskAdapter_RemovePaintBuilding : DigitalTaskAdapter
    {
        private static readonly string[] Homes = { "Construction", "Art" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_RemovePaintBuilding); } }
        public override string[] HomeWorkTypes { get { return Homes; } }
        public override bool TrustWorkGiver { get { return false; } }

        public override bool CanTarget(Pawn pawn, Thing t)
        {
            return t != null
                && !t.Destroyed
                && t.Spawned
                && t.Map != null
                && t.def.building != null
                && t.def.building.paintable
                && !t.IsBurning()
                && t.Map.designationManager.DesignationOn(t, DesignationDefOf.RemovePaintBuilding) != null
                && t.Map.designationManager.DesignationOn(t, DesignationDefOf.Deconstruct) == null;
        }

        public override DigitalTask MakeTask(Thing t, CompDigitalWorker comp)
        {
            if (t == null)
            {
                return null;
            }
            return new DigitalTask_DirectAction(
                comp,
                t,
                t.Position,
                false,
                60f,
                "DesignatorRemovePaint".Translate().ToString(),
                (p, m) => !t.Destroyed && t.Spawned && !t.IsBurning()
                    && m.designationManager.DesignationOn(t, DesignationDefOf.RemovePaintBuilding) != null
                    && m.designationManager.DesignationOn(t, DesignationDefOf.Deconstruct) == null,
                (p, m) =>
                {
                    Building b = t as Building;
                    if (b != null)
                    {
                        b.ChangePaint(null);
                    }
                    m.designationManager.TryRemoveDesignationOn(t, DesignationDefOf.RemovePaintBuilding);
                    GenPlace.TryPlaceThing(ThingMaker.MakeThing(ThingDefOf.Dye), t.Position, m, ThingPlaceMode.Near);
                });
        }
    }

    public sealed class DigitalTaskAdapter_RemovePaintFloor : DigitalTaskAdapter_CellOnly
    {
        private static readonly string[] Homes = { "Construction", "Art" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_RemovePaintFloor); } }
        public override string[] HomeWorkTypes { get { return Homes; } }

        public override DigitalTask MakeCellTask(IntVec3 cell, Map map, Pawn pawn, WorkGiver_Scanner scanner, CompDigitalWorker comp)
        {
            if (map == null || !cell.InBounds(map) || (map.fogGrid != null && map.fogGrid.IsFogged(cell)))
            {
                return null;
            }
            TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
            if (terrain == null || !terrain.isPaintable)
            {
                return null;
            }
            if (map.designationManager.DesignationAt(cell, DesignationDefOf.RemovePaintFloor) == null
                || map.designationManager.DesignationAt(cell, DesignationDefOf.PaintFloor) != null
                || map.designationManager.DesignationAt(cell, DesignationDefOf.RemoveFloor) != null)
            {
                return null;
            }
            return new DigitalTask_DirectAction(
                comp,
                null,
                cell,
                true,
                60f,
                "DesignatorRemovePaint".Translate().ToString(),
                (p, m) =>
                {
                    TerrainDef cur = m.terrainGrid.TerrainAt(cell);
                    return cur != null && cur.isPaintable
                        && m.designationManager.DesignationAt(cell, DesignationDefOf.RemovePaintFloor) != null
                        && m.designationManager.DesignationAt(cell, DesignationDefOf.PaintFloor) == null
                        && m.designationManager.DesignationAt(cell, DesignationDefOf.RemoveFloor) == null;
                },
                (p, m) =>
                {
                    m.terrainGrid.SetTerrainColor(cell, null);
                    m.designationManager.TryRemoveDesignation(cell, DesignationDefOf.RemovePaintFloor);
                    GenPlace.TryPlaceThing(ThingMaker.MakeThing(ThingDefOf.Dye), cell, m, ThingPlaceMode.Near);
                });
        }
    }

    public sealed class DigitalTaskAdapter_Open : DigitalTaskAdapter
    {
        private static readonly string[] Homes = { "Construction", "BasicWorker" };

        public override Type WorkGiverClass { get { return typeof(WorkGiver_Open); } }
        public override string[] HomeWorkTypes { get { return Homes; } }
        public override bool TrustWorkGiver { get { return false; } }

        public override bool CanTarget(Pawn pawn, Thing t)
        {
            IOpenable openable = t as IOpenable;
            return t != null
                && !t.Destroyed
                && t.Spawned
                && t.Map != null
                && openable != null
                && openable.CanOpen
                && t.Map.designationManager.DesignationOn(t, DesignationDefOf.Open) != null;
        }

        public override DigitalTask MakeTask(Thing t, CompDigitalWorker comp)
        {
            IOpenable openable = t as IOpenable;
            if (openable == null || !openable.CanOpen)
            {
                return null;
            }
            float openWork = Math.Max(1f, openable.OpenTicks);
            return new DigitalTask_DirectAction(
                comp,
                t,
                t.Position,
                false,
                openWork,
                "DesignatorOpen".Translate().ToString(),
                (p, m) => !t.Destroyed && t.Spawned && openable.CanOpen
                    && m.designationManager.DesignationOn(t, DesignationDefOf.Open) != null,
                (p, m) =>
                {
                    Designation des = m.designationManager.DesignationOn(t, DesignationDefOf.Open);
                    if (des != null)
                    {
                        des.Delete();
                    }
                    if (openable.CanOpen)
                    {
                        openable.Open();
                        if (p != null && p.records != null)
                        {
                            p.records.Increment(RecordDefOf.ContainersOpened);
                        }
                    }
                });
        }
    }

    /// <summary>
    /// 将所有通用多态建造适配器注册进 <see cref="DigitalTaskRegistry"/>（由其静态构造函数调用）。
    /// </summary>
    internal static class DigitalUniversalConstructRegistry
    {
        private static bool registered;

        public static void RegisterInto(List<DigitalTaskAdapter> all)
        {
            if (registered || all == null)
            {
                return;
            }
            registered = true;

            // 顺序很关键：DigitalTaskAdapter_Deconstruct（已在列表中）必须在 RemoveBuildingGeneric 之前。
            AddIfMissing(all, new DigitalTaskAdapter_AffectFloor());
            AddIfMissing(all, new DigitalTaskAdapter_RemoveBuildingGeneric());
            AddIfMissing(all, new DigitalTaskAdapter_BuildRoof());
            AddIfMissing(all, new DigitalTaskAdapter_RemoveRoof());
            AddIfMissing(all, new DigitalTaskAdapter_SmoothWall());
            AddIfMissing(all, new DigitalTaskAdapter_Repair());
            AddIfMissing(all, new DigitalTaskAdapter_FixBrokenDown());
            AddIfMissing(all, new DigitalTaskAdapter_PaintBuilding());
            AddIfMissing(all, new DigitalTaskAdapter_PaintFloor());
            AddIfMissing(all, new DigitalTaskAdapter_RemovePaintBuilding());
            AddIfMissing(all, new DigitalTaskAdapter_RemovePaintFloor());
            AddIfMissing(all, new DigitalTaskAdapter_Open());
        }

        private static void AddIfMissing(List<DigitalTaskAdapter> all, DigitalTaskAdapter adapter)
        {
            Type t = adapter.GetType();
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null && all[i].GetType() == t)
                {
                    return;
                }
            }
            all.Add(adapter);
        }
    }
}
